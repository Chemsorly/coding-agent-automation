using System.Diagnostics;
using CodingAgent.Pipeline.CodeReview;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Formats code review findings and posts them as a PR review.
/// Enhanced with inline comment orchestration: parses structured findings,
/// retries agents that don't produce file:line references, selects/caps/consolidates
/// findings, and submits via the Reviews API with inline comments.
/// The posted body says how many inline comments were posted, that they could not be posted, or that the follow-up
/// for missing line references was skipped.
///
/// Stale handling: dismisses previous reviews (when supported) or collapses them
/// into a details block (fallback for non-inline providers).
/// 
/// Inline comments, retries and stale-review handling are best effort. When the review itself cannot be posted, the run fails (agent:state:error on the PR) and the step returns <see cref="StepResult.Stop"/>.
/// </summary>
public sealed class PostReviewFindingsStep : IPipelineStep
{
    public string StepName => "PostReviewFindings";

    private const string NoReviewerMessage =
        "No applicable reviewers found for this repository's labels. Review skipped.";

    // Fixed texts for the pull request: a provider's error message is raw text and stays on the run and in the log.
    private const string InlineFailedNotice =
        "⚠️ The inline comments could not be posted. All findings are in this review body.";

    private const string FollowUpSkippedNotice =
        "⚠️ The follow-up for missing file and line references was skipped, so some findings have no inline comment.";

    private const string SupersededPrefix =
        "<details>\n<summary>⏳ Superseded by newer review (click to expand)</summary>\n\n";

    private const string SupersededSuffix = "\n</details>";

    private const string DismissReason = "Superseded by a newer automated review.";

    private const string FollowUpPromptTemplate =
        """
        Your previous review output did not include file:line references in the expected structured format.
        Please reformat your findings using this structure (one finding per line):

        [SEVERITY] path/to/file.ext:LINE — description of the issue

        Where:
        - SEVERITY is one of: CRITICAL, WARNING, SUGGESTION
        - path is relative to the repository root using forward slashes
        - LINE is the 1-based line number in the file

        Here is your original output to reformat:

        {0}
        """;

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("PostReviewFindings");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());

        context.Callbacks.TransitionTo(PipelineStep.PostingFindings);

        if (!int.TryParse(context.Run.IssueIdentifier, out var prNumber))
        {
            context.Logger.Warning("PR identifier '{Identifier}' is not a valid integer, skipping review posting",
                context.Run.IssueIdentifier);
            return StepResult.Continue;
        }

        try
        {
            await ExecuteInternalAsync(context, prNumber, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Activity.Current?.RecordError(ex, ct);
            // Nothing was posted (the inner fallbacks already ran). A review that was not posted must not end
            // Completed with agent:state:done: the PR would read as reviewed (same rule as all reviewers failing, #4106).
            context.Logger.Warning(ex, "Failed to post review findings to PR #{PrNumber}", prNumber);
            await context.FailRunAsync($"The review could not be posted to PR #{prNumber}: {ex.Message}",
                FailureReason.InfrastructureFailure, ct);
            return StepResult.Stop;
        }

        return StepResult.Continue;
    }

    private static async Task ExecuteInternalAsync(PipelineStepContext context, int prNumber, CancellationToken ct)
    {
        var supportsInline = context.RepoProvider.SupportsInlineReviewComments;
        var inlineSettings = context.Config.CodeReview.InlineComments;

        // Step 1: Stale review handling
        if (supportsInline)
            await DismissPreviousReviewSafeAsync(context, prNumber, ct);
        else
            await CollapseExistingReviewsAsync(context, prNumber, ct);

        // Step 2: Determine the review type. The body is built right before each submit, so that it can say what
        // happens to the inline comments.
        var reviewType = DetermineReviewType(context.Run);

        // Step 3: If inline comments are disabled, submit body-only and return
        if (!inlineSettings.Enabled)
        {
            context.Logger.Information("PR #{PrNumber} inline comments disabled by config, submitting body-only review", prNumber);
            await SubmitWithOwnPrFallbackAsync(context, prNumber, BuildReviewBody(context.Run), reviewType, ct);
            return;
        }

        // Step 4: If provider doesn't support inline comments, append location section and submit
        // Note: The original inner `if (inlineSettings.Enabled)` guard was intentionally removed here.
        // Step 3 above already returns early when `!inlineSettings.Enabled`, so by this point
        // inlineSettings.Enabled is always true — the guard is implicit and the behavior is preserved.
        if (!supportsInline)
        {
            context.Logger.Information("PR #{PrNumber} provider does not support inline comments (SupportsInlineReviewComments=false), appending location section to body", prNumber);
            var bodyWithLocations = AppendLocationSection(BuildReviewBody(context.Run), context.Run.CodeReviewAgentFindings);
            await SubmitWithOwnPrFallbackAsync(context, prNumber, bodyWithLocations, reviewType, ct);
            return;
        }

        // Step 5: Parse structured findings per agent + retry loop
        var allFindings = await ParseFindingsWithRetryAsync(context, inlineSettings, ct);

        // Read before the submit: so far only a skipped follow-up marks the run as degraded, but a failed submit does too.
        var followUpSkipped = context.Run.InlineCommentsDegraded;

        // Log per-agent parsing summary to diagnose missing inline comments
        var totalParsed = allFindings.Count;
        var withLocation = allFindings.Count(f => f.FilePath is not null && f.LineNumber > 0);
        var withoutLocation = totalParsed - withLocation;
        context.Logger.Information( // NOSONAR S6664 — per-stage counts diagnose missing inline comments
            "PR #{PrNumber} inline comment pipeline: parsed {Total} findings total — " +
            "{WithLocation} have file:line, {WithoutLocation} have no location (body-only)",
            prNumber, totalParsed, withLocation, withoutLocation);

        foreach (var group in allFindings.GroupBy(f => f.AgentName))
        {
            var loc = group.Count(f => f.FilePath is not null && f.LineNumber > 0);
            var noLoc = group.Count(f => f.FilePath is null || f.LineNumber <= 0);
            context.Logger.Debug(
                "PR #{PrNumber} agent '{AgentName}': {Total} findings — {WithLoc} with location, {NoLoc} without",
                prNumber, group.Key, group.Count(), loc, noLoc);
        }

        // Step 6: Select/filter/cap/consolidate via FindingsSelector
        var findingsWithLocation = allFindings
            .Where(f => f.FilePath is not null && f.LineNumber > 0)
            .ToList();

        var (comments, excludedCount) = FindingsSelector.Select(findingsWithLocation, inlineSettings);

        // Log how many were dropped by threshold and cap
        var belowThreshold = findingsWithLocation.Count(
            f => (int)f.Severity < (int)inlineSettings.SeverityThreshold);
        context.Logger.Information(
            "PR #{PrNumber} FindingsSelector: {EligibleIn} findings with location → " +
            "{BelowThreshold} below severity threshold ({Threshold}), " +
            "{ExcludedByCap} excluded by cap ({Cap}), " +
            "{Selected} selected → {CommentCount} comment(s) after consolidation",
            prNumber,
            findingsWithLocation.Count,
            belowThreshold,
            inlineSettings.SeverityThreshold,
            excludedCount,
            inlineSettings.MaxInlineComments,
            findingsWithLocation.Count - belowThreshold,
            comments.Count);

        // Step 6.5: Filter comments to only those targeting lines within diff hunks.
        // GitHub's API returns 422 if a comment targets a line outside the diff.
        var validComments = await FilterCommentsToDiffHunksAsync(context, comments, ct);

        context.Logger.Information(
            "PR #{PrNumber} diff-hunk filter: {Before} comment(s) → {After} valid (targeting lines in diff)",
            prNumber, comments.Count, validComments.Count);

        // Step 7: Build ReviewSubmission with CommitId
        string? commitId = null;
        try
        {
            commitId = await context.RepoProvider.GetHeadCommitShaAsync(context.Run.WorkspacePath!, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning(ex, "Failed to get HEAD commit SHA, inline comments will not be anchored to a specific commit");
        }

        var submission = new ReviewSubmission
        {
            Body = BuildReviewBody(context.Run, validComments.Count, followUpSkipped),
            Type = reviewType,
            Comments = validComments,
            CommitId = commitId
        };

        // Step 8: Submit via new overload
        try
        {
            await context.RepoProvider.SubmitPullRequestReviewAsync(prNumber, submission, ct);
            context.Run.InlineCommentsPosted = validComments.Count;
            context.Logger.Information(
                "PR #{PrNumber} review submitted: {CommentCount} inline comment(s), type={ReviewType}, commitId={CommitId}",
                prNumber, validComments.Count, reviewType, commitId ?? "none");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Step 9: On exception (including 422), retry body-only
            context.Logger.Warning(ex, "Failed to submit review with inline comments on PR #{PrNumber}, retrying body-only", prNumber);

            context.Run.InlineCommentsDegraded = true;
            context.Run.InlineCommentsDegradedReason = $"Inline submission failed: {ex.Message}";

            // Retry body-only — if this also fails due to "own pull request" restriction,
            // downgrade to Comment type (GitHub disallows REQUEST_CHANGES on own PRs).
            var retryBody = BuildReviewBody(context.Run, validComments.Count, followUpSkipped, rejected: true);
            await SubmitWithOwnPrFallbackAsync(context, prNumber, retryBody, reviewType, ct);
        }
    }

    /// <summary>
    /// Builds the body of one submit. When no reviewer ran, the body says why, as the review step recorded it.
    /// </summary>
    /// <param name="run">The run whose findings the body shows.</param>
    /// <param name="submittedComments">Inline comments of the inline submit; with none, the body says nothing about them.</param>
    /// <param name="followUpSkipped">Whether a follow-up for missing file and line references could not be sent.</param>
    /// <param name="rejected">Whether the provider refused the submit, so this body goes out without the comments.</param>
    private static string BuildReviewBody(
        PipelineRun run, int submittedComments = 0, bool followUpSkipped = false, bool rejected = false)
    {
        if (run.CodeReviewAgentsRun.Count == 0)
            return $"{CommentMarkers.PrReview}\n{run.CodeReviewSkipReason ?? NoReviewerMessage}";

        string? commentNotice = null;
        if (submittedComments > 0)
            commentNotice = rejected ? InlineFailedNotice : $"📍 **{submittedComments} inline comment(s) posted.**";

        var notices = new[] { commentNotice, followUpSkipped ? FollowUpSkippedNotice : null };
        return ReviewFindingsFormatter.Format(
            run, string.Join(Environment.NewLine + Environment.NewLine, notices.OfType<string>()));
    }

    /// <summary>
    /// Determines the review type based on the severity of findings in the run.
    /// Critical/Warning → RequestChanges (blocks merge, dismissible).
    /// Suggestion-only or no findings → Comment (doesn't block, doesn't auto-approve).
    /// Using Approve could inadvertently satisfy branch protection rules,
    /// allowing PRs to merge without human review.
    /// </summary>
    private static PullRequestReviewType DetermineReviewType(PipelineRun run)
    {
        if (run.CodeReviewCriticalCount > 0 || run.CodeReviewWarningCount > 0)
            return PullRequestReviewType.RequestChanges;

        // Suggestion-only and no-findings both use Comment (not Approve).
        // Using Approve could inadvertently satisfy branch protection rules,
        // allowing PRs to merge without human review.
        return PullRequestReviewType.Comment;
    }

    /// <summary>
    /// Parses all agent findings and appends a "Findings by Location" section to <paramref name="body"/>
    /// when the provider does not support native inline comments.
    /// </summary>
    private static string AppendLocationSection(
        string body, IReadOnlyDictionary<string, string> agentFindings)
    {
        var findings = agentFindings
            .Where(kvp => !string.IsNullOrEmpty(kvp.Value))
            .SelectMany(kvp => FindingsParser.Parse(kvp.Value, kvp.Key))
            .ToList();

        var locationSection = ReviewFindingsFormatter.FormatFindingsByLocation(findings);
        return string.IsNullOrEmpty(locationSection) ? body : body + "\n" + locationSection;
    }

    /// <summary>
    /// Filters <paramref name="comments"/> to only those targeting lines within diff hunks.
    /// Returns the original list unfiltered when the diff file is unavailable or parsing fails
    /// (the 422 fallback in the caller will handle any rejected comments).
    /// </summary>
    private static async Task<IReadOnlyList<ReviewComment>> FilterCommentsToDiffHunksAsync(
        PipelineStepContext context,
        IReadOnlyList<ReviewComment> comments,
        CancellationToken ct)
    {
        var diffPath = Path.Combine(context.Run.WorkspacePath!, AgentWorkspacePaths.FullDiffFilePath);
        if (!File.Exists(diffPath))
        {
            context.Logger.Warning(
                "Diff file not found at {DiffPath} — skipping hunk validation, all {Count} comment(s) submitted unvalidated (may 422)",
                diffPath, comments.Count);
            return comments;
        }

        try
        {
            var diffText = await File.ReadAllTextAsync(diffPath, ct);
            var validLines = DiffHunkParser.ParseValidLines(diffText);
            var validComments = comments
                .Where(c => validLines.TryGetValue(c.Path, out var lines) && lines.Contains(c.Line))
                .ToList();

            var filteredCount = comments.Count - validComments.Count;
            if (filteredCount > 0)
            {
                context.Logger.Information(
                    "Filtered {FilteredCount}/{TotalCount} inline comments targeting lines outside diff hunks",
                    filteredCount, comments.Count);

                // Log per-comment diagnostics at Debug level for troubleshooting
                foreach (var c in comments)
                {
                    if (!validLines.ContainsKey(c.Path))
                        context.Logger.Debug("Comment on {Path}:{Line} filtered — file not in diff", c.Path, c.Line);
                    else if (!validLines[c.Path].Contains(c.Line))
                        context.Logger.Debug("Comment on {Path}:{Line} filtered — line not in any diff hunk", c.Path, c.Line);
                }
            }

            return validComments;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning(ex, "Failed to parse diff for hunk validation, submitting all comments (may 422)");
            return comments;
        }
    }

    /// <summary>
    /// Submits a body-only review, falling back from RequestChanges to Comment
    /// when GitHub returns 422 "Can not request changes on your own pull request".
    /// This occurs when the bot that created the PR is also the reviewer.
    /// </summary>
    private static async Task SubmitWithOwnPrFallbackAsync(
        PipelineStepContext context, int prNumber, string body,
        PullRequestReviewType reviewType, CancellationToken ct)
    {
        try
        {
            await context.RepoProvider.SubmitPullRequestReviewAsync(
                prNumber, body, reviewType, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                    && IsOwnPullRequestError(ex))
        {
            context.Logger.Warning( // NOSONAR S6667 — expected own-PR refusal; the message says so
                "Cannot request changes on own PR #{PrNumber}, downgrading to Comment review type",
                prNumber);
            await context.RepoProvider.SubmitPullRequestReviewAsync(
                prNumber, body, PullRequestReviewType.Comment, ct);
        }
    }

    /// <summary>
    /// Detects GitHub's "Can not request changes on your own pull request" error.
    /// </summary>
    private static bool IsOwnPullRequestError(Exception ex)
    {
        return ex.Message.Contains("request changes on your own pull request", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses structured findings from each agent's output, with per-agent retry
    /// when the agent has severity markers but no file:line findings.
    /// </summary>
    private static async Task<List<StructuredFinding>> ParseFindingsWithRetryAsync(
        PipelineStepContext context, InlineCommentSettings settings, CancellationToken ct)
    {
        var allFindings = new List<StructuredFinding>();
        var maxRetries = Math.Clamp(settings.MaxRetries, 0, 5);

        foreach (var kvp in context.Run.CodeReviewAgentFindings)
        {
            var agentName = kvp.Key;
            var agentOutput = kvp.Value;

            if (string.IsNullOrEmpty(agentOutput))
            {
                context.Logger.Warning(
                    "Agent '{AgentName}' produced empty findings output — skipping inline comment parsing for this agent",
                    agentName);
                continue;
            }

            var findings = await ParseAgentFindingsWithRetryAsync(context, agentName, agentOutput, maxRetries, ct);
            allFindings.AddRange(findings);
        }

        return allFindings;
    }

    private static async Task<IReadOnlyList<StructuredFinding>> ParseAgentFindingsWithRetryAsync(
        PipelineStepContext context, string agentName, string agentOutput, int maxRetries, CancellationToken ct)
    {
        // Initial parse
        var findings = FindingsParser.Parse(agentOutput, agentName);
        var hasLocationFindings = findings.Any(f => f.FilePath is not null && f.LineNumber > 0);

        // Check if agent has severity markers but no file:line findings → candidate for retry
        if (!hasLocationFindings && maxRetries > 0)
        {
            var severityCounts = SeverityParser.Parse(agentOutput.Split('\n'));
            var hasMarkers = severityCounts.Critical > 0 || severityCounts.Warning > 0 || severityCounts.Suggestion > 0;

            if (hasMarkers)
            {
                findings = await RetryAgentForStructuredOutputAsync(
                    context, agentName, agentOutput, maxRetries, ct);
            }
        }
        else if (!hasLocationFindings && maxRetries == 0)
        {
            var severityCounts = SeverityParser.Parse(agentOutput.Split('\n'));
            var hasMarkers = severityCounts.Critical > 0 || severityCounts.Warning > 0 || severityCounts.Suggestion > 0;
            if (hasMarkers)
            {
                context.Logger.Information(
                    "Agent '{AgentName}' has {Critical}C/{Warning}W/{Suggestion}S findings but no file:line references — " +
                    "retries disabled (MaxRetries=0), findings will be body-only",
                    agentName, severityCounts.Critical, severityCounts.Warning, severityCounts.Suggestion);
            }
        }

        return findings;
    }

    /// <summary>
    /// Retries a specific agent to get structured output with file:line references.
    /// Returns the best findings obtained (from retry or original parse).
    /// </summary>
    private static async Task<IReadOnlyList<StructuredFinding>> RetryAgentForStructuredOutputAsync(
        PipelineStepContext context, string agentName, string originalOutput,
        int maxRetries, CancellationToken ct)
    {
        // Need AgentPhaseContext and ReviewerConfiguration for retry
        AgentPhaseContext? phaseContext = null;
        try
        {
            phaseContext = context.BuildAgentPhaseContext();
        }
        catch (InvalidOperationException)
        {
            // Cannot build context (Issue/ParsedIssue is null) — skip retry
            context.Logger.Warning("Cannot retry agent '{AgentName}' for structured output: AgentPhaseContext unavailable", agentName); // NOSONAR S6667 — expected missing context; the message says so
            context.Run.InlineCommentsDegraded = true;
            context.Run.InlineCommentsDegradedReason = "Retry skipped: pipeline context unavailable for follow-up prompts.";
            return FindingsParser.Parse(originalOutput, agentName);
        }

        // Find the ReviewerConfiguration for this agent
        var reviewerConfig = FindReviewerConfigForAgent(context, agentName);
        if (reviewerConfig is null)
        {
            context.Logger.Warning("Cannot retry agent '{AgentName}': no matching ReviewerConfiguration found", agentName);
            return FindingsParser.Parse(originalOutput, agentName);
        }

        var currentOutput = originalOutput;
        for (var retry = 0; retry < maxRetries; retry++)
        {
            try
            {
                const int maxPromptOutputLength = 8000;
                var promptOutput = currentOutput.Length > maxPromptOutputLength
                    ? currentOutput[..maxPromptOutputLength] + "\n\n...[output truncated for brevity]..."
                    : currentOutput;
                var followUpPrompt = string.Format(FollowUpPromptTemplate, promptOutput);
                var retryResponse = await context.AgentExecution.ExecuteFollowUpAsync(
                    phaseContext, reviewerConfig, followUpPrompt, ct);

                if (string.IsNullOrEmpty(retryResponse))
                {
                    context.Logger.Debug("Retry {Retry}/{MaxRetries} for agent '{AgentName}' returned empty response",
                        retry + 1, maxRetries, agentName);
                    continue;
                }

                var retryFindings = FindingsParser.Parse(retryResponse, agentName);
                var hasLocation = retryFindings.Any(f => f.FilePath is not null && f.LineNumber > 0);

                if (hasLocation)
                {
                    context.Logger.Debug("Retry {Retry}/{MaxRetries} for agent '{AgentName}' produced {Count} findings with location",
                        retry + 1, maxRetries, agentName, retryFindings.Count(f => f.FilePath is not null));
                    return retryFindings;
                }

                // Update currentOutput for next retry attempt
                currentOutput = retryResponse;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Logger.Warning(ex, "Retry {Retry}/{MaxRetries} for agent '{AgentName}' failed",
                    retry + 1, maxRetries, agentName);
            }
        }

        // All retries exhausted — return original parse (findings without location)
        context.Logger.Warning(
            "All {MaxRetries} retries exhausted for agent '{AgentName}' without producing file:line findings — findings will be body-only",
            maxRetries, agentName);
        return FindingsParser.Parse(originalOutput, agentName);
    }

    /// <summary>
    /// Finds the ReviewerConfiguration that contains an agent with the given name.
    /// Returns null if not found (graceful degradation).
    /// </summary>
    private static ReviewerConfiguration? FindReviewerConfigForAgent(PipelineStepContext context, string agentName)
    {
        var resolvedConfigs = context.ResolvedReviewerConfigs;
        if (resolvedConfigs is null)
            return null;

        return resolvedConfigs.FirstOrDefault(rc =>
            rc.Agents.Any(a => a.Name.Equals(agentName, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Safely dismisses previous reviews. Failures are logged but don't block the new review.
    /// </summary>
    private static async Task DismissPreviousReviewSafeAsync(PipelineStepContext context, int prNumber, CancellationToken ct)
    {
        try
        {
            await context.RepoProvider.DismissPreviousReviewAsync(
                prNumber, CommentMarkers.PrReview, DismissReason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning(ex, "Failed to dismiss previous reviews on PR #{PrNumber}, continuing with new post", prNumber);
        }
    }

    /// <summary>
    /// Finds all existing review comments (by marker) and collapses them into a
    /// &lt;details&gt; block so they don't clutter the PR but remain accessible.
    /// Best-effort — failures are logged but don't block the new review post.
    /// </summary>
    private static async Task CollapseExistingReviewsAsync(PipelineStepContext context, int prNumber, CancellationToken ct)
    {
        try
        {
            var existingId = await context.RepoProvider.FindExistingReviewCommentAsync(
                prNumber, CommentMarkers.PrReview, ct);

            const int maxCollapseIterations = 20;
            var iterations = 0;
            while (existingId is not null && iterations < maxCollapseIterations)
            {
                iterations++;
                var collapsedBody = $"<!-- agent:pr-review-superseded -->\n{SupersededPrefix}_This review has been superseded by a newer run below._\n{SupersededSuffix}";
                await context.RepoProvider.UpdateReviewCommentAsync(
                    prNumber, existingId.Value, collapsedBody, ct);

                context.Logger.Debug("Collapsed previous review comment {CommentId} on PR #{PrNumber}",
                    existingId.Value, prNumber);

                existingId = await context.RepoProvider.FindExistingReviewCommentAsync(
                    prNumber, CommentMarkers.PrReview, ct);
            }

            if (iterations >= maxCollapseIterations)
            {
                context.Logger.Warning("Reached max collapse iterations ({Max}) on PR #{PrNumber}, some old reviews may remain uncollapsed",
                    maxCollapseIterations, prNumber);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning(ex, "Failed to collapse existing review comments on PR #{PrNumber}, continuing with new post", prNumber);
        }
    }
}
