using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Handles pull request creation: commit, push, verify commits ahead,
/// build PR info, create PR, and file change stats. Extracted from
/// PipelineOrchestrationService to reduce file size.
/// </summary>
public sealed class PullRequestOrchestrator
{
    private readonly Serilog.ILogger _logger;

    public PullRequestOrchestrator(Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Commits uncommitted changes, pushes the branch, verifies commits ahead,
    /// builds PR info, and creates the pull request.
    /// Returns the PR URL, or null if no commits ahead of base.
    /// </summary>
    /// <param name="request">The run, draft flag, providers, issue context, configuration and output sink.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="isRework">
    /// True when the run reworks an existing PR: its body is updated instead of creating a new PR.
    /// </param>
    public async Task<string?> CreatePullRequestAsync(
        PullRequestPublishRequest request,
        bool isRework = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = request.Run;
        var isDraft = request.IsDraft;
        var repoProvider = request.RepoProvider;
        var config = request.Config;
        var onOutputLine = request.OnOutputLine;
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(repoProvider);
        ArgumentNullException.ThrowIfNull(config);

        var effectiveIssueRef = request.IssueReference ?? $"#{run.IssueIdentifier}";
        var closeRef = repoProvider.FormatCloseReference(run.IssueIdentifier, run.IssueUrl);

        // Commit and push
        var commitSuccess = await CommitAndPushAsync(run, effectiveIssueRef, repoProvider, config,
            "no uncommitted changes, skipping commit", ct);
        if (!commitSuccess)
            return null; // Blacklist fail

        // NOTE: [UX-16] File counts may be stale — UpdateFileChangeStatsAsync runs after push, not before this line
        onOutputLine?.Invoke($"📦 Committed {run.FilesChangedCount} files (+{run.LinesAdded} -{run.LinesRemoved})");
        onOutputLine?.Invoke($"🔀 Pushed to origin/{run.BranchName}");

        // Verify commits ahead
        if (!await repoProvider.HasCommitsAheadAsync(run.WorkspacePath!, ct))
        {
            _logger.Warning("Pipeline {RunId} branch has no commits ahead of {BaseBranch}",
                run.RunId, repoProvider.BaseBranch);
            onOutputLine?.Invoke("⚠️ No commits ahead of base branch");
            return null;
        }

        // Build PR info
        var prTitle = PipelineFormatting.GeneratePrTitle(run.IssueTitle, effectiveIssueRef, run.CommitType);

        var prBody = SecretMasker.Mask(BuildPrBody(run, isDraft, request.Issue, request.IssueComments, effectiveIssueRef, closeRef), request.Secrets);
        run.PullRequestBody = prBody;

        if (isRework || !string.IsNullOrEmpty(run.PullRequestNumber))
        {
            // Rework or draft PR already exists: update existing PR body.
            // run.PullRequestUrl and run.PullRequestNumber are already set
            // (from LinkedPullRequest in rework, or from CreateDraftPrIfNotExistsAsync).
            run.IsDraftPr = isDraft;
            run.MarkCompleted();

            try
            {
                var prNumber = int.Parse(run.PullRequestNumber!);
                await repoProvider.UpdatePullRequestAsync(prNumber, prBody, isDraft ? false : null, ct);
                onOutputLine?.Invoke($"📝 Updated PR #{run.PullRequestNumber} body");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Non-fatal — code is already pushed to the branch
                _logger.Warning(ex, "Pipeline {RunId} failed to update PR body, continuing", run.RunId);
            }

            return run.PullRequestUrl;
        }
        else
        {
            // New-issue: create new PR
            var prInfo = new PullRequestInfo
            {
                Title = prTitle,
                Body = prBody,
                BranchName = run.BranchName!,
                BaseBranch = repoProvider.BaseBranch,
                IsDraft = isDraft
            };

            var prUrl = await repoProvider.CreatePullRequestAsync(prInfo, ct);
            run.PullRequestUrl = prUrl;
            run.IsDraftPr = isDraft;
            run.PullRequestNumber = ExtractPrNumber(prUrl);
            run.MarkCompleted();

            var prLabel = isDraft ? "Draft pull request" : "Pull request";
            onOutputLine?.Invoke($"🔗 {prLabel} #{run.PullRequestNumber} created");

            return prUrl;
        }
    }

    /// <summary>
    /// Records blacklisted files on the pipeline run and logs the violation.
    /// Merges with any previously detected files.
    /// </summary>
    public void RecordBlacklistedFiles(PipelineRun run, IReadOnlyList<string> blacklisted, PipelineConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(blacklisted);
        ArgumentNullException.ThrowIfNull(config);
        if (blacklisted.Count == 0) return;

        var merged = run.BlacklistedFilesDetected.Count > 0
            ? run.BlacklistedFilesDetected.Concat(blacklisted).Distinct().ToList()
            : blacklisted.ToList();
        run.BlacklistedFilesDetected = merged;

        _logger.Warning(
            "Pipeline {RunId} blacklisted {Count} file(s) excluded from commit (patterns={Patterns}): {Files}",
            run.RunId, blacklisted.Count, config.BlacklistedPaths, blacklisted);
    }

    /// <summary>Updates file change statistics on the run.</summary>
    // NOTE: [ARC-10] CancellationToken.None should propagate caller's token — deferred to separate issue
    public async Task UpdateFileChangeStatsAsync(PipelineRun run, IRepositoryProvider repoProvider)
    {
        try
        {
            if (string.IsNullOrEmpty(run.WorkspacePath)) return;
            var changes = await repoProvider.GetFileChangesAsync(run.WorkspacePath, CancellationToken.None);
            run.FilesChangedCount = changes.Count;
            run.LinesAdded = changes.Sum(c => c.LinesAdded);
            run.LinesRemoved = changes.Sum(c => c.LinesDeleted);
            _logger.Debug("Pipeline {RunId} file changes: {Count} files, +{Added} -{Removed} lines",
                run.RunId, changes.Count, run.LinesAdded, run.LinesRemoved);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Pipeline {RunId} failed to compute file change stats", run.RunId);
        }
    }

    /// <summary>Extracts PR number from a GitHub PR URL.</summary>
    internal static string? ExtractPrNumber(string? prUrl)
    {
        if (string.IsNullOrEmpty(prUrl)) return null;
        var lastSlash = prUrl.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash < prUrl.Length - 1)
        {
            var candidate = prUrl[(lastSlash + 1)..];
            if (int.TryParse(candidate, out _)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Creates a draft pull request with a minimal body if one does not already exist for this run.
    /// No-op when the run already has a linked PR (rework) or a PR URL (already created).
    /// Returns the PR URL, or null if creation was skipped.
    /// </summary>
    public async Task<string?> CreateDraftPrIfNotExistsAsync(
        PipelineRun run,
        IRepositoryProvider repoProvider,
        CancellationToken ct,
        string? issueReference = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(repoProvider);

        // Skip if PR already exists (rework flow or already created in a prior push)
        if (run.LinkedPullRequest != null || !string.IsNullOrEmpty(run.PullRequestUrl))
        {
            _logger.Debug("Pipeline {RunId} draft PR creation skipped — PR already exists: {PrUrl}",
                run.RunId, run.PullRequestUrl ?? run.LinkedPullRequest?.Url);
            return run.PullRequestUrl ?? run.LinkedPullRequest?.Url;
        }

        if (string.IsNullOrEmpty(run.BranchName))
        {
            _logger.Warning("Pipeline {RunId} cannot create draft PR — branch name is null", run.RunId);
            return null;
        }

        // Verify commits ahead before creating PR
        if (!await repoProvider.HasCommitsAheadAsync(run.WorkspacePath!, ct))
        {
            _logger.Warning("Pipeline {RunId} cannot create draft PR — no commits ahead of base", run.RunId);
            return null;
        }

        var effectiveIssueRef = issueReference ?? $"#{run.IssueIdentifier}";
        var prTitle = PipelineFormatting.GeneratePrTitle(run.IssueTitle, effectiveIssueRef, run.CommitType);
        var prBody = $"🤖 Agent working on {effectiveIssueRef}\n\n" +
                     "_This draft PR was created automatically. " +
                     "It will be updated with quality gate results and marked ready for review upon completion._";

        var prInfo = new PullRequestInfo
        {
            Title = prTitle,
            Body = prBody,
            BranchName = run.BranchName,
            BaseBranch = repoProvider.BaseBranch,
            IsDraft = true
        };

        string prUrl;
        try
        {
            prUrl = await repoProvider.CreatePullRequestAsync(prInfo, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && ex.Message.Contains("A pull request already exists", StringComparison.OrdinalIgnoreCase))
        {
            // PR already exists for this branch (e.g., from a previous run that wasn't detected as rework).
            // Look up the existing PR via GetAgentPullRequestsAsync.
            _logger.Information("Pipeline {RunId} draft PR already exists for branch {BranchName}, looking up existing PR", // NOSONAR S6667 — expected "already exists" response; the message says so
                run.RunId, run.BranchName);

            var existingPrs = await repoProvider.GetAgentPullRequestsAsync(run.IssueIdentifier, ct);
            var matchingPr = existingPrs.FirstOrDefault(pr => pr.BranchName == run.BranchName);
            if (matchingPr != null)
            {
                run.PullRequestUrl = matchingPr.Url;
                run.PullRequestNumber = matchingPr.Number.ToString();
                run.IsDraftPr = matchingPr.IsDraft;
                _logger.Information("Pipeline {RunId} found existing PR #{PrNumber}: {PrUrl}",
                    run.RunId, run.PullRequestNumber, run.PullRequestUrl);
                return run.PullRequestUrl;
            }

            // Couldn't find it — let the error propagate with context; the caller
            // (PipelineCallbacksBase.CreateDraftPrIfNotExists) logs it.
            throw new InvalidOperationException(
                $"Pipeline {run.RunId}: a pull request already exists for branch '{run.BranchName}' but it could not be found via the API.",
                ex);
        }

        run.PullRequestUrl = prUrl;
        run.PullRequestNumber = ExtractPrNumber(prUrl);
        run.IsDraftPr = true;

        _logger.Information("Pipeline {RunId} created draft PR #{PrNumber}: {PrUrl}",
            run.RunId, run.PullRequestNumber, prUrl);

        return prUrl;
    }

    /// <summary>
    /// Finalizes an existing pull request: updates the body with quality gate results
    /// and optionally marks it ready for review.
    /// </summary>
    /// <param name="request">The run, draft flag, providers, issue context, configuration and output sink.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<string?> FinalizePullRequestAsync(PullRequestPublishRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = request.Run;
        var isDraft = request.IsDraft;
        var repoProvider = request.RepoProvider;
        var config = request.Config;
        var onOutputLine = request.OnOutputLine;
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(repoProvider);
        ArgumentNullException.ThrowIfNull(config);

        var effectiveIssueRef = request.IssueReference ?? $"#{run.IssueIdentifier}";
        var closeRef = repoProvider.FormatCloseReference(run.IssueIdentifier, run.IssueUrl);

        if (string.IsNullOrEmpty(run.PullRequestNumber))
        {
            _logger.Warning("Pipeline {RunId} cannot finalize PR — no PR number available", run.RunId);
            return null;
        }

        // Commit and push
        var commitSuccess = await CommitAndPushAsync(run, effectiveIssueRef, repoProvider, config,
            "no uncommitted changes during finalization, skipping commit", ct);
        if (!commitSuccess)
            return null; // Blacklist fail

        onOutputLine?.Invoke($"🔀 Pushed final changes to origin/{run.BranchName}");

        // Build the full PR body
        var prBody = SecretMasker.Mask(BuildPrBody(run, isDraft, request.Issue, request.IssueComments, effectiveIssueRef, closeRef), request.Secrets);
        run.PullRequestBody = prBody;

        // Update PR body and mark ready (or leave as draft)
        run.IsDraftPr = isDraft;
        run.MarkCompleted();

        try
        {
            var prNumber = int.Parse(run.PullRequestNumber);
            await repoProvider.UpdatePullRequestAsync(prNumber, prBody, isDraft ? false : null, ct);
            onOutputLine?.Invoke($"📝 Updated PR #{run.PullRequestNumber} body");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to update/finalize PR, continuing", run.RunId);
        }

        return run.PullRequestUrl;
    }

    /// <summary>
    /// Constructs the PR body string from run metadata and issue context.
    /// Called by both CreatePullRequestAsync and FinalizePullRequestAsync.
    /// </summary>
    private static string BuildPrBody(
        PipelineRun run,
        bool isDraft,
        IssueDetail? issue,
        IReadOnlyList<IssueComment>? issueComments,
        string effectiveIssueRef,
        string? closeRef)
    {
        var issueTitle = issue?.Title ?? run.IssueTitle;

        return PipelineFormatting.GeneratePrBody(new PrBodyParameters
        {
            IssueReference = effectiveIssueRef,
            IssueTitle = issueTitle,
            IsDraft = isDraft,
            Comments = issueComments,
            BlacklistedFilesDetected = run.BlacklistedFilesDetected.Count > 0 ? run.BlacklistedFilesDetected : null,
            ModelName = run.ModelName,
            CostText = run.ReportedCostText(),
            CloseReference = closeRef,
            ComplianceReport = run.AcceptanceCriteriaReport,
            QualityGateFixAttempts = run.RetryCount - run.ReviewedFixAttempts,
        });
    }

    /// <summary>
    /// Adds the changes of a PR rework run to the pull request's branch: commits what is left to commit and pushes
    /// when <c>HEAD</c> moved since <see cref="PipelineRun.ReworkStartSha"/>.
    /// </summary>
    public async Task CommitAndPushReworkAsync(
        PipelineRun run, IRepositoryProvider repoProvider, PipelineConfiguration config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(repoProvider);
        ArgumentNullException.ThrowIfNull(config);

        await CommitChangesAsync(run, repoProvider, config, PipelineFormatting.ReworkCommitMessage,
            "no uncommitted changes to add to the pull request", ct);
        if (await repoProvider.GetHeadCommitShaAsync(run.WorkspacePath!, ct) == run.ReworkStartSha)
            return;

        await repoProvider.PushBranchAsync(run.WorkspacePath!, run.BranchName!, forcePush: true, ct);
        run.HasPushedCommits = true;
        await UpdateFileChangeStatsAsync(run, repoProvider);
    }

    /// <summary>
    /// Commits uncommitted changes, pushes the branch, and refreshes file change stats.
    /// </summary>
    private async Task<bool> CommitAndPushAsync(
        PipelineRun run,
        string effectiveIssueRef,
        IRepositoryProvider repoProvider,
        PipelineConfiguration config,
        string noCommitLogMessage,
        CancellationToken ct)
    {
        var commitMessage = PipelineFormatting.GenerateCommitMessage(run.IssueTitle, effectiveIssueRef, run.CommitType);
        await CommitChangesAsync(run, repoProvider, config, commitMessage, noCommitLogMessage, ct);

        await repoProvider.PushBranchAsync(run.WorkspacePath!, run.BranchName!, forcePush: true, ct);
        await UpdateFileChangeStatsAsync(run, repoProvider);

        return true;
    }

    /// <summary>Commits the workspace without the blacklisted paths. Nothing to commit is only logged.</summary>
    private async Task CommitChangesAsync(
        PipelineRun run,
        IRepositoryProvider repoProvider,
        PipelineConfiguration config,
        string commitMessage,
        string noCommitLogMessage,
        CancellationToken ct)
    {
        try
        {
            var blacklisted = await repoProvider.CommitAllAsync(
                run.WorkspacePath!, commitMessage, config.BlacklistedPaths, ct,
                config.PipelineInjectedPaths);
            if (blacklisted.Count > 0)
            {
                RecordBlacklistedFiles(run, blacklisted, config);
            }
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("No changes to commit"))
        {
            _logger.Information("Pipeline {RunId} {Message}", run.RunId, noCommitLogMessage); // NOSONAR S6667 — expected "No changes to commit"; the message says so
        }
    }
}
