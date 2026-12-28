using System.Diagnostics;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Phase 2, Step 4: Parses sub-issue JSON files from the workspace, resolves dependencies,
/// sanitizes content, and creates issues sequentially via the orchestrator proxy.
/// Enforces the configured sub-issue cap, retries transient errors, and tracks results
/// for the summary step.
///
/// Supports cross-repo decomposition routing: when a <c>ProjectContext</c> is present and
/// a proposal specifies a <c>TargetRepository</c>, the issue is routed to that template's
/// issue provider instead of the dispatching template's default provider.
/// </summary>
public sealed class CreateSubIssuesStep : IPipelineStep
{
    public string StepName => "CreateSubIssues";

    /// <summary>Maximum retry attempts for transient errors.</summary>
    private const int MaxRetryAttempts = 3;

    /// <summary>Timeout for the entire issue creation phase.</summary>
    private static readonly TimeSpan CreationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Exponential backoff delays: 0s, 1s, 3s.</summary>
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3)
    ];

    private readonly TimeSpan? _retryDelayOverride;

    /// <summary>
    /// Creates the step. <paramref name="retryDelayOverride"/> is a test seam (null in production):
    /// when set, every transient-error retry waits this instead of the 0s/1s/3s exponential backoff,
    /// so tests exercise the retry/exhaustion behaviour without the real multi-second wait.
    /// </summary>
    public CreateSubIssuesStep(TimeSpan? retryDelayOverride = null) => _retryDelayOverride = retryDelayOverride;

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("CreateSubIssues");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);

        // 1. Transition to CreatingIssues
        context.Callbacks.TransitionTo(PipelineStep.CreatingIssues);

        // 2. Parse sub-issue files from workspace
        var workspacePath = context.Run.WorkspacePath!;
        var proposals = await SubIssueFileParser.ParseSubIssueFilesAsync(workspacePath, context.Logger, ct);

        if (proposals.Count == 0)
        {
            context.Logger.Warning("No valid sub-issue proposals found in workspace");
            context.Run.SubIssueResults = [];
            return StepResult.Continue;
        }

        // 3. Enforce MaxDecompositionSubIssues cap
        var cappedProposals = ApplySubIssueCap(context, proposals);

        // 4. Create issues sequentially with dependency resolution
        return await CreateSubIssuesLoopAsync(context, proposals, cappedProposals, ct);
    }

    /// <summary>
    /// Applies the MaxDecompositionSubIssues cap to the proposal list. Logs a warning when the cap
    /// is non-positive and clamps it to 1. Returns the capped (or full) list.
    /// </summary>
    private static IReadOnlyList<SubIssueProposal> ApplySubIssueCap(
        PipelineStepContext context,
        IReadOnlyList<SubIssueProposal> proposals)
    {
        var cap = context.Config.MaxDecompositionSubIssues;
        if (cap <= 0)
        {
            // Last-line-of-defense guard: the resolver should have clamped this already, but a 0
            // or negative value can arrive if the step is invoked outside the normal resolution
            // chain (e.g., in tests that construct PipelineConfiguration directly, or from a
            // code path that bypasses ResolveAsync). Without this guard, proposals.Count > 0 would
            // be true and proposals.Take(0) would produce an empty list, causing every proposal to
            // be recorded as SkippedByCap and the run to post agent:state:error with no actionable reason.
            context.Logger.Warning(
                "MaxDecompositionSubIssues is {Value} at step execution (must be \u2265 1); " +
                "clamping to 1 for this run. Correct the global configuration.",
                cap);
            cap = 1;
        }

        // TODO: The two branches of this ternary have asymmetric types: the capped branch yields
        // IList<SubIssueProposal> (from .ToList()), while the uncapped branch preserves whatever
        // concrete type the parser returned (IReadOnlyList<SubIssueProposal> or similar). Both
        // expose .Count so there is no runtime defect, but the implicit type variance makes the
        // two branches less obvious to future readers. Consider using an explicit type annotation
        // or a single .Take(cap).ToList() in both branches for uniformity.
        if (proposals.Count > cap)
        {
            context.Logger.Information(
                "Sub-issue cap enforced: {Total} proposals found, processing first {Cap} alphabetically",
                proposals.Count, cap);
            return proposals.Take(cap).ToList();
        }

        return proposals;
    }

    /// <summary>
    /// Creates sub-issues sequentially, records SkippedByCap entries for over-cap proposals,
    /// commits results, and returns <see cref="StepResult.Continue"/>.
    /// </summary>
    private async Task<StepResult> CreateSubIssuesLoopAsync(
        PipelineStepContext context,
        IReadOnlyList<SubIssueProposal> allProposals,
        IReadOnlyList<SubIssueProposal> cappedProposals,
        CancellationToken ct)
    {
        var cap = cappedProposals.Count;

        // Create linked CancellationTokenSource with 5-minute timeout
        using var timeoutCts = new CancellationTokenSource(CreationTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var run = new SubIssueCreationRun
        {
            Context = context,
            AllProposals = allProposals,
            Cap = cap,
            Resolver = new DependencyResolver(),
            TimeoutCts = timeoutCts,
            OuterToken = ct,
            CreationToken = linkedCts.Token
        };

        foreach (var proposal in cappedProposals)
        {
            await CreateAndRecordProposalAsync(run, proposal, _retryDelayOverride);
        }

        // Record proposals beyond the cap as SkippedByCap — not counted as failures.
        RecordProposalsSkippedByCap(run);

        // Store results on context for summary step
        CommitSubIssueResults(context, run.Results, cappedProposals.Count);

        context.Logger.Information(
            "Sub-issue creation complete: {Created}/{Attempted} succeeded",
            context.Run.DecompositionSubIssuesCreated,
            context.Run.DecompositionSubIssuesAttempted);

        return StepResult.Continue;
    }

    /// <summary>
    /// Creates one sub-issue proposal and records its result, honouring cancellation and the
    /// creation timeout. Every cancellation path commits the results gathered so far first.
    /// </summary>
    private async Task CreateAndRecordProposalAsync(
        SubIssueCreationRun run,
        SubIssueProposal proposal,
        TimeSpan? retryDelayOverride)
    {
        var context = run.Context;
        var ct = run.OuterToken;

        // CHECK A: ct fired between iterations (user cancelled or agent shutting down).
        // Commit what has been gathered so far and surface the cancellation to the caller.
        // TODO: CHECK A is the detection point when ct is cancelled after results.Add
        // completes and before the next iteration's dependency-registration block begins —
        // a narrow window that the current test suite does not exercise directly. The
        // primary cancellation scenarios (ct fires during a provider call) are covered by
        // CHECK B / the catch block below. A dedicated test would require coordinating an
        // external cancellation signal between the dependency-resolver registration and the
        // top of the next iteration, which is difficult to do deterministically.
        if (ct.IsCancellationRequested)
            CommitAttemptedResults(run);

        // 11. On timeout: mark remaining as failed
        if (run.TimeoutCts.IsCancellationRequested)
        {
            context.Logger.Warning(
                "Creation timeout exceeded; marking remaining sub-issues as failed. Title: {Title}",
                proposal.Title);

            run.Results.Add(new SubIssueCreationResult
            {
                Title = proposal.Title,
                Success = false,
                FailureReason = "creation timeout exceeded"
            });
            return;
        }

        SubIssueCreationResult result;
        try
        {
            result = await CreateSingleIssueAsync(proposal, run.Resolver, context, retryDelayOverride, run.CreationToken);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // OCE propagated directly (e.g. from Task.Delay during a transient-error retry
            // wait). The outer ct is cancelled — commit partial results and surface it.
            // TODO: This branch is not exercised by the current test suite. Triggering it
            // requires a transient provider error (HTTP 5xx/429/timeout) on attempt 1,
            // followed by ct being cancelled during the subsequent Task.Delay retry wait
            // (1s on attempt 2, 3s on attempt 3). Tests suppress real delays via
            // retryDelayOverride: TimeSpan.Zero, which means Task.Delay completes
            // synchronously and cannot observe cancellation. A test would need a non-zero
            // delay override and coordinated CancellationTokenSource.CancelAfter timing.
            CommitSubIssueResults(context, run.Results, run.Results.Count);
            throw;
        }

        // CHECK B (part 1): TryCreateIssueOnceAsync caught the OCE and returned a
        // misattributed "creation timeout exceeded" result (Success = false). Discard it
        // — the real cause is ct, not the 5-minute timeout.
        // If the call succeeded despite ct firing (a race where the provider completed
        // before observing the cancellation), fall through to results.Add so the already-
        // created sub-issue is recorded in the run rather than being lost.
        if (ct.IsCancellationRequested && !result.Success)
            CommitAttemptedResults(run);

        run.Results.Add(result);

        // CHECK B (part 2): ct was cancelled during a call that returned a success. The
        // sub-issue now exists in the issue tracker; record it before stopping so the run
        // record stays consistent with the tracker state.
        if (ct.IsCancellationRequested)
            CommitAttemptedResults(run);

        // Register successful creations for dependency resolution.
        // The resolved provider ID (either the targetProviderId from cross-repo routing or the
        // run's own issue tracker) must be recorded alongside the URL so that Resolve() can
        // distinguish same-tracker deps (#N form) from cross-tracker deps (full URL form).
        // A null Url is tolerated: DependencyResolver.Register accepts string? and Resolve()
        // falls back to the #N short form when no URL is available.
        //
        // TODO: ResolvedProviderId on SubIssueCreationResult stores null when the issue was
        // created via the run's own tracker (no cross-repo routing). The fallback
        // `?? context.Run.IssueProviderConfigId` below is correct, but a reader of
        // SubIssueCreationResult.ResolvedProviderId cannot distinguish "default provider"
        // from "not set". Consider normalising to the actual provider ID before storing, or
        // documenting the nullable convention explicitly on the property.
        if (result.Success && result.Identifier is not null)
        {
            var resolvedProviderId = result.ResolvedProviderId ?? context.Run.IssueProviderConfigId;
            run.Resolver.Register(proposal.Title, result.Identifier, result.Url, resolvedProviderId);
        }
    }

    /// <summary>
    /// Commits the results gathered so far and surfaces cancellation, matching the original
    /// early-exit behaviour of every cancellation path.
    /// </summary>
    private static void CommitAttemptedResults(SubIssueCreationRun run)
    {
        CommitSubIssueResults(run.Context, run.Results, run.Results.Count);
        run.OuterToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Records proposals beyond the cap as SkippedByCap — not counted as failures.
    /// </summary>
    private static void RecordProposalsSkippedByCap(SubIssueCreationRun run)
    {
        if (run.AllProposals.Count <= run.Cap)
            return;

        var context = run.Context;
        var cap = run.Cap;
        var skippedProposals = run.AllProposals.Skip(cap);
        foreach (var title in skippedProposals.Select(p => p.Title))
        {
            context.Logger.Information(
                "Sub-issue '{Title}' not created: exceeds MaxDecompositionSubIssues cap of {Cap}",
                title, cap);

            run.Results.Add(new SubIssueCreationResult
            {
                Title = title,
                Success = false,
                SkippedByCap = true,
                FailureReason = $"Not created: exceeds the configured cap of {cap} sub-issues"
            });
        }
    }

    /// <summary>
    /// State threaded through one sub-issue creation run so the per-proposal helpers stay within
    /// the parameter limit.
    /// </summary>
    private sealed class SubIssueCreationRun
    {
        public required PipelineStepContext Context { get; init; }
        public required IReadOnlyList<SubIssueProposal> AllProposals { get; init; }
        public required int Cap { get; init; }
        public required DependencyResolver Resolver { get; init; }
        public required CancellationTokenSource TimeoutCts { get; init; }
        public required CancellationToken OuterToken { get; init; }
        public required CancellationToken CreationToken { get; init; }
        public List<SubIssueCreationResult> Results { get; } = [];
    }

    /// <summary>
    /// Writes the collected sub-issue results to the run. Called from both the normal completion
    /// path and the early-exit cancellation path so the two cannot drift apart.
    /// </summary>
    /// <param name="attempted">
    /// Number of proposals that were actually attempted. On the normal path this equals
    /// <c>cappedProposals.Count</c>; on the cancellation path it equals the number of proposals
    /// that completed before the cancellation (i.e. <c>results.Count</c> at the point of exit).
    /// </param>
    private static void CommitSubIssueResults(
        PipelineStepContext context,
        List<SubIssueCreationResult> results,
        int attempted)
    {
        context.Run.SubIssueResults = results;
        // Attempted and Created only count proposals that were actually attempted (not skipped by cap)
        context.Run.DecompositionSubIssuesAttempted = attempted;
        context.Run.DecompositionSubIssuesCreated = results.Count(r => r.Success);
    }

    private static async Task<SubIssueCreationResult> CreateSingleIssueAsync(
        SubIssueProposal proposal,
        DependencyResolver resolver,
        PipelineStepContext context,
        TimeSpan? retryDelayOverride,
        CancellationToken ct)
    {
        // 6. Sanitize title and body
        var sanitizedTitle = TextSanitizer.SanitizeTitle(proposal.Title);
        var sanitizedBody = TextSanitizer.SanitizeMarkdown(proposal.Body);

        // Resolve target issue provider for cross-repo routing (needed before dependency resolution
        // so we can decide #N vs full URL based on whether the dependency is in the same tracker).
        var targetProviderId = ResolveTargetIssueProviderId(proposal, context);
        if (targetProviderId is null && context.ProjectContext is not null)
        {
            // A project epic's own tracker is the project's epic tracker, which is not polled for
            // agent:next; without a template's tracker to create the sub-issue in, it is not created.
            context.Logger.Error(
                "Sub-issue '{Title}' is not created: the project epic has no target tracker (its executor template is not in the project's repository list)",
                proposal.Title);
            // Note: sub-issue failure metrics are recorded by the API (AgentJobLifecycleService.HandleStepTransition),
            // not by agent pods. Agent pods are ephemeral and subject to the first-series problem (issue #2974).
            return new SubIssueCreationResult
            {
                Title = proposal.Title,
                Success = false,
                FailureReason = "no target tracker: the executor template is not in the project's repository list"
            };
        }

        // 7. Resolve dependencies and prepend to body.
        // The effective provider ID determines whether each dependency is in the same tracker (#N)
        // or a different one (full URL). For a repo epic with no project context, targetProviderId
        // is null and the run's own tracker is used for all sub-issues.
        var effectiveProviderId = targetProviderId ?? context.Run.IssueProviderConfigId;
        var dependencyLines = resolver.Resolve(proposal.Dependencies, effectiveProviderId, context.Logger);
        if (dependencyLines.Count > 0)
        {
            var depSection = string.Join("\n", dependencyLines);
            sanitizedBody = $"{depSection}\n\n{sanitizedBody}";
        }

        // 8. Apply labels: agent:next + agent:generated + allowed custom labels from proposal.
        var labels = BuildSubIssueLabels(proposal, context);

        // 9. Retry transient errors (3 attempts, exponential backoff: 0s, 1s, 3s)
        for (var attempt = 0; attempt < MaxRetryAttempts; attempt++)
        {
            if (attempt > 0)
            {
                var delay = retryDelayOverride ?? RetryDelays[attempt];
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
            }

            var attemptResult = await TryCreateIssueOnceAsync(
                proposal, sanitizedTitle, sanitizedBody, labels, targetProviderId, attempt, context, ct);

            if (attemptResult is not null)
                return attemptResult;
        }

        // Should not reach here, but safety net
        return new SubIssueCreationResult
        {
            Title = proposal.Title,
            Success = false,
            FailureReason = "Unexpected: exhausted retry loop without result"
        };
    }

    private static List<string> BuildSubIssueLabels(SubIssueProposal proposal, PipelineStepContext context)
    {
        // Agent-supplied labels are filtered through AgentLabels.FilterForIssueCreation:
        // non-agent labels and agent:next / agent:generated are kept; all other agent:* labels
        // (e.g. agent:epic-approved, agent:state:done) are dropped to prevent bypassing hub validation.
        var labels = new List<string> { AgentLabels.Next, AgentLabels.Generated };
        foreach (var label in proposal.Labels.Where(l => !string.IsNullOrWhiteSpace(l) && !labels.Contains(l, StringComparer.OrdinalIgnoreCase)))
        {
            // Keep non-agent labels; drop any agent:* label that isn't already in the seed list.
            if (!AgentLabels.All.Contains(label))
                labels.Add(label);
            else
                context.Logger.Warning(
                    "CreateSubIssues: dropping disallowed agent label '{Label}' from sub-issue '{Title}'",
                    label, proposal.Title);
        }

        return labels;
    }

    /// <summary>
    /// Attempts a single issue creation. Returns a completed <see cref="SubIssueCreationResult"/>
    /// when the attempt either succeeds or fails non-retryably. Returns null when the attempt
    /// failed transiently and should be retried.
    /// </summary>
    private static async Task<SubIssueCreationResult?> TryCreateIssueOnceAsync( // NOSONAR S107 — private helper; all params are independent issue creation inputs
        SubIssueProposal proposal,
        string sanitizedTitle,
        string sanitizedBody,
        List<string> labels,
        string? targetProviderId,
        int attempt,
        PipelineStepContext context,
        CancellationToken ct)
    {
        try
        {
            // Create the issue — route to specific provider if target is resolved,
            // otherwise use the dispatching template's default provider.
            var created = targetProviderId is not null
                ? await context.IssueOps.CreateIssueForProviderAsync(
                    targetProviderId, sanitizedTitle, sanitizedBody, labels, ct)
                : await context.IssueOps.CreateIssueAsync(
                    sanitizedTitle, sanitizedBody, labels, ct);

            context.Logger.Information(
                "Created issue {Identifier}: {Title}{RouteInfo}",
                created.Identifier, sanitizedTitle,
                targetProviderId is not null ? $" (routed to provider {targetProviderId})" : "");

            return new SubIssueCreationResult
            {
                Title = proposal.Title,
                Success = true,
                Identifier = created.Identifier,
                Url = created.Url,
                // TODO: ResolvedProviderId stores the template's IssueProviderId (targetProviderId),
                // which is the provider we *intended* to route to. If a future change adds fallback
                // behaviour inside CreateIssueForProviderAsync (e.g., retrying on a different
                // provider), the ID stored here would be stale. If this assumption breaks, the
                // cross-tracker dependency URL/short-form selection in DependencyResolver will
                // emit the wrong form for affected sub-issues. Consider asserting or logging when
                // created.Url does not start with the expected provider base URL.
                ResolvedProviderId = targetProviderId
            };
        }
        catch (OperationCanceledException)
        {
            return new SubIssueCreationResult
            {
                Title = proposal.Title,
                Success = false,
                FailureReason = "creation timeout exceeded"
            };
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            context.Logger.Warning(ex,
                "Transient error creating issue '{Title}' (attempt {Attempt}/{MaxAttempts})",
                proposal.Title, attempt + 1, MaxRetryAttempts);

            if (attempt == MaxRetryAttempts - 1)
            {
                // Last attempt — stop retrying
                Activity.Current?.RecordError(ex, ct);
                context.Logger.Warning("Exhausted retries for issue '{Title}': {Error}", proposal.Title, ex.Message);
                return new SubIssueCreationResult
                {
                    Title = proposal.Title,
                    Success = false,
                    FailureReason = $"Transient error after {MaxRetryAttempts} attempts: {ex.Message}"
                };
            }

            return null; // Retry
        }
        catch (Exception ex)
        {
            Activity.Current?.RecordError(ex, ct);
            context.Logger.Warning(ex,
                "Non-transient error creating issue '{Title}': {Error}", proposal.Title, ex.Message);
            return new SubIssueCreationResult
            {
                Title = proposal.Title,
                Success = false,
                FailureReason = $"Non-transient error: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Resolves the target issue provider config ID for a decomposed issue proposal:
    /// - a <c>targetRepository</c> that matches a template name in the project context: that template's tracker
    /// - otherwise, for a project epic (it has a <c>ProjectContext</c>): the executor template's tracker
    ///   (<see cref="ResolveExecutorIssueProviderId"/>), or null when the executor is not in the context,
    ///   in which case the sub-issue is not created
    /// - for a repo epic (no <c>ProjectContext</c>): null, the run's own tracker
    /// </summary>
    private static string? ResolveTargetIssueProviderId(SubIssueProposal proposal, PipelineStepContext context)
        => ResolveTargetIssueProviderId(proposal.TargetRepository, context.ProjectContext, context.Logger)
           ?? ResolveExecutorIssueProviderId(context.ProjectContext, context.Run.RepoProviderConfigId);

    /// <summary>
    /// The default target of a project epic's sub-issues: the tracker of the template whose repository
    /// the run executes in (the executor), never the epic tracker the run is bound to. Returns null when
    /// there is no project context or the executor is not in it.
    /// </summary>
    internal static string? ResolveExecutorIssueProviderId(
        DecompositionProjectContext? projectContext,
        string repoProviderConfigId)
    {
        var executor = projectContext?.Repositories
            .FirstOrDefault(r => string.Equals(r.RepoProviderId, repoProviderConfigId, StringComparison.Ordinal));

        return string.IsNullOrEmpty(executor?.IssueProviderId) ? null : executor.IssueProviderId;
    }

    /// <summary>
    /// Pure routing logic extracted for testability. Resolves a <c>targetRepository</c> value
    /// to an issue provider config ID using the project context's repository list.
    /// Returns null when the target is unresolvable (fallback to dispatching template's default provider).
    /// Never throws for invalid inputs — always falls back safely.
    /// </summary>
    internal static string? ResolveTargetIssueProviderId(
        string? targetRepository,
        DecompositionProjectContext? projectContext,
        Serilog.ILogger? logger = null)
    {
        // No target specified — use dispatching template's default provider
        if (string.IsNullOrEmpty(targetRepository))
            return null;

        // No project context — per-template decomposition, use default provider
        if (projectContext is null)
        {
            logger?.Warning(
                "targetRepository '{Target}' specified but no project context is available; using default provider",
                targetRepository);
            return null;
        }

        // Resolve targetRepository → matching repository target → issue provider ID
        var targetRepo = projectContext.Repositories
            .FirstOrDefault(r => string.Equals(r.TemplateName, targetRepository, StringComparison.Ordinal));

        if (targetRepo is null)
        {
            logger?.Warning(
                "Target repository '{Target}' not found in project '{Project}'; using dispatching template's provider",
                targetRepository, projectContext.ProjectName);
            return null;
        }

        // Target found but no issue provider ID configured
        if (string.IsNullOrEmpty(targetRepo.IssueProviderId))
        {
            logger?.Warning(
                "Target repository '{Target}' in project '{Project}' has no IssueProviderId; using dispatching template's provider",
                targetRepository, projectContext.ProjectName);
            return null;
        }

        return targetRepo.IssueProviderId;
    }

    /// <summary>
    /// Determines whether an exception represents a transient error that should be retried.
    /// Transient errors include network failures, rate limits, and server errors.
    /// </summary>
    private static bool IsTransient(Exception ex)
    {
        return ex is HttpRequestException httpEx &&
               (httpEx.StatusCode is null || // Network-level failure (no response)
                (int)httpEx.StatusCode.Value >= 500 || // Server errors
                httpEx.StatusCode == System.Net.HttpStatusCode.TooManyRequests || // Rate limit
                httpEx.StatusCode == System.Net.HttpStatusCode.RequestTimeout);
    }
}
