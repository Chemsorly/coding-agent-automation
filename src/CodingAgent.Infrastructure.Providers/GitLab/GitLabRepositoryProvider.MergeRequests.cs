using System.Net;
using NGitLab;
using NGitLab.Models;
using Serilog;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Infrastructure.GitLab;

/// <summary>
/// Partial class containing merge request and review operations for the GitLab repository provider.
/// Handles MR CRUD, label management, closing keyword extraction, inline review comments,
/// and discussion thread resolution.
/// </summary>
public partial class GitLabRepositoryProvider
{
    // ── Auto-branch-update (spec 040) ─────────────────────────────────────────

    /// <inheritdoc />
    public async Task<PrMergeabilityStatus> IsPullRequestBehindBaseAsync(int prNumber, CancellationToken ct)
    {
        var mr = await ExecuteWithResilienceAsync(
            client =>
            {
                var mrClient = client.GetMergeRequest(ProjectId);
                return Task.Run(() => mrClient[prNumber], ct);
            },
            "IsPullRequestBehindBase", ct);

        // Check HasConflicts first — this is the definitive conflict signal from GitLab.
        // It takes precedence over DetailedMergeStatus because GitLab has no dedicated
        // "conflicted" enum member; HasConflicts is the canonical way to detect conflicts.
        if (mr.HasConflicts)
            return PrMergeabilityStatus.Conflicted;

        // mr.DetailedMergeStatus is DynamicEnum<DetailedMergeStatus> (a struct).
        // StringValue is the raw JSON string when the value was deserialized from an unknown/string value;
        // it is null when the value is a known enum member.
        // We prefer StringValue for unknown values (e.g. "need_rebase" not yet in NGitLab enum).
        // For known enum members, compare directly against DetailedMergeStatus enum values.
        var status = mr.DetailedMergeStatus;
        var rawString = status.StringValue;

        // Known "need_rebase" — not in NGitLab 12 enum, compare by raw string
        if (string.Equals(rawString, "need_rebase", StringComparison.Ordinal))
            return PrMergeabilityStatus.Behind;

        // "conflict" — real GitLab API value (distinct from "need_rebase") meaning a
        // textual merge conflict exists. Map to Conflicted so the rework path triggers
        // and the in-flight slot is freed. HasConflicts above covers most cases, but
        // this handles the eventual-consistency window where HasConflicts may lag.
        if (string.Equals(rawString, "conflict", StringComparison.Ordinal))
            return PrMergeabilityStatus.Conflicted;

        // Map known enum members
        if (status == DetailedMergeStatus.Mergeable)
            return PrMergeabilityStatus.UpToDate;
        if (status == DetailedMergeStatus.NotOpen)
            return PrMergeabilityStatus.UpToDate;

        // Checking and Unchecked mean "mergeability not computed yet" — GitLab's equivalent
        // of GitHub's "unknown" state. Like GitHub, GitLab computes merge status lazily:
        // a GET /projects/:id/merge_requests/:iid call schedules the check asynchronously
        // and returns "checking" or "unchecked" immediately. A second call a few seconds later
        // returns the resolved state. On larger projects this can take longer and return
        // "checking" persistently (GitLab issue #386661).
        //
        // These states must map to Unknown (not Blocked) so HousekeepingService includes
        // them in the re-probe pass after MergeabilityReprobeDelay. Mapping them to Blocked
        // would incorrectly occupy the in-flight concurrency slot for what is a transient
        // computation state, starving Behind PRs indefinitely.
        //
        // Reference: https://docs.gitlab.com/ee/api/merge_requests.html#merge-status
        //            https://gitlab.com/gitlab-org/gitlab/-/issues/386661
        if (status == DetailedMergeStatus.Checking
            || status == DetailedMergeStatus.Unchecked)
            return PrMergeabilityStatus.Unknown;

        // Legitimate CI/approval wait states — actual work in progress, not lazy computation.
        // Keep the in-flight slot held while these are active.
        if (status == DetailedMergeStatus.NotApproved
            || status == DetailedMergeStatus.CiStillRunning
            || status == DetailedMergeStatus.Preparing)
            return PrMergeabilityStatus.Blocked;

        // All other values (unknown raw strings, unrecognised enum members): conservative
        return PrMergeabilityStatus.Unknown;
    }

    /// <inheritdoc />
    public async Task UpdatePullRequestBranchAsync(int prNumber, CancellationToken ct)
    {
        // NGitLab exposes IMergeRequestClient.Rebase(long mergeRequestIid) → RebaseResult.
        // ExecuteWriteWithResilienceAsync retries only on 5xx; 409 (server lock busy) propagates
        // to the outer catch and is handled as a Warning (safe to retry next tick).
        try
        {
            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var mrClient = client.GetMergeRequest(ProjectId);
                    return Task.Run(() => mrClient.Rebase(prNumber), ct);
                },
                "UpdatePullRequestBranch", ct);
            Log.Information("Triggered server-side rebase for MR !{PrNumber} in project {ProjectId}",
                prNumber, ProjectId);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // 409 = GitLab server transaction lock busy — not a git conflict.
            // Re-throw so HousekeepingService.UpdateAsync catches it and increments
            // the Failed counter (rather than incorrectly counting as Succeeded).
            // The MR is re-triggered on the next tick when mergeability resolves.
            throw new InvalidOperationException(
                $"GitLab rebase for MR !{prNumber} returned 409 (server lock busy); will retry next tick", ex);
        }
    }

    // ─── Branch cleanup (spec 040) ───────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListAgentBranchesAsync(CancellationToken ct)
    {
        var branches = await ExecuteWithResilienceAsync(
            client => Task.Run(() =>
                client.GetRepository(ProjectId).Branches.All
                    .Select(b => b.Name)
                    .Where(name => name.StartsWith(PipelineConstants.BranchPrefix, StringComparison.Ordinal))
                    .ToList(), ct),
            "ListAgentBranches", ct);

        return branches.AsReadOnly();
    }

    /// <inheritdoc />
    public async Task DeleteBranchAsync(BranchName branchName, CancellationToken ct)
    {
        try
        {
            await ExecuteWriteWithResilienceAsync(
                client => Task.Run(() =>
                    client.GetRepository(ProjectId).Branches.Delete(branchName), ct),
                "DeleteBranch", ct);
            Log.Information("Housekeeping: deleted stale branch {BranchName} in project {ProjectId}",
                branchName, ProjectId);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Branch already gone — treat as success (no-op)
            Log.Debug("Housekeeping: branch {BranchName} not found in project {ProjectId} — already deleted", // NOSONAR S6667 — expected 404; the message says so
                branchName, ProjectId);
        }
    }

    // ─── Merge Request CRUD ──────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<PullRequestState> GetPullRequestStateAsync(int prNumber, CancellationToken ct)
    {
        var mr = await ExecuteWithResilienceAsync(
            client =>
            {
                var mrClient = client.GetMergeRequest(ProjectId);
                // NOTE [WARNING] (DotNetSpecialist): Task.Run(() => mrClient[prNumber], ct) wraps a
                // synchronous indexer in a thread-pool task. This is consistent with the pre-existing pattern
                // used throughout this provider, but the CancellationToken is not respected for the synchronous
                // portion — the indexer runs to completion regardless of cancellation. If the underlying GitLab
                // client call blocks on a network socket, the thread-pool thread is pinned for the duration,
                // which can cause thread-pool exhaustion under load. This is a pre-existing pattern and advisory
                // for this provider; the new method introduces it on the CI-poll hot path (called every iteration).
                return Task.Run(() => mrClient[prNumber], ct);
            },
            "GetPullRequestState", ct);

        // GitLab MR state values: "opened", "closed", "locked" (open), "merged"
        return mr.State switch
        {
            "merged" => PullRequestState.Merged,
            "closed" => PullRequestState.Closed,
            _ => PullRequestState.Open   // "opened", "locked", or any unknown future value
        };
    }

    /// <inheritdoc />
    public async Task<string> CreatePullRequestAsync(PullRequestInfo prInfo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prInfo);

        var title = prInfo.IsDraft ? $"Draft: {prInfo.Title}" : prInfo.Title;

        try
        {
            var mr = await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var mrClient = client.GetMergeRequest(ProjectId);
                    return mrClient.Create(new MergeRequestCreate
                    {
                        Title = title,
                        Description = prInfo.Body,
                        SourceBranch = prInfo.BranchName,
                        TargetBranch = prInfo.BaseBranch
                    });
                },
                "CreateMergeRequest", ct);

            return mr.WebUrl ?? string.Empty;
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new InvalidOperationException(
                $"A merge request already exists for source branch '{prInfo.BranchName}' " +
                $"targeting '{prInfo.BaseBranch}' in project {ProjectId}.", ex);
        }
    }

    /// <inheritdoc />
    public async Task UpdatePullRequestAsync(int prNumber, string? body, bool? markReady, CancellationToken ct)
    {
        try
        {
            // Get current MR to check title for Draft prefix
            var mr = await ExecuteWithResilienceAsync(
                client =>
                {
                    var mrClient = client.GetMergeRequest(ProjectId);
                    return Task.Run(() => mrClient[prNumber], ct);
                },
                "UpdateMergeRequest.Get", ct);

            var update = new MergeRequestUpdate();
            if (body != null)
                update.Description = body;

            // Remove "Draft: " prefix from title when marking ready
            if (markReady == true && mr.Title.StartsWith("Draft: ", StringComparison.Ordinal))
            {
                update.Title = mr.Title["Draft: ".Length..];
            }
            // Add "Draft: " prefix when explicitly converting to draft (if not already present).
            // null = body-only update; leave draft state untouched.
            else if (markReady == false && !mr.Title.StartsWith("Draft: ", StringComparison.Ordinal))
            {
                update.Title = $"Draft: {mr.Title}";
            }

            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var mrClient = client.GetMergeRequest(ProjectId);
                    return mrClient.Update(prNumber, update);
                },
                "UpdateMergeRequest.Update", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"Merge request !{prNumber} not found in project {ProjectId}.", ex);
        }
    }

    /// <inheritdoc />
    public async Task ClosePullRequestAsync(int prNumber, CancellationToken ct)
    {
        await ExecuteWriteWithResilienceAsync(
            client =>
            {
                var mrClient = client.GetMergeRequest(ProjectId);
                return mrClient.Update(prNumber, new MergeRequestUpdate { NewState = "close" });
            },
            "CloseMergeRequest", ct);
        Log.Information("Closed MR !{MrIid} in project {ProjectId}", prNumber, ProjectId);
    }

    // ─── Agent MR Discovery ──────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyList<LinkedPullRequest>> GetAgentPullRequestsAsync(
        IssueIdentifier issueIdentifier, CancellationToken ct)
    {
        if (issueIdentifier.Value is null)
            return Array.Empty<LinkedPullRequest>();

        var branchPrefix = $"{PipelineConstants.BranchPrefix}{issueIdentifier}-";

        // List all open MRs and filter by branch prefix (client-side)
        var allMrs = await ExecuteWithResilienceAsync(
            client => client.GetMergeRequest(ProjectId).Get(new MergeRequestQuery
            {
                State = MergeRequestState.opened,
                PerPage = 100
            }).Take(100).ToList(),
            "GetAgentMergeRequests.List", ct);

        // A fork names its own branches, so an MR from a fork is never the pipeline's, whatever its branch is called.
        var matching = allMrs
            .Where(mr => mr.SourceBranch.StartsWith(branchPrefix, StringComparison.Ordinal) && !IsFromFork(mr))
            .ToList();

        if (matching.Count == 0)
            return Array.Empty<LinkedPullRequest>();

        var results = new List<LinkedPullRequest>();
        foreach (var mr in matching)
        {
            // Fetch discussion notes for review comments (filter pipeline-generated)
            var reviewComments = await GetMergeRequestReviewCommentsAsync(mr.Iid, ct);

            results.Add(new LinkedPullRequest
            {
                Number = (int)mr.Iid,
                BranchName = mr.SourceBranch,
                Url = mr.WebUrl,
                IsDraft = mr.Draft,
                IsMergeable = mr.HasConflicts ? false : null,
                ReviewComments = reviewComments
            });
        }

        return results;
    }

    // ─── MR Listing with Pagination ──────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<PagedResult<PullRequestSummary>> ListOpenPullRequestsAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, CancellationToken ct)
    {
        SharedPrOperations.ValidatePaginationArgs(page, pageSize);

        var query = new MergeRequestQuery
        {
            State = MergeRequestState.opened,
            Labels = labels is { Count: > 0 } ? string.Join(",", labels) : null,
            PerPage = pageSize + 1 // overfetch by one to detect HasMore; Take(pageSize+1) below is the hard limit
        };

        // Use overfetch-by-one pattern to detect HasMore (same as EnumerateIssuesAsync)
        var skipCount = (page - 1) * pageSize;
        var takeCount = pageSize + 1;

        var mrs = await ExecuteWithResilienceAsync(
            client => client.GetMergeRequest(ProjectId).Get(query)
                .Skip(skipCount)
                .Take(takeCount)
                .ToList(),
            "ListOpenMergeRequests", ct);

        var hasMore = mrs.Count > pageSize;
        var verifier = new AuthorVerifier(this);
        var mappedItems = new List<PullRequestSummary>();
        foreach (var mr in mrs.Take(pageSize))
            mappedItems.Add(ToSummary(mr, await verifier.VerifyAsync(mr.Author?.Id, ct)));

        return SharedPrOperations.BuildPagedResult(mappedItems, page, pageSize, hasMore);
    }

    /// <inheritdoc />
    public async Task<PullRequestSummary?> GetOpenPullRequestAsync(int prNumber, CancellationToken ct)
    {
        try
        {
            var mr = await ExecuteWithResilienceAsync(
                client =>
                {
                    var mrClient = client.GetMergeRequest(ProjectId);
                    return Task.Run(() => mrClient[prNumber], ct);
                },
                "GetOpenMergeRequest", ct);
            return mr.State == "opened"
                ? ToSummary(mr, await new AuthorVerifier(this).VerifyAsync(mr.Author?.Id, ct))
                : null;
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestChangedFiles?> GetPullRequestChangedFilesAsync(int prNumber, CancellationToken ct)
    {
        var mr = await ExecuteWithResilienceAsync(
            client =>
            {
                var mrClient = client.GetMergeRequest(ProjectId);
                return Task.Run(() => mrClient[prNumber], ct);
            },
            "GetMergeRequestForChangedFiles", ct);

        var paths = await ExecuteWithResilienceAsync(
            async client =>
            {
                var result = new List<string>();
                await foreach (var diff in client.GetMergeRequest(ProjectId).GetDiffsAsync(prNumber).WithCancellation(ct))
                {
                    result.Add(diff.NewPath);
                    if (!string.Equals(diff.OldPath, diff.NewPath, StringComparison.Ordinal))
                        result.Add(diff.OldPath);
                }
                return result;
            },
            "ListMergeRequestDiffs", ct);

        // changes_count is a string: "1000+" at the cap, and null while it is still being computed.
        var isComplete = mr.ChangesCount is { Length: > 0 } count && !count.EndsWith('+');

        // diff_refs belongs to the diff version the list comes from; sha can already be newer.
        return new PullRequestChangedFiles(paths, isComplete, mr.DiffRefs?.HeadSha ?? string.Empty);
    }

    private static PullRequestSummary ToSummary(MergeRequest mr, bool isAuthorVerified) => new()
    {
        Number = (int)mr.Iid,
        Identifier = mr.Iid.ToString(),
        Title = mr.Title,
        Description = mr.Description ?? string.Empty,
        Labels = mr.Labels ?? Array.Empty<string>(),
        BranchName = mr.SourceBranch,
        TargetBranch = mr.TargetBranch,
        Url = mr.WebUrl,
        IsDraft = mr.Draft,
        Author = mr.Author?.Username,
        IsAuthorVerified = isAuthorVerified,
        CreatedAt = mr.CreatedAt.ToUniversalTime(),
        HasAutoMerge = mr.MergeWhenPipelineSucceeds,
        IsFromFork = IsFromFork(mr),
    };

    /// <summary>
    /// Whether the MR's source branch lives in another project than its target (a fork). A missing source
    /// project id counts as another project.
    /// </summary>
    private static bool IsFromFork(MergeRequest mr) =>
        mr.SourceProjectId is not > 0 || mr.SourceProjectId != mr.TargetProjectId;

    // ─── Label Management ────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task AddPrLabelAsync(int prNumber, string label, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(label);

        await ExecuteWriteWithResilienceAsync(
            client =>
            {
                var mrClient = client.GetMergeRequest(ProjectId);
                return mrClient.Update(prNumber, new MergeRequestUpdate
                {
                    AddLabels = label
                });
            },
            "AddPrLabel", ct);
    }

    /// <inheritdoc />
    public async Task RemovePrLabelAsync(int prNumber, string label, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(label);

        try
        {
            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var mrClient = client.GetMergeRequest(ProjectId);
                    return mrClient.Update(prNumber, new MergeRequestUpdate
                    {
                        RemoveLabels = label
                    });
                },
                "RemovePrLabel", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // MR not found — treat as no-op
            Log.Warning(ex, "RemovePrLabel: MR !{PrNumber} not found, treating as no-op", prNumber);
        }
    }

    // ─── Closing Keyword Extraction ──────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ExtractLinkedIssuesAsync(int prNumber, CancellationToken ct)
    {
        var mr = await ExecuteWithResilienceAsync(
            client =>
            {
                var mrClient = client.GetMergeRequest(ProjectId);
                return Task.Run(() => mrClient[prNumber], ct);
            },
            "ExtractLinkedIssues.Get", ct);

        var issueNumbers = new HashSet<string>(StringComparer.Ordinal);

        // Parse title and description for closing keywords
        ParseClosingKeywords(mr.Title, issueNumbers);
        ParseClosingKeywords(mr.Description, issueNumbers);

        return issueNumbers.ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrConversationComment>> ListPullRequestCommentsAsync(
        int prNumber, string prAuthor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prAuthor);

        var results = new List<PrConversationComment>();
        var verifier = new AuthorVerifier(this);

        var discussions = await ExecuteWithResilienceAsync(
            client =>
            {
                var discussionClient = client.GetMergeRequest(ProjectId).Discussions(prNumber);
                return Task.Run(() => discussionClient.All.ToList(), ct);
            },
            "ListPrComments.GetDiscussions", ct);

        foreach (var discussion in discussions)
        {
            var notes = discussion.Notes ?? Enumerable.Empty<MergeRequestComment>();
            foreach (var note in notes)
            {
                if (string.IsNullOrEmpty(note.Body)) continue;

                var author = note.Author?.Username ?? "";

                results.Add(new PrConversationComment
                {
                    Author = author,
                    CreatedAt = note.CreatedAt.ToUniversalTime(),
                    Body = note.Body,
                    // NOTE [WARNING]: IsBotAuthor uses EndsWith("[bot]") only. The original GitLab
                    // code used Contains("bot", OrdinalIgnoreCase), which also flagged usernames
                    // like "gitlab-bot", "ci-bot", "release-bot", or "renovate-bot". Those accounts
                    // now return IsBot = false. If the broader Contains("bot") heuristic is needed
                    // for GitLab, override here with:
                    //   IsBot = SharedPrOperations.IsBotAuthor(author) ||
                    //           author.Contains("bot", StringComparison.OrdinalIgnoreCase)
                    IsBot = SharedPrOperations.IsBotAuthor(author),
                    IsAuthor = SharedPrOperations.IsCommentAuthor(author, prAuthor),
                    FilePath = note.Position?.NewPath ?? note.Position?.OldPath,
                    Line = note.Position?.NewLine,
                    IsResolved = note.Resolvable ? note.Resolved : null,
                    IsSystemNote = note.System,
                    IsVerified = await verifier.IsVerifiedAsync(note.Author?.Id, ct)
                });
            }
        }

        return SharedPrOperations.FinalizeConversationComments(results);
    }

    // ─── Review Operations ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task SubmitPullRequestReviewAsync(
        int prNumber, string body, PullRequestReviewType type, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);

        try
        {
            // Create a simple note on the MR with the review body
            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var commentClient = client.GetMergeRequest(ProjectId).Comments(prNumber);
                    return commentClient.Add(new MergeRequestCommentCreate
                    {
                        Body = body
                    });
                },
                "SubmitReview.CreateNote", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"Merge request !{prNumber} not found in project {ProjectId}.", ex);
        }
    }

    /// <inheritdoc />
    public async Task SubmitPullRequestReviewAsync(int prNumber, ReviewSubmission submission, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(submission);

        // When Comments is empty, delegate to the body-only overload
        if (submission.Comments.Count == 0)
        {
            await SubmitPullRequestReviewAsync(prNumber, submission.Body, submission.Type, ct);
            return;
        }

        // Get MR diff version SHAs for positioning inline comments
        MergeRequestVersion? latestVersion = null;
        try
        {
            var versions = new List<MergeRequestVersion>();
            var client = await GetClientAsync(ct);
            var mrClient = client.GetMergeRequest(ProjectId);
            await foreach (var v in mrClient.GetVersionsAsync(prNumber).WithCancellation(ct))
            {
                versions.Add(v);
            }

            latestVersion = versions
                .OrderByDescending(v => v.CreatedAt)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to get MR versions for !{PrNumber}, inline comments will fall back to notes", prNumber);
        }

        // Post the summary body as a note first
        try
        {
            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var commentClient = client.GetMergeRequest(ProjectId).Comments(prNumber);
                    return commentClient.Add(new MergeRequestCommentCreate
                    {
                        Body = submission.Body
                    });
                },
                "SubmitReview.CreateSummaryNote", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"Merge request !{prNumber} not found in project {ProjectId}.", ex);
        }

        // Create discussion threads for each inline comment
        foreach (var comment in submission.Comments)
        {
            try
            {
                if (latestVersion is not null)
                {
                    // Attempt inline discussion thread with position
                    await ExecuteWriteWithResilienceAsync(
                        client =>
                        {
                            var discussionClient = client.GetMergeRequest(ProjectId).Discussions(prNumber);
                            return Task.Run(() => discussionClient.Add(new MergeRequestDiscussionCreate
                            {
                                Body = comment.Body,
                                Position = new Position
                                {
                                    BaseSha = new Sha1(latestVersion.BaseCommitSha),
                                    HeadSha = new Sha1(latestVersion.HeadCommitSha),
                                    StartSha = new Sha1(latestVersion.StartCommitSha),
                                    PositionType = new DynamicEnum<PositionType>(NGitLab.Models.PositionType.Text),
                                    OldPath = comment.Path,
                                    NewPath = comment.Path,
                                    NewLine = comment.Line
                                }
                            }), ct);
                        },
                        $"SubmitReview.InlineComment({comment.Path}:{comment.Line})", ct);
                }
                else
                {
                    // No version info — fall back to non-inline note
                    await CreateFallbackNoteAsync(prNumber, comment, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
            {
                // Position error — fall back to non-inline note with file/line in body
                Log.Warning(ex,
                    "Failed to create inline comment on !{PrNumber} at {Path}:{Line}, falling back to note",
                    prNumber, comment.Path, comment.Line);

                try
                {
                    await CreateFallbackNoteAsync(prNumber, comment, ct);
                }
                catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException)
                {
                    Log.Warning(fallbackEx,
                        "Failed to create fallback note for !{PrNumber} at {Path}:{Line}",
                        prNumber, comment.Path, comment.Line);
                }
            }
        }
    }

    // ─── Dismiss Previous Reviews ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task DismissPreviousReviewAsync(int prNumber, string marker, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(reason);

        // Get all discussions and resolve threads containing the marker
        var discussions = await ExecuteWithResilienceAsync(
            client =>
            {
                var discussionClient = client.GetMergeRequest(ProjectId).Discussions(prNumber);
                return Task.Run(() => discussionClient.All.ToList(), ct);
            },
            "DismissPreviousReview.GetDiscussions", ct);

        var verifier = new AuthorVerifier(this);
        var matchingThreads = new List<MergeRequestDiscussion>();
        foreach (var d in discussions)
        {
            foreach (var n in d.Notes ?? [])
            {
                if (n.Body?.Contains(marker, StringComparison.Ordinal) == true
                    && await verifier.VerifyAsync(n.Author?.Id, ct))
                {
                    matchingThreads.Add(d);
                    break;
                }
            }
        }

        if (matchingThreads.Count == 0)
        {
            return; // No-op when no matching threads found
        }

        Log.Information(
            "Found {Count} previous review thread(s) to resolve on MR !{PrNumber}",
            matchingThreads.Count, prNumber);

        await SharedPrOperations.RunDismissLoopAsync(
            matchingThreads,
            async (thread, token) =>
            {
                await ExecuteWriteWithResilienceAsync(
                    client =>
                    {
                        var discussionClient = client.GetMergeRequest(ProjectId).Discussions(prNumber);
                        return Task.Run(() => discussionClient.Resolve(new MergeRequestDiscussionResolve
                        {
                            Id = thread.Id,
                            Resolved = true
                        }), token);
                    },
                    $"DismissPreviousReview.Resolve({thread.Id})", token);
            },
            thread => thread.Id,
            "discussion thread",
            prNumber,
            ct);

        // Log the reason (GitLab's resolve API does not accept a reason message)
        Log.Debug("Dismissed previous reviews on MR !{PrNumber} with reason: {Reason}", prNumber, reason);
    }

    // ─── Find and Update Review Comments ─────────────────────────────────────────

    /// <inheritdoc />
    public async Task<long?> FindExistingReviewCommentAsync(int prNumber, string marker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(marker);

        var notes = await ExecuteWithResilienceAsync(
            client =>
            {
                var commentClient = client.GetMergeRequest(ProjectId).Comments(prNumber);
                return Task.Run(() => commentClient.All.ToList(), ct);
            },
            "FindExistingReviewComment.GetNotes", ct);

        var verifier = new AuthorVerifier(this);
        foreach (var n in notes.Where(n => n.Body?.Contains(marker, StringComparison.Ordinal) == true))
        {
            if (await verifier.VerifyAsync(n.Author?.Id, ct))
                return n.Id;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task UpdateReviewCommentAsync(int prNumber, long commentId, string body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);

        try
        {
            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var commentClient = client.GetMergeRequest(ProjectId).Comments(prNumber);
                    return commentClient.Edit(commentId, new MergeRequestCommentEdit
                    {
                        Body = body
                    });
                },
                "UpdateReviewComment", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"Merge request !{prNumber} or note {commentId} not found in project {ProjectId}.", ex);
        }
    }

    // ─── Private Helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Parses text for closing keyword patterns (Closes/Fixes/Resolves #N) and adds
    /// matched issue IIDs to the provided set.
    /// </summary>
    private static void ParseClosingKeywords(string? text, HashSet<string> issueNumbers)
    {
        IssueReferenceParser.ParseClosingKeywords(text, issueNumbers);
    }

    /// <summary>
    /// Creates a non-inline discussion note as a fallback when inline positioning fails.
    /// Includes the file path and line number in the body text.
    /// Wrapped in the write resilience pipeline for consistency.
    /// </summary>
    private async Task CreateFallbackNoteAsync(
        int prNumber,
        ReviewComment comment,
        CancellationToken ct)
    {
        var fallbackBody = $"**{comment.Path}:{comment.Line}**\n\n{comment.Body}";
        await ExecuteWriteWithResilienceAsync(
            client =>
            {
                var discussionClient = client.GetMergeRequest(ProjectId).Discussions(prNumber);
                return Task.Run(() => discussionClient.Add(new MergeRequestDiscussionCreate
                {
                    Body = fallbackBody
                }), ct);
            },
            "CreateFallbackNote", ct);
    }

    /// <summary>
    /// Retrieves review comments from MR discussions, filtering out pipeline-generated comments and system notes.
    /// Returns up to 50 comments ordered by creation date, via <see cref="SharedPrOperations.FinalizeReviewComments"/>.
    /// </summary>
    private async Task<IReadOnlyList<PullRequestReviewComment>> GetMergeRequestReviewCommentsAsync(
        long mrIid, CancellationToken ct)
    {
        try
        {
            var discussions = await ExecuteWithResilienceAsync(
                c =>
                {
                    var discussionClient = c.GetMergeRequest(ProjectId).Discussions(mrIid);
                    return Task.Run(() => discussionClient.All.ToList(), ct);
                },
                "GetMergeRequestReviewComments", ct);

            var verifier = new AuthorVerifier(this);
            var projected = new List<PullRequestReviewComment>();
            foreach (var n in discussions.SelectMany(d => d.Notes ?? Enumerable.Empty<MergeRequestComment>()).Where(n => !n.System))
            {
                projected.Add(new PullRequestReviewComment
                {
                    Id = n.Id.ToString(),
                    Body = n.Body ?? string.Empty,
                    Author = n.Author?.Username ?? string.Empty,
                    CreatedAt = n.CreatedAt.ToUniversalTime(),
                    Path = null, // GitLab discussion notes don't expose path at the note level easily
                    IsVerified = await verifier.IsVerifiedAsync(n.Author?.Id, ct)
                });
            }

            return SharedPrOperations.FinalizeReviewComments(projected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to retrieve review comments for MR !{MrIid}", mrIid);
            return Array.Empty<PullRequestReviewComment>();
        }
    }
}
