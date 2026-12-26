using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Octokit;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Infrastructure.GitHub;

public partial class GitHubRepositoryProvider
{
    // ── Auto-branch-update (spec 040) ─────────────────────────────────────────

    /// <inheritdoc />
    public async Task<PrMergeabilityStatus> IsPullRequestBehindBaseAsync(int prNumber, CancellationToken ct)
    {
        var pr = await ExecuteWithResilienceAsync(
            client => client.PullRequest.Get(Owner, Repo, prNumber),
            "IsPullRequestBehindBase", ct);

        // IMPORTANT: Blocked MUST map to PrMergeabilityStatus.Blocked, not UpToDate or Conflicted.
        // GitHub returns "blocked" for the full CI run duration (5–30+ min) when required checks
        // are configured. Any other mapping would prematurely free the concurrency slot.
        // Unstable = non-required checks pending/failing; required CI may still be running.
        //
        // pr.MergeableState is StringEnum<MergeableState>; switch on the string value.
        return pr.MergeableState?.StringValue switch
        {
            "behind" => PrMergeabilityStatus.Behind,
            "clean" => PrMergeabilityStatus.UpToDate,
            "dirty" => PrMergeabilityStatus.Conflicted, // merge conflict — trigger rework
            "draft" => PrMergeabilityStatus.UpToDate,
            "has_hooks" => PrMergeabilityStatus.UpToDate,
            "unstable" => PrMergeabilityStatus.UpToDate,   // non-required checks only; not a conflict
            "blocked" => PrMergeabilityStatus.Blocked,    // required checks pending/failing — CI still running
            "unknown" => PrMergeabilityStatus.Unknown,    // initial async computation (lasts seconds)
            null => PrMergeabilityStatus.Unknown,
            _ => PrMergeabilityStatus.Unknown     // unknown future values: conservative
        };
    }

    /// <inheritdoc />
    public async Task UpdatePullRequestBranchAsync(int prNumber, CancellationToken ct)
    {
        // Octokit has no typed method for PUT /repos/{owner}/{repo}/pulls/{number}/update-branch.
        // Use the raw IConnection — note: IConnection.Put<T> has no CancellationToken overload.
        // Use client.Connection.BaseAddress (includes /api/v3 for non-github.com hosts)
        // so the URL is consistent with all other Octokit API calls.
        var client = await GetClientAsync(ct);
        var baseAddress = client.Connection.BaseAddress;
        var uri = new Uri(baseAddress, $"repos/{Owner}/{Repo}/pulls/{prNumber}/update-branch");
        await client.Connection.Put<object>(uri, new { }); // NOSONAR S8949 — no ct overload on IConnection.Put
        Log.Information("Triggered server-side branch update for PR #{PrNumber} in {Owner}/{Repo}",
            prNumber, Owner, Repo);
    }

    /// <summary>The items of a GraphQL connection.</summary>
    private const string NodesProperty = "nodes";

    private const string HeadCommitChecksQuery =
        "query($owner: String!, $repo: String!, $number: Int!) { repository(owner: $owner, name: $repo) { pullRequest(number: $number) { commits(last: 1) { nodes { commit { statusCheckRollup { contexts(first: 100) { nodes { ... on CheckRun { name startedAt conclusion isRequired(pullRequestNumber: $number) } ... on StatusContext { context state isRequired(pullRequestNumber: $number) } } } } } } } } } }";

    /// <inheritdoc />
    public async Task<bool> HasFailedRequiredCheckAsync(int prNumber, CancellationToken ct)
    {
        var graphqlBody = JsonSerializer.Serialize(new
        {
            query = HeadCommitChecksQuery,
            variables = new { owner = Owner, repo = Repo, number = prNumber }
        });
        var response = await ExecuteWithResilienceAsync(
            client => client.Connection.Post<object>(
                DeriveGraphQlUri(), graphqlBody, "application/json", "application/json",
                cancellationToken: ct),
            "HasFailedRequiredCheck", ct, isGraphQL: true);
        ThrowIfGraphQlErrors(response.HttpResponse.Body, "statusCheckRollup");

        using var document = JsonDocument.Parse((string)response.HttpResponse.Body);
        var rollup = document.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest")
            .GetProperty("commits").GetProperty(NodesProperty)[0].GetProperty("commit").GetProperty("statusCheckRollup");

        // The rollup is null as long as no check has been reported for the commit.
        return rollup.ValueKind != JsonValueKind.Null
               && HasFailedRequiredCheck(rollup.GetProperty("contexts").GetProperty(NodesProperty));
    }

    /// <summary>
    /// Whether a required check failed. The other checks do not block the merge, so they are ignored. A commit can hold
    /// several runs of one check (a re-run, a second event); only the latest one counts.
    /// </summary>
    private static bool HasFailedRequiredCheck(JsonElement checks)
    {
        var required = checks.EnumerateArray().Where(check => check.GetProperty("isRequired").GetBoolean()).ToList();

        // A run without a start time is queued, so it is the latest one. A run has no conclusion until it is finished.
        var runs = required
            .Where(check => check.TryGetProperty("name", out _))
            .GroupBy(run => run.GetProperty("name").GetString())
            .Select(sameName => sameName.MaxBy(run => run.GetProperty("startedAt").GetString() ?? "9", StringComparer.Ordinal))
            .Select(run => run.GetProperty("conclusion").GetString());
        var statuses = required
            .Where(check => check.TryGetProperty("context", out _))
            .Select(status => status.GetProperty("state").GetString());

        return runs.Concat(statuses).Any(result => result is "FAILURE" or "ERROR" or "TIMED_OUT" or "STARTUP_FAILURE");
    }

    // ── Branch cleanup (spec 040) ─────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListAgentBranchesAsync(CancellationToken ct)
    {
        // Fetch all branches with pagination — GitHub returns 30 per page by default.
        var branches = await ExecuteWithResilienceAsync(
            client => client.Repository.Branch.GetAll(Owner, Repo,
                new ApiOptions { PageSize = 100 }),
            "ListAgentBranches", ct);

        return branches
            .Select(b => b.Name)
            .Where(name => name.StartsWith(PipelineConstants.BranchPrefix, StringComparison.Ordinal))
            .ToList()
            .AsReadOnly();
    }

    /// <inheritdoc />
    public async Task DeleteBranchAsync(BranchName branchName, CancellationToken ct)
    {
        try
        {
            await ExecuteWithResilienceAsync(
                client => client.Git.Reference.Delete(Owner, Repo, $"refs/heads/{branchName}"),
                "DeleteBranch", ct);
            Log.Information("Housekeeping: deleted stale branch {BranchName} in {Owner}/{Repo}",
                branchName, Owner, Repo);
        }
        catch (NotFoundException)
        {
            // 404 — branch already gone (no-op)
            Log.Debug("Housekeeping: branch {BranchName} not found in {Owner}/{Repo} — already deleted", // NOSONAR S6667 — expected 404; the message says so
                branchName, Owner, Repo);
        }
        catch (ApiValidationException ex) when (ex.Message.Contains("Reference does not exist",
            StringComparison.OrdinalIgnoreCase))
        {
            // 422 — GitHub returns this when the ref doesn't exist (no-op)
            Log.Debug("Housekeeping: branch {BranchName} does not exist in {Owner}/{Repo} — skipping", // NOSONAR S6667 — expected "Reference does not exist"; the message says so
                branchName, Owner, Repo);
        }
    }

    // ── PR CRUD ───────────────────────────────────────────────────────────────

    public async Task<string> CreatePullRequestAsync(PullRequestInfo prInfo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prInfo);

        var newPr = new NewPullRequest(prInfo.Title, prInfo.BranchName, prInfo.BaseBranch)
        {
            Body = prInfo.Body,
            Draft = prInfo.IsDraft
        };

        var pr = await ExecuteWithResilienceAsync(
            client => client.PullRequest.Create(Owner, Repo, newPr),
            "CreatePullRequest", ct);
        return pr.HtmlUrl;
    }

    /// <inheritdoc />
    public async Task<PullRequestState> GetPullRequestStateAsync(int prNumber, CancellationToken ct)
    {
        var pr = await ExecuteWithResilienceAsync(
            client => client.PullRequest.Get(Owner, Repo, prNumber),
            "GetPullRequestState", ct);

        // GitHub uses state="closed" for both merged and closed-without-merge.
        // The Merged boolean disambiguates the two cases.
        if (pr.Merged)
            return PullRequestState.Merged;

        if (pr.State.Value == ItemState.Closed)
            return PullRequestState.Closed;

        return PullRequestState.Open;
    }

    public async Task<IReadOnlyList<LinkedPullRequest>> GetAgentPullRequestsAsync(
        IssueIdentifier issueIdentifier, CancellationToken ct)
    {
        if (issueIdentifier.Value is null)
            return Array.Empty<LinkedPullRequest>();

        var branchPrefix = $"{PipelineConstants.BranchPrefix}{issueIdentifier}-";

        // 1. Server-side search for matching PRs (head: qualifier does prefix matching)
        var searchRequest = new SearchIssuesRequest
        {
            Type = IssueTypeQualifier.PullRequest,
            State = ItemState.Open,
            Head = branchPrefix,
            Repos = new RepositoryCollection { { Owner, Repo } }
        };
        var searchResult = await ExecuteWithResilienceAsync(
            client => client.Search.SearchIssues(searchRequest),
            "GetAgentPullRequests.Search", ct);

        if (searchResult.Items.Count == 0)
            return Array.Empty<LinkedPullRequest>();

        // 2. Parallel detail fetch with bounded concurrency (≤3 concurrent)
        using var semaphore = new SemaphoreSlim(3, 3);
        var tasks = searchResult.Items.Select(async item =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var detailed = await ExecuteWithResilienceAsync(
                    client => client.PullRequest.Get(Owner, Repo, item.Number),
                    "GetAgentPullRequests.Get", ct);

                // A fork names its own branches, so a fork PR is never the pipeline's, whatever its branch is called.
                if (!IsSameRepository(detailed.Head.Repository?.Id, detailed.Base.Repository?.Id))
                    return null;

                var reviewComments = await ExecuteWithResilienceAsync(
                    client => client.PullRequest.ReviewComment.GetAll(Owner, Repo, item.Number,
                        new ApiOptions { PageSize = PipelineConstants.DefaultPageSize, PageCount = PipelineConstants.MaxPrCommentPages }),
                    "GetAgentPullRequests.ReviewComments", ct);
                var conversationComments = await ExecuteWithResilienceAsync(
                    client => client.Issue.Comment.GetAllForIssue(Owner, Repo, item.Number, // NOSONAR CA2016 — Octokit.NET 14.0.0 does not expose a CancellationToken overload for this method
                        new ApiOptions { PageSize = PipelineConstants.DefaultPageSize, PageCount = PipelineConstants.MaxPrCommentPages }),
                    "GetAgentPullRequests.ConversationComments", ct);
                var reviews = await ExecuteWithResilienceAsync(
                    client => client.PullRequest.Review.GetAll(Owner, Repo, item.Number), // NOSONAR CA2016 — Octokit.NET 14.0.0 does not expose a CancellationToken overload for this method
                    "GetAgentPullRequests.Reviews", ct);

                var projected = new List<Pipeline.Models.PullRequestReviewComment>();

                // NOTE [WARNING]: IsVerifiedAuthorAsync deliberately propagates a lookup failure other than a
                // 404 or a "push access" 403 (a rate-limit 403, a 5xx that outlasts the retries), so one failed
                // lookup faults this whole listing. DetectReworkStep catches every non-cancellation exception
                // and falls back to RunMode.New, so a transient permission lookup can make an existing agent PR
                // look absent and risk a duplicate branch or PR. The issue forbids reading a failed lookup as
                // "not verified" (GetAgentPullRequestsAsync_LookupFails_Throws pins the throw). Decide whether
                // DetectReworkStep should tell this failure apart from "no PR found".

                // NOTE [WARNING]: c.Body is the raw Octokit PullRequestReviewComment.Body,
                // which can be null for certain approval reviews. The null-coalescing guard
                // here (Body = c.Body ?? string.Empty) is already present, so this arm is
                // safe. However, note that the reviews concat arm below assigns r.Body
                // directly (without ?? string.Empty). Although that arm is guarded upstream
                // by .Where(r => !string.IsNullOrWhiteSpace(r.Body)), if Body is somehow
                // null at that point, CommentMarkers.IsPipelineGeneratedComment inside
                // FinalizeReviewComments would receive null. Verify CommentMarkers.cs
                // null-guards its parameter, or add ?? string.Empty to r.Body in the
                // reviews projection below.
                foreach (var c in reviewComments)
                {
                    projected.Add(new Pipeline.Models.PullRequestReviewComment
                    {
                        Id = c.Id.ToString(),
                        Body = c.Body ?? string.Empty,
                        Author = c.User?.Login ?? string.Empty,
                        CreatedAt = c.CreatedAt.UtcDateTime,
                        Path = c.Path,
                        IsVerified = await IsVerifiedAuthorAsync(
                            c.AuthorAssociation.StringValue, c.User?.Type == AccountType.Bot, c.User?.Login, ct)
                    });
                }

                foreach (var c in conversationComments)
                {
                    projected.Add(new Pipeline.Models.PullRequestReviewComment
                    {
                        Id = c.Id.ToString(),
                        Body = c.Body ?? string.Empty,
                        Author = c.User?.Login ?? string.Empty,
                        CreatedAt = c.CreatedAt.UtcDateTime,
                        Path = null,
                        IsVerified = await IsVerifiedAuthorAsync(
                            c.AuthorAssociation.StringValue, c.User?.Type == AccountType.Bot, c.User?.Login, ct)
                    });
                }

                // NOTE [WARNING]: The pre-refactoring code also had
                // !string.IsNullOrWhiteSpace(r.Body) in a .Where() guard before projecting
                // reviews, which meant reviews with null/whitespace bodies were excluded before
                // reaching FinalizeReviewComments. The current code keeps the guard but feeds
                // r.Body (possibly null) directly into PullRequestReviewComment.Body. A review
                // with a non-whitespace pipeline-generated body is still filtered by
                // FinalizeReviewComments; an approval review with no body is still dropped by
                // the .Where() guard below. The behaviour is equivalent for current inputs, but
                // if Body is ever null here r.Body assignment would set Body = null rather than
                // string.Empty. Consider adding ?? string.Empty for defensive consistency.
                foreach (var r in reviews.Where(r => !string.IsNullOrWhiteSpace(r.Body)))
                {
                    projected.Add(new Pipeline.Models.PullRequestReviewComment
                    {
                        Id = r.Id.ToString(),
                        Body = r.Body,
                        Author = r.User?.Login ?? string.Empty,
                        CreatedAt = r.SubmittedAt.UtcDateTime,
                        Path = null,
                        IsVerified = await IsVerifiedAuthorAsync(
                            r.AuthorAssociation.StringValue, r.User?.Type == AccountType.Bot, r.User?.Login, ct)
                    });
                }

                var allComments = SharedPrOperations.FinalizeReviewComments(projected);

                return (LinkedPullRequest?)new LinkedPullRequest
                {
                    Number = detailed.Number,
                    BranchName = detailed.Head.Ref,
                    Url = detailed.HtmlUrl,
                    IsDraft = detailed.Draft,
                    IsMergeable = detailed.Mergeable,
                    ReviewComments = allComments
                };
            }
            finally
            {
                semaphore.Release();
            }
        });

        var results = await Task.WhenAll(tasks);
        return results.OfType<LinkedPullRequest>().ToList();
    }

    /// <summary>
    /// Whether a pull request's head and base are in the same repository. A missing id counts as another
    /// repository: GitHub reports no head repository once the fork was deleted.
    /// </summary>
    private static bool IsSameRepository(long? headRepositoryId, long? baseRepositoryId) =>
        headRepositoryId is > 0 && headRepositoryId == baseRepositoryId;

    public async Task UpdatePullRequestAsync(int prNumber, string? body, bool? markReady, CancellationToken ct)
    {
        try
        {
            if (body != null)
            {
                await ExecuteWithResilienceAsync(
                    client => client.PullRequest.Update(Owner, Repo, prNumber,
                        new PullRequestUpdate { Body = body }),
                    "UpdatePullRequest", ct);
            }

            // Change draft status only when markReady has an explicit value.
            // null = body-only update; leave draft state untouched.
            // GitHub REST API doesn't support changing draft status — requires GraphQL mutation.
            if (markReady == true)
            {
                try
                {
                    var pr = await ExecuteWithResilienceAsync(
                        client => client.PullRequest.Get(Owner, Repo, prNumber),
                        "GetPullRequestForDraftCheck", ct);

                    if (pr.Draft)
                    {
                        var client = await GetClientAsync(ct);
                        // TODO: This GraphQL mutation is issued directly via client.Connection.Post, bypassing
                        // ExecuteWithResilienceAsync. Consequently: (1) github.api.requests is not emitted for
                        // this call, and (2) github.rate_limit.remaining{resource=graphql} is never updated here.
                        // To fix, wrap GraphQL mutations in ExecuteWithResilienceAsync with isGraphQL:true.
                        var graphqlBody = JsonSerializer.Serialize(new
                        {
                            query = "mutation($pullRequestId: ID!) { markPullRequestReadyForReview(input: {pullRequestId: $pullRequestId}) { pullRequest { isDraft } } }",
                            variables = new { pullRequestId = pr.NodeId }
                        });
                        var response = await client.Connection.Post<object>(
                            DeriveGraphQlUri(), graphqlBody, "application/json", "application/json",
                            cancellationToken: ct);
                        ThrowIfGraphQlErrors(response.HttpResponse.Body, "markPullRequestReadyForReview");
                        Log.Information("Marked PR #{PrNumber} as ready for review", prNumber);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "Failed to mark PR #{PrNumber} as ready for review (non-fatal)", prNumber);
                }
            }
            else if (markReady == false)
            {
                // Convert to draft if currently ready-for-review.
                // GitHub REST API does not support changing draft status — requires GraphQL mutation.
                try
                {
                    // TODO: The GET below is always issued for every markReady=false call, even when the PR is already
                    // draft. A GET failure is silently swallowed by the catch below, collapsing "already-draft" and
                    // "GET failed" into the same no-op outcome with no way to distinguish them from the caller.
                    // Consider returning the PR object from the preceding PATCH (if the Octokit client exposes it)
                    // to avoid the extra round-trip and make the two failure modes distinguishable.
                    var pr = await ExecuteWithResilienceAsync(
                        client => client.PullRequest.Get(Owner, Repo, prNumber),
                        "GetPullRequestForDraftConversion", ct);

                    if (!pr.Draft)
                    {
                        var client = await GetClientAsync(ct);
                        // TODO: This GraphQL mutation is issued directly via client.Connection.Post, bypassing
                        // ExecuteWithResilienceAsync. Consequently: (1) github.api.requests is not emitted for
                        // this call, and (2) github.rate_limit.remaining{resource=graphql} is never updated here.
                        // To fix, wrap GraphQL mutations in ExecuteWithResilienceAsync with isGraphQL:true.
                        var graphqlBody = JsonSerializer.Serialize(new
                        {
                            query = "mutation($pullRequestId: ID!) { convertPullRequestToDraft(input: {pullRequestId: $pullRequestId}) { pullRequest { isDraft } } }",
                            variables = new { pullRequestId = pr.NodeId }
                        });
                        var response = await client.Connection.Post<object>(
                            DeriveGraphQlUri(), graphqlBody, "application/json", "application/json",
                            cancellationToken: ct);
                        ThrowIfGraphQlErrors(response.HttpResponse.Body, "convertPullRequestToDraft");
                        Log.Information("Converted PR #{PrNumber} to draft", prNumber);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "Failed to convert PR #{PrNumber} to draft (non-fatal)", prNumber);
                }
            }
        }
        catch (Octokit.NotFoundException ex)
        {
            throw new InvalidOperationException(
                $"Pull request #{prNumber} not found in {Owner}/{Repo}.", ex);
        }
    }

    private static void ThrowIfGraphQlErrors(object? rawBody, string mutationName)
    {
        if (rawBody is not string body || string.IsNullOrEmpty(body))
            return;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("errors", out var errors)
                || errors.ValueKind != JsonValueKind.Array
                || errors.GetArrayLength() == 0)
            {
                return;
            }

            var messages = new List<string>();
            foreach (var entry in errors.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.String)
                {
                    messages.Add(message.GetString() ?? "");
                }
            }

            if (messages.Count == 0)
                messages.Add("(no message)");

            throw new InvalidOperationException(
                $"GitHub GraphQL {mutationName} returned errors: {string.Join("; ", messages)}");
        }
    }

    /// <inheritdoc />
    public async Task<PullRequestChangedFiles?> GetPullRequestChangedFilesAsync(int prNumber, CancellationToken ct)
    {
        var pr = await ExecuteWithResilienceAsync(
            client => client.PullRequest.Get(Owner, Repo, prNumber),
            "GetPullRequestForChangedFiles", ct);
        var files = await ExecuteWithResilienceAsync(
            client => client.PullRequest.Files(Owner, Repo, prNumber, new ApiOptions { PageSize = 100 }),
            "ListPullRequestFiles", ct);

        var paths = files
            .SelectMany(f => string.IsNullOrEmpty(f.PreviousFileName)
                ? new[] { f.FileName }
                : new[] { f.FileName, f.PreviousFileName })
            .ToList();

        // The API lists at most 3000 files and does not flag the cut, so compare with the PR's own count.
        return new PullRequestChangedFiles(paths, pr.ChangedFiles == files.Count, pr.Head.Sha);
    }

    /// <inheritdoc />
    public async Task ClosePullRequestAsync(int prNumber, CancellationToken ct)
    {
        await ExecuteWithResilienceAsync(
            client => client.PullRequest.Update(Owner, Repo, prNumber,
                new PullRequestUpdate { State = ItemState.Closed }),
            "ClosePullRequest", ct);
        Log.Information("Closed PR #{PrNumber} in {Owner}/{Repo}", prNumber, Owner, Repo);
    }

    /// <inheritdoc />
    public async Task<PagedResult<PullRequestSummary>> ListOpenPullRequestsAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, CancellationToken ct)
    {
        SharedPrOperations.ValidatePaginationArgs(page, pageSize);

        // GitHub's PR list API doesn't support label filtering directly.
        // Use the Issues API (PRs are issues on GitHub) with label filtering,
        // then fetch full PR details for items that are pull requests.
        var request = new RepositoryIssueRequest
        {
            State = ItemStateFilter.Open
        };

        if (labels is { Count: > 0 })
        {
            foreach (var label in labels)
                request.Labels.Add(label);
        }

        // apiOptions are no longer used — fetching is done in the loop below.
        // The PageSize+1 overfetch is now handled per-PR, not per-issue.
        var prsFetched = await FetchOpenPullRequestIssuesAsync(request, page, pageSize, ct);

        var hasMore = prsFetched.Count > pageSize;
        var prIssues = prsFetched.Take(pageSize).ToList();

        // Fetch full PR details for each matching issue to get Draft, Head, Base, AutoMerge.
        var items = new List<PullRequestSummary>();
        foreach (var issue in prIssues)
        {
            var pr = await FetchPullRequestDetailAsync(issue.Number, "ListOpenPullRequests.GetDetail", ct);

            // Guard against the Issues API eventual-consistency window: a PR that merged
            // between the Issues fetch (Step A) and this detail fetch (Step B) will have
            // state="closed" here. Filtering it out prevents merged PRs from entering
            // the housekeeping agentDonePrs list and triggering spurious rework swaps.
            // null state (field absent in response) → treat as non-open and filter out.
            if (IsOpen(pr))
                items.Add(await ToSummaryAsync(pr, ct));
        }

        return SharedPrOperations.BuildPagedResult(items, page, pageSize, hasMore);
    }

    /// <inheritdoc />
    public async Task<PullRequestSummary?> GetOpenPullRequestAsync(int prNumber, CancellationToken ct)
    {
        try
        {
            var pr = await FetchPullRequestDetailAsync(prNumber, "GetOpenPullRequest", ct);
            return IsOpen(pr) ? await ToSummaryAsync(pr, ct) : null;
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// A pull request's details, read with raw IConnection.Get&lt;T&gt; and a minimal DTO to capture
    /// auto_merge, which Octokit's typed PullRequest model does not expose. Octokit's
    /// SimpleJsonSerializer maps PascalCase → ruby_case automatically (e.g. AutoMerge → auto_merge,
    /// HtmlUrl → html_url) so no [Parameter] attributes are needed.
    /// </summary>
    private Task<GitHubPrDetailDto> FetchPullRequestDetailAsync(int prNumber, string operationName, CancellationToken ct) =>
        ExecuteWithResilienceAsync(
            async client =>
            {
                var uri = new Uri(client.Connection.BaseAddress, $"repos/{Owner}/{Repo}/pulls/{prNumber}");
                var response = await client.Connection.Get<GitHubPrDetailDto>(
                    uri, null, "application/vnd.github+json", ct);
                return response.Body;
            },
            operationName, ct);

    private static bool IsOpen(GitHubPrDetailDto pr) => string.Equals(pr.State, "open", StringComparison.OrdinalIgnoreCase);

    private async Task<PullRequestSummary> ToSummaryAsync(GitHubPrDetailDto pr, CancellationToken ct) => new()
    {
        Number = pr.Number,
        Identifier = pr.Number.ToString(),
        Title = pr.Title ?? string.Empty,
        Description = pr.Body ?? string.Empty,
        Labels = pr.Labels?.Select(l => l.Name ?? string.Empty).ToArray() ?? [],
        BranchName = pr.Head?.Ref ?? string.Empty,
        TargetBranch = pr.Base?.Ref ?? string.Empty,
        Url = pr.HtmlUrl ?? string.Empty,
        IsDraft = pr.Draft,
        Author = pr.User?.Login,
        IsAuthorVerified = await IsVerifiedAuthorAsync(
            pr.AuthorAssociation,
            string.Equals(pr.User?.Type, "Bot", StringComparison.OrdinalIgnoreCase),
            pr.User?.Login,
            ct),
        CreatedAt = pr.CreatedAt.UtcDateTime,
        HasAutoMerge = pr.AutoMerge is not null,
        IsFromFork = !IsSameRepository(pr.Head?.Repo?.Id, pr.Base?.Repo?.Id),
    };

    private async Task<List<Octokit.Issue>> FetchOpenPullRequestIssuesAsync(
        RepositoryIssueRequest request, int page, int pageSize, CancellationToken ct)
    {
        // GitHub's Issues API mixes PRs and plain issues. We need pageSize+1 PRs to detect
        // HasMore, but fetching pageSize+1 issues is insufficient when many issues are not PRs.
        // Strategy: fetch batches of issues (up to 100 per GitHub page) and collect PRs until
        // we have pageSize+1 or exhaust all issues. Skip (page-1)*pageSize PRs to implement
        // server-side pagination entirely client-side over the sequential issue stream.
        const int FetchMultiplier = 3;
        var fetchSize = Math.Min(pageSize * FetchMultiplier, 100);
        var target = pageSize + 1; // one extra to detect HasMore
        var prsToSkip = (page - 1) * pageSize;
        var prsSkipped = 0;
        var prsFetched = new List<Octokit.Issue>();

        for (var attempt = 0; attempt < 10 && prsFetched.Count < target; attempt++)
        {
            var batch = await ExecuteWithResilienceAsync(
                client => client.Issue.GetAllForRepository(Owner, Repo, request,
                    new ApiOptions { PageSize = fetchSize, StartPage = attempt + 1, PageCount = 1 }),
                "ListOpenPullRequests", ct);

            if (batch.Count == 0) break;

            prsSkipped = CollectPullRequestIssues(batch, prsFetched, prsSkipped, prsToSkip, target);

            if (batch.Count < fetchSize) break; // last page of issues from GitHub
        }

        return prsFetched;
    }

    // Appends the pull requests in batch to prsFetched (after skipping prsToSkip of them overall)
    // until target is reached; returns the updated skipped count.
    private static int CollectPullRequestIssues(
        IReadOnlyList<Octokit.Issue> batch, List<Octokit.Issue> prsFetched, int prsSkipped, int prsToSkip, int target)
    {
        foreach (var issue in batch)
        {
            if (issue.PullRequest == null) continue;
            if (prsSkipped < prsToSkip) { prsSkipped++; continue; }
            prsFetched.Add(issue);
            if (prsFetched.Count >= target) break;
        }

        return prsSkipped;
    }

    /// <inheritdoc />
    public async Task AddPrLabelAsync(int prNumber, string label, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(label);

        await ExecuteWithResilienceAsync(
            client => client.Issue.Labels.AddToIssue(Owner, Repo, prNumber, new[] { label }),
            "AddPrLabel", ct);
    }

    /// <inheritdoc />
    public async Task RemovePrLabelAsync(int prNumber, string label, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(label);

        try
        {
            await ExecuteWithResilienceAsync(
                async client => { await client.Issue.Labels.RemoveFromIssue(Owner, Repo, prNumber, label); return true; },
                "RemovePrLabel", ct);
        }
        catch (Octokit.NotFoundException)
        {
            // Label not present on PR — no-op
        }
    }

    /// <inheritdoc />
    public Task<bool> EnsureAgentLabelsForPullRequestsAsync(CancellationToken ct)
    {
        // On GitHub, PRs share the issues label namespace — labels created for issues
        // are already available for PRs. No additional setup needed.
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ExtractLinkedIssuesAsync(int prNumber, CancellationToken ct)
    {
        var issueNumbers = new HashSet<string>(StringComparer.Ordinal);

        // Priority (a): Try GitHub timeline events API for closing references
        try
        {
            var events = await ExecuteWithResilienceAsync(
                client => client.Issue.Timeline.GetAllForIssue(Owner, Repo, prNumber,
                    new ApiOptions { PageSize = PipelineConstants.DefaultPageSize, PageCount = PipelineConstants.MaxTimelineEventPages }),
                "ExtractLinkedIssues.Timeline", ct);

            foreach (var evt in events)
            {
                // Look for cross-referenced events that indicate closing references.
                // Filter out events where the source is a PR (evt.Source.Issue.PullRequest != null):
                // GitHub fires these when another PR mentions this one, but we only want linked
                // *issues*, not back-references from other PRs (which can include the PR's own number).
                if (evt.Event == EventInfoState.Crossreferenced
                    && evt.Source?.Issue != null
                    && evt.Source.Issue.PullRequest == null)
                {
                    issueNumbers.Add(evt.Source.Issue.Number.ToString());
                }
            }

        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to extract linked issues via timeline API for PR #{PrNumber}, falling back to parsing", prNumber);
        }

        // Priority (b) and (c): Parse PR title and body for issue references.
        // Title uses full ParseIssueReferences (short, unambiguous, always contains (#N)).
        // Body uses ParseClosingKeywords only (Closes/Fixes/Resolves #N) — the broad SimpleHashPattern
        // picks up any bare #N in the body prose (e.g., "PR #2194" in AI review text), which can
        // return spurious numbers including the PR's own number.
        // GetPr is guarded independently so a transient failure here does not discard timeline results.
        Octokit.PullRequest? pr = null;
        try
        {
            pr = await ExecuteWithResilienceAsync(
                client => client.PullRequest.Get(Owner, Repo, prNumber),
                "ExtractLinkedIssues.GetPr", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Failed to fetch PR metadata for #{PrNumber}, skipping title/body parsing", prNumber);
        }

        if (pr is not null)
        {
            // Title first (priority b) — full patterns including (#N) parenthetical convention
            ParseIssueReferences(pr.Title, issueNumbers);
            // Body (priority c) — closing keywords only to avoid false positives from prose mentions
            IssueReferenceParser.ParseClosingKeywords(pr.Body, issueNumbers);
        }

        return issueNumbers.ToList().AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Pipeline.Models.PrConversationComment>> ListPullRequestCommentsAsync(
        int prNumber, string prAuthor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prAuthor);

        var results = new List<Pipeline.Models.PrConversationComment>();

        // Fetch general discussion comments (issue comments on the PR)
        var issueComments = await ExecuteWithResilienceAsync(
            client => client.Issue.Comment.GetAllForIssue(Owner, Repo, prNumber,
                new ApiOptions { PageSize = PipelineConstants.DefaultPageSize, PageCount = PipelineConstants.MaxPrCommentPages }),
            "ListPrComments.IssueComments", ct);

        foreach (var c in issueComments)
        {
            var author = c.User?.Login ?? "";
            results.Add(new Pipeline.Models.PrConversationComment
            {
                Author = author,
                CreatedAt = c.CreatedAt.UtcDateTime,
                Body = c.Body ?? string.Empty,
                IsBot = c.User?.Type == AccountType.Bot || SharedPrOperations.IsBotAuthor(author),
                IsAuthor = SharedPrOperations.IsCommentAuthor(author, prAuthor),
                FilePath = null,
                Line = null,
                IsResolved = null,
                IsVerified = await IsVerifiedAuthorAsync(
                    c.AuthorAssociation.StringValue, c.User?.Type == AccountType.Bot, c.User?.Login, ct)
            });
        }

        // Fetch review comments (inline comments on specific code lines)
        var reviewComments = await ExecuteWithResilienceAsync(
            client => client.PullRequest.ReviewComment.GetAll(Owner, Repo, prNumber,
                new ApiOptions { PageSize = PipelineConstants.DefaultPageSize, PageCount = PipelineConstants.MaxPrCommentPages }),
            "ListPrComments.ReviewComments", ct);

        var threads = reviewComments.Count > 0
            ? await GetReviewThreadStatesAsync(prNumber, ct)
            : new Dictionary<long, (int? Line, bool IsResolved)>();

        foreach (var c in reviewComments)
        {
            var author = c.User?.Login ?? "";
            var known = threads.TryGetValue(c.Id, out var thread);
            results.Add(new Pipeline.Models.PrConversationComment
            {
                Author = author,
                CreatedAt = c.CreatedAt.UtcDateTime,
                Body = c.Body ?? string.Empty,
                IsBot = c.User?.Type == AccountType.Bot || SharedPrOperations.IsBotAuthor(author),
                IsAuthor = SharedPrOperations.IsCommentAuthor(author, prAuthor),
                FilePath = c.Path,
                Line = known ? thread.Line : null,
                IsResolved = known ? thread.IsResolved : null,
                IsVerified = await IsVerifiedAuthorAsync(
                    c.AuthorAssociation.StringValue, c.User?.Type == AccountType.Bot, c.User?.Login, ct)
            });
        }

        // Fetch PR review bodies (REQUEST_CHANGES / APPROVE / COMMENT reviews with body text).
        // These are distinct from inline review comments — they are the top-level review summary
        // submitted via GitHub's review workflow and are not returned by the other two APIs.
        var reviews = await ExecuteWithResilienceAsync(
            client => client.PullRequest.Review.GetAll(Owner, Repo, prNumber),
            "ListPrComments.Reviews", ct);

        foreach (var r in reviews)
        {
            if (string.IsNullOrWhiteSpace(r.Body)) continue;
            var author = r.User?.Login ?? "";
            results.Add(new Pipeline.Models.PrConversationComment
            {
                Author = author,
                CreatedAt = r.SubmittedAt.UtcDateTime,
                Body = r.Body,
                IsBot = r.User?.Type == AccountType.Bot || SharedPrOperations.IsBotAuthor(author),
                IsAuthor = SharedPrOperations.IsCommentAuthor(author, prAuthor),
                FilePath = null,
                Line = null,
                IsResolved = null,
                IsVerified = await IsVerifiedAuthorAsync(
                    r.AuthorAssociation.StringValue, r.User?.Type == AccountType.Bot, r.User?.Login, ct)
            });
        }

        return SharedPrOperations.FinalizeConversationComments(results);
    }

    private const int MaxReviewThreadPages = 10;

    private const string ReviewThreadsQuery =
        "query($owner: String!, $repo: String!, $number: Int!, $cursor: String) { repository(owner: $owner, name: $repo) { pullRequest(number: $number) { reviewThreads(first: 100, after: $cursor) { pageInfo { hasNextPage endCursor } nodes { isResolved line diffSide comments(first: 100) { nodes { fullDatabaseId } } } } } } }";

    /// <summary>
    /// The current line and the resolved state of each inline review comment, by comment id. REST does not report the
    /// resolved state, and Octokit does not expose the line. The line is null when the commented code changed since
    /// or when the comment is on a removed line, which the branch no longer has. Empty when the query fails: a comment without a line is better than one with a wrong line.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, (int? Line, bool IsResolved)>> GetReviewThreadStatesAsync(int prNumber, CancellationToken ct)
    {
        try
        {
            var states = new Dictionary<long, (int? Line, bool IsResolved)>();
            string? cursor = null;
            var hasNextPage = true;
            for (var page = 0; hasNextPage && page < MaxReviewThreadPages; page++)
            {
                var graphqlBody = JsonSerializer.Serialize(new
                {
                    query = ReviewThreadsQuery,
                    variables = new { owner = Owner, repo = Repo, number = prNumber, cursor }
                });
                var response = await ExecuteWithResilienceAsync(
                    client => client.Connection.Post<object>(
                        DeriveGraphQlUri(), graphqlBody, "application/json", "application/json",
                        cancellationToken: ct),
                    "ListPrComments.ReviewThreads", ct, isGraphQL: true);
                ThrowIfGraphQlErrors(response.HttpResponse.Body, "reviewThreads");
                (hasNextPage, cursor) = AddReviewThreadPage((string)response.HttpResponse.Body, states);
            }

            return states;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Could not read the review threads of PR #{PrNumber}; inline comments are listed without line and resolved state", prNumber);
            return new Dictionary<long, (int? Line, bool IsResolved)>();
        }
    }

    /// <summary>Adds the comments of one answer to <paramref name="states"/> and returns where the next page starts.</summary>
    private static (bool HasNextPage, string? EndCursor) AddReviewThreadPage(
        string body, Dictionary<long, (int? Line, bool IsResolved)> states)
    {
        using var document = JsonDocument.Parse(body);
        var reviewThreads = document.RootElement.GetProperty("data").GetProperty("repository")
            .GetProperty("pullRequest").GetProperty("reviewThreads");

        foreach (var thread in reviewThreads.GetProperty(NodesProperty).EnumerateArray())
        {
            var line = thread.GetProperty("line");
            var hasLine = line.ValueKind == JsonValueKind.Number && thread.GetProperty("diffSide").GetString() != "LEFT";
            var state = (hasLine ? line.GetInt32() : (int?)null, thread.GetProperty("isResolved").GetBoolean());

            foreach (var comment in thread.GetProperty("comments").GetProperty(NodesProperty).EnumerateArray())
                states[long.Parse(comment.GetProperty("fullDatabaseId").GetString()!, CultureInfo.InvariantCulture)] = state;
        }

        var pageInfo = reviewThreads.GetProperty("pageInfo");
        return (pageInfo.GetProperty("hasNextPage").GetBoolean(), pageInfo.GetProperty("endCursor").GetString());
    }

    /// <inheritdoc />
    public async Task<bool?> GetPullRequestMergedStateAsync(int prNumber, CancellationToken ct)
    {
        try
        {
            var pr = await ExecuteWithResilienceAsync(
                client => client.PullRequest.Get(Owner, Repo, prNumber),
                "GetPullRequestMergedState", ct);
            // pr.Merged is true if the PR was merged; false if closed without merging.
            return pr.Merged;
        }
        catch (Octokit.NotFoundException)
        {
            // PR not found — cannot determine outcome.
            // TODO: Note that NotFoundException is caught INSIDE the Polly lambda in
            // ExecuteWithResilienceAsync and records outcome=not_found on github.api.requests before
            // propagating. This outer catch then swallows it and returns null (outcome unknown).
            // The telemetry counter for GetPullRequestMergedState/not_found will therefore include
            // PRs that were simply deleted (404), which may inflate that outcome bucket. This is an
            // observability note rather than a correctness bug — the housekeeping path handles it
            // correctly — but keep in mind when interpreting the not_found rate for this operation.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "HousekeepingService: failed to determine merged state for PR #{PrNumber} — skipping metric", prNumber);
            return null;
        }
    }

    // ── DTOs for raw IConnection.Get<T> calls ────────────────────────────────
    // These capture only the fields we need, avoiding a dependency on Octokit's
    // typed PullRequest model while still benefiting from its SimpleJsonSerializer
    // (PascalCase → ruby_case mapping is automatic via ToRubyCase()).
    // The property setters are only ever invoked by that serializer via reflection, so each DTO is
    // annotated with [DynamicallyAccessedMembers(PublicProperties)] to declare the reflection usage
    // (keeps the setters under trimming). Sonar's S1144 does not honour that attribute, hence the pragma below.

#pragma warning disable S1144 // Setters are called by Octokit's SimpleJsonSerializer via reflection; Sonar's S1144 ignores [DynamicallyAccessedMembers].
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubPrDetailDto
    {
        public int Number { get; set; }
        public string? Title { get; set; }
        public string? Body { get; set; }
        public bool Draft { get; set; }
        /// <summary>Non-null when auto-merge is enabled on the PR.</summary>
        public object? AutoMerge { get; set; }
        public GitHubPrRefDto? Head { get; set; }
        public GitHubPrRefDto? Base { get; set; }
        public string? HtmlUrl { get; set; }
        public GitHubPrUserDto? User { get; set; }
        /// <summary>The author's relation to the repository as GitHub reports it (OWNER, MEMBER, CONTRIBUTOR, NONE …), read as a raw string.</summary>
        public string? AuthorAssociation { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public GitHubPrLabelDto[]? Labels { get; set; }
        /// <summary>
        /// PR state as returned by GitHub: "open", "closed". Captured to filter out PRs
        /// that merged or closed between the Issues API fetch (Step A) and the detail fetch (Step B).
        /// GitHub's Issues API has eventual consistency — a just-merged PR can still appear as open
        /// in the Issues index for a brief window. Filtering here prevents merged PRs from entering
        /// the housekeeping <c>agentDonePrs</c> list.
        /// </summary>
        public string? State { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubPrRefDto
    {
        public string? Ref { get; set; }
        /// <summary>The repository the ref lives in; null when that repository was deleted (a removed fork).</summary>
        public GitHubPrRepoDto? Repo { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubPrRepoDto
    {
        public long Id { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubPrUserDto
    {
        public string? Login { get; set; }
        /// <summary>The account type: User, Bot, Mannequin …</summary>
        public string? Type { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubPrLabelDto
    {
        public string? Name { get; set; }
    }
#pragma warning restore S1144
}
