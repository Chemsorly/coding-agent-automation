using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

public partial class QualityGateExecutor
{
    /// <summary>Maximum consecutive transient provider errors before the retry loop is aborted.</summary>
    private const int MaxConsecutiveTransientRetries = 10;

    /// <summary>Consecutive empty fix-agent answers (exit 0, no tokens, no output) before the retry loop is aborted.</summary>
    private const int MaxConsecutiveSessionRestarts = 3;

    /// <summary>Fix rounds in a row that changed neither the commit nor a file before the retry loop is ended.</summary>
    private const int MaxConsecutiveUnchangedFixes = 2;

    private const string UnchangedFixesFailureReason =
        "Quality gates still fail and the fix agent changed nothing twice in a row; draft PR created.";

    /// <summary>What the fix rounds of one retry loop did in a row. Every loop starts with a new instance.</summary>
    private sealed class FixRoundCounters
    {
        public int TransientRetries { get; set; }
        public int SessionRestarts { get; set; }
        public int UnchangedFixes { get; set; }
    }

    private const int MaxCiRerunsPerLoop = 2;

    internal sealed class CiRerunState
    {
        public int Used;
        public QualityGateReport? LastReport;
        public string? Note;
    }

    /// <summary>
    /// Runs quality gate validation with retry logic and PR creation.
    /// </summary>
    public async Task ProceedToQualityGatesAsync(QualityGateContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var run = context.Run;
        var callbacks = context.Callbacks;
        callbacks.TransitionTo(PipelineStep.RunningQualityGates);

        try
        {
            using var linkedCts = context.OrchestratorCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, context.OrchestratorCts.Token)
                : null;
            var linkedCt = linkedCts?.Token ?? ct;

            callbacks.EmitOutputLine("🏗️ Running quality gates...");
            var report = await RunQualityGateValidationAsync(context, run.WorkspacePath!, linkedCt);

            report = await AppendExternalCiIfNeededAsync(context, report, allowEmptyCommit: false, ct: linkedCt);
            if (run.CurrentStep.IsQualityGateExitState()) return;

            LogAndRecordReport(context, report, "quality gates");

            (report, var endedByProviderFailure) = await RunRetryLoopAsync(context, report, "Quality gate retry agent", linkedCt);
            if (run.CurrentStep.IsQualityGateExitState()) return;

            // Spec 056 DD14: a used-up quota or a rejected login opens no draft PR and asks the provider nothing more;
            // the API pauses the credential and queues the work again.
            if (context.AbortCategory is AgentErrorCategory.ProviderQuotaExhausted or AgentErrorCategory.PermanentAuthFailure)
            {
                await FailOnProviderUnavailableAsync(context);
                return;
            }

            if (run.RunType == PipelineRunType.Rework)
                await FinalizeReworkAsync(context, report, endedByProviderFailure, linkedCt);
            else if (report.AllPassed)
                await RunPostRetryCleanupAndFinalizeAsync(context, report, linkedCt);
            else
                await FinalizeDraftPrAsync(context, run, report, "exhausted", endedByProviderFailure, linkedCt);
        }
        catch (OperationCanceledException ex)
        {
            if (run.CurrentStep is not (PipelineStep.Cancelled or PipelineStep.Failed))
            {
                _logger.Information(ex, "Pipeline {RunId} was cancelled during quality gates", run.RunId);
                // Not finalized here: the token is already cancelled, so a transition sent now would be dropped
                // and the run would report a non-terminal step. PipelineRunExecutionHost handles the rethrow, and
                // AgentJobRunner decides between a retry (SIGTERM) and a Cancelled outcome (operator cancel).
                throw;
            }
        }
        catch (Exception ex)
        {
            if (run.CurrentStep.IsTerminal()) return;
            _logger.Error(ex, "Pipeline {RunId} quality gate validation failed", run.RunId);
            run.FailureReason = $"Quality gate validation error: {ex.Message}";
            _logger.Information(
                "Pipeline {RunId} QualityGateExecutor swapping label to agent:state:error for issue {IssueIdentifier} (reason=quality gate validation error)",
                run.RunId, run.IssueIdentifier);
            var failureOutputLine = $"❌ Pipeline failed: {run.FailureReason}";
            await RunFailure.FailAsync(new FailPhaseRequest(
                run, run.FailureReason, PipelineStep.Failed, context.Callbacks, CancellationToken.None)
            {
                Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.Error),
                OutputLine = failureOutputLine
            });
        }
    }

    /// <summary>
    /// Runs the pre-PR cleanup agent, then the final quality gate pass, and finalizes the PR.
    /// Called after the initial retry loop passes all quality gates.
    /// The final pass only runs when the cleanup changed something: otherwise <paramref name="passedReport"/> already covers this code.
    /// </summary>
    private async Task RunPostRetryCleanupAndFinalizeAsync(QualityGateContext context, QualityGateReport passedReport, CancellationToken linkedCt)
    {
        var run = context.Run;
        var config = context.Config;
        var callbacks = context.Callbacks;

        callbacks.TransitionTo(PipelineStep.PreparingForPullRequest);
        callbacks.EmitOutputLine("🧹 Preparing for pull request — running cleanup...");

        var cleanupPrompt = PromptBuilder.BuildCleanupPrompt();
        run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.System, Content = cleanupPrompt });
        callbacks.NotifyChange();

        var treeBeforeCleanup = await TryCaptureTreeStateAsync(context, linkedCt);
        try
        {
            run.ChangedBySeparateAgent = true; // set first: a failed agent may still have changed files
            var cleanupResult = await AgentPhaseExecutor.ExecuteAgentRawAsync(
                new AgentExecutionRequest
                {
                    AgentProvider = context.AgentProvider,
                    Prompt = cleanupPrompt,
                    Run = run,
                    Config = config,
                    Description = "Pre-PR cleanup agent",
                    Logger = _logger,
                    Phase = "cleanup",
                    UseLightTier = true,
                    OnChange = callbacks.NotifyChange,
                    OnOutputLine = line => callbacks.EmitOutputLine(line),
                    EnvironmentVariables = context.InjectedSecrets,
                    ReportStallEvent = AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent)
                },
                linkedCt);

            var outputSummary = cleanupResult.OutputLines.Count > 0
                ? string.Join(Environment.NewLine, cleanupResult.OutputLines.TakeLast(PipelineConstants.OutputTailLineCount))
                : PipelineConstants.NoOutputFallback;
            run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.Agent, Content = outputSummary });

            await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, _logger, linkedCt);
            await _prOrchestrator.UpdateFileChangeStatsAsync(run, context.RepoProvider);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} cleanup agent call failed, continuing to final quality gates", run.RunId);
            run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.System, Content = $"Agent error during cleanup: {ex.Message}" });
        }

        var report = passedReport;
        var endedByProviderFailure = false;
        var treeAfterCleanup = await TryCaptureTreeStateAsync(context, linkedCt);
        if (IsSameTreeState(treeBeforeCleanup, treeAfterCleanup))
        {
            _logger.Information("Pipeline {RunId} final quality gates skipped: the cleanup left the code unchanged", run.RunId);
            callbacks.EmitOutputLine("⏭️ Final quality gates skipped — the cleanup changed nothing");
        }
        else
        {
            var finalGates = await RunFinalGatesAsync(
                context,
                "🏗️ Running final quality gates after cleanup...",
                "final quality gates",
                linkedCt);
            if (finalGates is null) return;
            (report, endedByProviderFailure) = finalGates.Value;
        }

        if (await TryEndOnProviderAbortAsync(context)) return;

        var afterReview = await ReviewFixesAndRerunGatesAsync(context, report, endedByProviderFailure, linkedCt);
        if (afterReview is null) return;
        (report, endedByProviderFailure) = afterReview.Value;

        if (await TryEndOnProviderAbortAsync(context)) return;

        if (report.AllPassed)
        {
            // Capture a fallback notBefore anchor before FinalizePullRequest runs.
            // The actual mark-ready timestamp (run.PrMarkedReadyAt) is set inside
            // RunPostPrSequenceAsync after UpdatePullRequestAsync(markReady:true) succeeds,
            // and is preferred by HandlePostPrCiAsync when non-null. This fallback anchors
            // only against CI runs started before FinalizePullRequest was called — a weaker
            // guard than the actual mark-ready time but never worse than the pre-fix behavior.
            // NOTE (issue #3243): prReadyFallback is captured here, before the
            // FinalizePullRequest await. FinalizePullRequest is async and runs brain sync,
            // reflection, the mark-ready API call, and PR description generation — all of which
            // execute after this timestamp. The fallback therefore precedes all of that work by
            // potentially many seconds. This is only used when run.PrMarkedReadyAt is null
            // (draft PRs, mark-ready errors); on the happy path PrMarkedReadyAt is preferred.
            // The residual risk is confined to already-degraded fallback scenarios and is never
            // worse than pre-fix behavior, but reviewers should be aware the fallback anchor
            // is not tight.
            var prReadyFallback = DateTime.UtcNow;
            await callbacks.FinalizePullRequest(run, false, linkedCt);
            BrainEvidenceRecorder.MarkPostPr(run);

            // Wait for post-PR CI and handle retry/draft if it fails.
            // Extracted to keep RunPostRetryCleanupAndFinalizeAsync within complexity threshold.
            await HandlePostPrCiAsync(context, report, prReadyFallback, linkedCt);
        }
        else
            await FinalizeDraftPrAsync(context, run, report, "exhausted after cleanup", endedByProviderFailure, linkedCt);
    }

    private async Task<(QualityGateReport Report, bool EndedByProviderFailure)?> RunFinalGatesAsync(
        QualityGateContext context,
        string outputLine,
        string logLabel,
        CancellationToken linkedCt)
    {
        var run = context.Run;
        var callbacks = context.Callbacks;

        callbacks.EmitOutputLine(outputLine);
        callbacks.TransitionTo(PipelineStep.RunningQualityGates);
        var report = await RunQualityGateValidationAsync(context, run.WorkspacePath!, linkedCt);
        report = await AppendExternalCiIfNeededAsync(context, report, allowEmptyCommit: true, skipCiIfNoChanges: true, ct: linkedCt);
        if (run.CurrentStep.IsQualityGateExitState()) return null;

        LogAndRecordReport(context, report, logLabel);
        (report, var endedByProviderFailure) = await RunRetryLoopAsync(context, report, "Final QG retry agent", linkedCt);
        if (run.CurrentStep.IsQualityGateExitState()) return null;

        return (report, endedByProviderFailure);
    }

    private async Task<(QualityGateReport Report, bool EndedByProviderFailure)?> ReviewFixesAndRerunGatesAsync(
        QualityGateContext context,
        QualityGateReport report,
        bool endedByProviderFailure,
        CancellationToken linkedCt)
    {
        if (!report.AllPassed || context.ReviewChangesSinceReview is not { } reviewChanges || !await reviewChanges(linkedCt))
            return (report, endedByProviderFailure);

        return await RunFinalGatesAsync(
            context,
            "🏗️ Running final quality gates after the review of fixes...",
            "final quality gates after review",
            linkedCt);
    }

    /// <summary>
    /// Waits for post-PR CI after FinalizePullRequest and routes failures through the retry loop.
    /// Extracted from <see cref="RunPostRetryCleanupAndFinalizeAsync"/> to reduce cognitive complexity.
    /// </summary>
    /// <param name="prReadyFallback">
    /// Fallback timestamp captured just before <c>FinalizePullRequest</c> was called in
    /// <see cref="RunPostRetryCleanupAndFinalizeAsync"/>. Used as the <c>notBefore</c> filter
    /// only when <see cref="PipelineRun.PrMarkedReadyAt"/> is null (mark-ready call was skipped
    /// or failed). When <c>PrMarkedReadyAt</c> is set (happy path), it is preferred because it
    /// accurately reflects when <c>UpdatePullRequestAsync(markReady:true)</c> completed, closing
    /// the window where a push-event CI run starting between the fallback and actual mark-ready
    /// could be wrongly accepted as the post-PR CI check.
    /// </param>
    private async Task HandlePostPrCiAsync(QualityGateContext context, QualityGateReport report, DateTime prReadyFallback, CancellationToken linkedCt)
    {
        var run = context.Run;
        // Prefer the actual mark-ready timestamp (set by RunPostPrSequenceAsync after
        // UpdatePullRequestAsync(markReady:true) succeeds) over the pre-FinalizePullRequest fallback.
        // This closes the window where a push-event CI that started between prReadyFallback and the
        // actual mark-ready call could be wrongly accepted as the pull_request-event CI — the root
        // cause of issue #3114. Note: in the OCE case (UpdatePullRequestAsync(markReady:true) succeeds
        // and sets PrMarkedReadyAt, then a subsequent call inside RunPostPrSequenceAsync throws OCE),
        // FinalizePullRequest propagates the OCE and this line is never reached — the path is safe.
        var notBefore = run.PrMarkedReadyAt ?? prReadyFallback;
        // FinalizePullRequest has just set the run's terminal step (Completed for a ready PR).
        // The retry loop moves the run through GeneratingCode and RunningQualityGates, so a
        // passing retry must restore that step. Otherwise the run ends on a non-terminal step
        // and is recorded as Failed/AgentError although its PR is ready and green (issue #3111).
        var finalizedStep = run.CurrentStep;
        report = await WaitForPostPrCiAsync(context, report, notBefore, linkedCt);
        BrainEvidenceRecorder.RecordReport(context.Run, context.Run.QualityGateHistory.Count, report);
        if (run.CurrentStep.IsQualityGateExitState()) return;

        if (!report.AllPassed)
        {
            (report, var endedByProviderFailure) = await RunRetryLoopAsync(context, report, "Post-PR CI retry agent", linkedCt);
            if (run.CurrentStep.IsQualityGateExitState()) return;

            if (report.AllPassed)
            {
                run.CurrentStep = finalizedStep;
                await context.Callbacks.RecheckGateConfig(run, linkedCt);
                await context.Callbacks.RewriteBrainInbox(run, linkedCt);
            }
            else
                await FinalizeDraftPrAsync(context, run, report, "post-PR CI failed after retries", endedByProviderFailure, linkedCt);
        }
    }

    /// <summary>
    /// Polls external CI after the PR has been promoted to ready-for-review. This validates
    /// CI workflows that only trigger on <c>pull_request</c> events (not on branch pushes),
    /// which would not have been caught by the pre-PR <see cref="AppendExternalCiIfNeededAsync"/>
    /// call if that call exited early via the <c>skipCiIfNoChanges</c> path.
    /// Delegates to <see cref="CiPollingCoordinator.WaitForPostPrCiAsync"/> which owns the
    /// polling logic, telemetry recording, and InfrastructureRetryCount isolation.
    /// </summary>
    private Task<QualityGateReport> WaitForPostPrCiAsync(
        QualityGateContext context,
        QualityGateReport report,
        DateTime notBefore,
        CancellationToken ct)
        => _ciPollingCoordinator.WaitForPostPrCiAsync(context, report, notBefore, ct);

    /// <summary>
    /// Spec 056 DD14: the fix agent's provider refused further calls (quota used up or login rejected). The run ends
    /// Failed with the provider's text; no failure feedback call, no push, no draft PR. The API turns the category into
    /// <c>ProviderUnavailable</c> when the completion carries the provider failure.
    /// </summary>
    private async Task FailOnProviderUnavailableAsync(QualityGateContext context)
    {
        var run = context.Run;
        _logger.Warning("Pipeline {RunId}: {Reason}; ending the run without a draft PR",
            run.RunId, RunFailure.ProviderAbortReason(context.AbortCategory!.Value));
        await RunFailure.FailForProviderAbortAsync(run, context.Callbacks, context.AbortCategory!.Value, context.AbortDetail);
    }

    /// <summary>
    /// Spec 056 DD14: a used-up quota or rejected login in the cleanup, in the fix agent of the final gates or in any
    /// earlier call of the run ends the run before the PR is marked ready; the API pauses the credential and queues the
    /// work again. Returns true when the run was ended.
    /// </summary>
    private async Task<bool> TryEndOnProviderAbortAsync(QualityGateContext context)
    {
        if (context.AbortCategory is null && context.Run.ProviderAbortResult is { } abort)
        {
            context.AbortCategory = abort.ErrorCategory;
            context.AbortDetail = RunFailure.ProviderAbortDetail(abort);
        }
        if (context.AbortCategory is not (AgentErrorCategory.ProviderQuotaExhausted or AgentErrorCategory.PermanentAuthFailure))
            return false;
        await FailOnProviderUnavailableAsync(context);
        return true;
    }

    /// <summary>
    /// Encapsulates the draft-PR finalization pattern: log a warning, emit a UI line,
    /// build and enqueue an error summary, collect failure feedback, then finalize as draft PR.
    /// </summary>
    /// <param name="endedByProviderFailure">
    /// True when the retry loop stopped because the fix agent's model provider failed, not because the retries ran
    /// out: the lines say so and the run is an infrastructure failure.
    /// </param>
    private async Task FinalizeDraftPrAsync(
        QualityGateContext context,
        PipelineRun run,
        QualityGateReport report,
        string logContext,
        bool endedByProviderFailure,
        CancellationToken ct)
    {
        var config = context.Config;
        var callbacks = context.Callbacks;

        if (endedByProviderFailure)
        {
            _logger.Warning("Pipeline {RunId} retry loop stopped by an agent provider failure ({LogContext}), finalizing as draft PR",
                run.RunId, logContext);
            callbacks.EmitOutputLine("❌ Agent provider unavailable — leaving PR as draft (infrastructure failure, not a code problem)");
        }
        else
        {
            _logger.Warning("Pipeline {RunId} retry loop ended after {RetryCount} of {MaxRetries} retries ({LogContext}), finalizing as draft PR",
                run.RunId, run.RetryCount, config.MaxRetries, logContext);
            callbacks.EmitOutputLine($"⚠️ Quality gates failed after {run.RetryCount} retries, leaving PR as draft");
        }

        var errorSummary = BuildQualityGateErrorSummary(report);
        run.RetryErrors.Enqueue(errorSummary);

        await CollectFailureFeedbackAsync(context, run, report, ct);

        // Set FailureCategory before FinalizePullRequest so that:
        // (a) FinalizePullRequest sees the correct FailureCategory if it reads run.FailureCategory,
        // (b) if FinalizePullRequest throws, the category is still recorded on the run object
        // and the metric will emit "quality_gate_exhausted" instead of "unknown".
        // An infrastructure failure of external CI stays one, and so does a failure of the fix agent's model
        // provider: neither is the agent's failure.
        run.FailureCategory = GateFailureCategory(report, endedByProviderFailure);
        await callbacks.FinalizePullRequest(run, true, ct);
    }

    private static FailureReason GateFailureCategory(QualityGateReport report, bool endedByProviderFailure) =>
        endedByProviderFailure || report.ExternalCi is { IsInfrastructureFailure: true }
            ? FailureReason.InfrastructureFailure
            : FailureReason.QualityGateExhausted;

    /// <summary>
    /// Ends a PR rework run after the retries: there is no cleanup agent, no code review and no failure feedback,
    /// and the pull request keeps its draft state. <c>isDraft</c> only tells the finalization that the gates failed.
    /// </summary>
    private async Task FinalizeReworkAsync(
        QualityGateContext context, QualityGateReport report, bool endedByProviderFailure, CancellationToken ct)
    {
        var run = context.Run;
        if (!report.AllPassed)
        {
            _logger.Warning("Pipeline {RunId} rework ended after {RetryCount} of {MaxRetries} retries with failing quality gates",
                run.RunId, run.RetryCount, context.Config.MaxRetries);
            context.Callbacks.EmitOutputLine("⚠️ Quality gates still fail — nothing more is pushed");
            run.RetryErrors.Enqueue(BuildQualityGateErrorSummary(report));
            run.FailureCategory = GateFailureCategory(report, endedByProviderFailure);
            // The shared reason speaks of a draft PR, which a rework run never creates.
            if (run.FailureReason == UnchangedFixesFailureReason)
                run.FailureReason = null;
        }

        await context.Callbacks.FinalizePullRequest(run, !report.AllPassed, ct);
    }

    /// <summary>
    /// Collects failure feedback from the agent after max retries are exhausted.
    /// This is a dedicated agent call that does NOT count against MaxRetries.
    /// Non-fatal: any exception or timeout produces a fallback feedback record.
    /// </summary>
    private async Task CollectFailureFeedbackAsync(
        QualityGateContext context,
        PipelineRun run,
        QualityGateReport latestReport,
        CancellationToken ct)
    {
        // TODO: The preamble output line is emitted unconditionally before CollectFeedbackCoreAsync is
        // awaited. If CollectFeedbackCoreAsync re-throws OperationCanceledException (pipeline cancellation),
        // the "📋 Collecting failure feedback..." line will already have been emitted. Previously this line
        // was inside the try block, so pre-condition failures would not have emitted it. This is a minor
        // cosmetic regression: the output line appears even when the operation is cancelled before it starts.
        context.Callbacks.EmitOutputLine("📋 Collecting failure feedback...");

        var issue = context.Issue ?? new IssueDetail
        {
            Identifier = run.IssueIdentifier,
            Title = run.IssueTitle,
            Description = "(Issue description not available)",
            Labels = [],
            IsAuthorVerified = run.IsSubjectAuthorVerified
        };

        await _feedbackService.CollectFeedbackCoreAsync(
            new FeedbackCollectionRequest
            {
                Run = run,
                AgentProvider = context.AgentProvider,
                HistoryService = _historyService,
                PromptFactory = cats => FeedbackPromptBuilder.BuildFailureFeedbackPrompt(
                    run, issue, latestReport, cats.HarnessCategories, cats.IssueCategories),
                Outcome = FeedbackOutcome.Failure,
                FeedbackTimeoutSeconds = context.Config.FeedbackTimeoutSeconds,
                TransientRetryDelay = context.Config.TransientRetryDelay,
                EmitOutputLine = line => context.Callbacks.EmitOutputLine(line)
            },
            ct);

        // Log success after the call; run.Feedback is set by CollectFeedbackCoreAsync on the happy path.
        if (run.Feedback is not null)
            _logger.Information("Pipeline {RunId} failure feedback collected successfully. Category: {Category}",
                run.RunId, run.Feedback.Harness.Category ?? "(none)");
    }

    private static bool CanRerunCi(QualityGateContext context, QualityGateReport report, CiRerunState state) =>
        context.PipelineProvider is not null
        && report.Compilation.Passed
        && (report.Tests?.Passed ?? true)
        && report.ExternalCi is { Passed: false, FromCompletedCiRun: true, IsInfrastructureFailure: not true }
        && state.Used < MaxCiRerunsPerLoop
        && !ReferenceEquals(report, state.LastReport);

    internal async Task<QualityGateReport?> TryRerunCiAsync(
        QualityGateContext context, QualityGateReport report, CiRerunState state, CancellationToken ct)
    {
        if (!CanRerunCi(context, report, state))
            return null;

        context.Callbacks.EmitOutputLine("♻️ CI failed — re-running it once on unchanged code before asking the agent to fix it");
        context.Callbacks.TransitionTo(PipelineStep.RunningQualityGates);

        var localOnly = new QualityGateReport
        {
            Compilation = report.Compilation,
            Tests = report.Tests,
            ExternalCi = null
        };
        var rerun = await AppendExternalCiIfNeededAsync(context, localOnly, allowEmptyCommit: true, ct: ct);
        if (rerun.ExternalCi is null)
            return null;

        state.Used++;
        state.LastReport = rerun;
        state.Note = rerun.ExternalCi is { Passed: false, FromCompletedCiRun: true }
            ? "CI failed again on a re-run of unchanged code, so the failure is real."
            : null;

        if (context.Run.CurrentStep.IsQualityGateExitState())
            return rerun;

        LogAndRecordReport(context, rerun, "CI re-run");
        _logger.Information("Pipeline {RunId} CI re-run on unchanged code: {Result}",
            context.Run.RunId, rerun.AllPassed ? "passed" : "failed");
        return rerun;
    }

    private static string BuildRetryPromptSummary(QualityGateReport report, int pendingAttemptNum,
        QualityGateContext context, IReadOnlyList<string> attemptFailures, CiRerunState ciRerun)
    {
        var retryPromptSummary = BuildQualityGateRetryPrompt(report, pendingAttemptNum, context.Config.MaxRetries,
            attemptFailures);
        if (context.Run.ChangedBySeparateAgent)
            retryPromptSummary += $"\n\n{SeparateAgentRetryHint}";
        if (ciRerun.Note is not null && ReferenceEquals(report, ciRerun.LastReport))
            retryPromptSummary = ciRerun.Note + "\n\n" + retryPromptSummary;
        return retryPromptSummary;
    }

    /// <summary>
    /// Encapsulates the shared retry pattern: execute agent → run QG validation → append external CI → check results.
    /// Returns the final <see cref="QualityGateReport"/> after all retries are exhausted or the report passes,
    /// and whether the loop stopped because the fix agent's model provider failed.
    /// </summary>
    /// <param name="context">The quality gate context containing run, config, callbacks, and providers.</param>
    /// <param name="initialReport">The report from the preceding QG validation run.</param>
    /// <param name="retryAgentDescription">Description prefix for the retry agent (used in logging and chat history).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The final quality gate report after retries, and <c>EndedByProviderFailure</c>: <see langword="true"/> when the
    /// loop stopped on a permanent provider failure or on the consecutive-transient cap, so the failure is the
    /// provider's and not the agent's.
    /// </returns>
    private async Task<(QualityGateReport Report, bool EndedByProviderFailure)> RunRetryLoopAsync(
        QualityGateContext context,
        QualityGateReport initialReport,
        string retryAgentDescription,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        var callbacks = context.Callbacks;
        var report = initialReport;

        var fixRounds = new FixRoundCounters();
        var endedByProviderFailure = false;

        var attemptFailures = new List<string>();
        var lastRecordedAttempt = 0;
        var ciRerun = new CiRerunState();
        while (!report.AllPassed && run.RetryCount < config.MaxRetries
            && !run.CurrentStep.IsQualityGateExitState())
        {
            if (await TryRerunCiAsync(context, report, ciRerun, ct) is { } rerunReport)
            {
                report = rerunReport;
                continue;
            }

            // Compute the pending attempt number for logging/prompts without modifying run.RetryCount
            // yet.  run.RetryCount is only incremented inside RunFixAgentIterationAsync, on the
            // RetryOutcome.Retry (default) branch, so that it reflects the number of real fix-agent
            // attempts that actually ran rather than the number of loop iterations entered (which
            // includes transient and session-restart iterations that do not consume a retry budget slot).
            var pendingAttemptNum = run.RetryCount + 1;
            var errorSummary = BuildQualityGateErrorSummary(report);
            if (pendingAttemptNum != lastRecordedAttempt)
            {
                attemptFailures.Add(errorSummary);
                lastRecordedAttempt = pendingAttemptNum;
            }

            _logger.Information("Pipeline {RunId} quality gates failed, auto-retry {RetryCount}/{MaxRetries}", run.RunId, pendingAttemptNum, config.MaxRetries);
            callbacks.EmitOutputLine($"🔄 Quality gates failed, retrying (attempt {pendingAttemptNum}/{config.MaxRetries})");

            // Short-circuit: CI-never-started exhaustion is an infrastructure failure, not a code problem.
            // The LLM cannot fix a missing CI trigger — break immediately so FinalizeDraftPrAsync is called
            // instead of wasting a retry budget slot on a pointless agent invocation.
            if (report.ExternalCi is { Passed: false, IsInfrastructureFailure: true })
            {
                _logger.Warning("Pipeline {RunId} CI-never-started infrastructure failure — not invoking LLM fix", run.RunId);
                callbacks.EmitOutputLine("❌ CI infrastructure failure (never started) — not retrying with LLM");
                break;
            }

            // NOTE [WARNING]: Two independent guards are combined here via OR to handle both the
            // multi-QGC case (where BuildAggregateReport only propagates the first failing QGC's
            // Tests flag) and the single-QGC path. The logic is correct but could become fragile
            // if BuildAggregateReport is changed. See review finding: Correctness WARNING.
            // NOTE [WARNING]: hasQualityGateOutput is derived solely from the infra-kill flag. However,
            // WriteGateOutput also skips writing files when stdout AND stderr are both empty regardless
            // of infra-kill classification. A non-infra failure with empty output would set
            // hasQualityGateOutput=true and direct the agent to an empty quality-gates directory.
            // Fix: propagate a "files were written" flag from WriteGateOutput into GateResult.
            // See review finding: Correctness WARNING — QualityGateExecutor.RetryLoop.cs
            // The priorRetryErrors overload derives hasQualityGateOutput the same way and, from the
            // second retry on, adds the "Prior attempt failures" history (issue #2364).
            var retryPromptSummary = BuildRetryPromptSummary(report, pendingAttemptNum, context, attemptFailures, ciRerun);

            run.ChatHistory.Enqueue(new ChatEntry
            {
                Role = ChatRole.System,
                Content = retryPromptSummary
            });

            callbacks.TransitionTo(PipelineStep.GeneratingCode);

            var fixPrompt = $"{retryPromptSummary}\n\n{PipelineConstants.GitRestrictionShort}";
            run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.System, Content = fixPrompt });
            callbacks.NotifyChange();

            // Run the fix agent and classify the result; extracted to reduce cognitive complexity.
            // RetryDecision carries the control-flow intent; fixRounds carries the counters to the next round.
            var decision = await RunFixRoundAsync(context, fixPrompt, retryAgentDescription, pendingAttemptNum, fixRounds, ct);
            if (decision.ShouldContinue) continue;
            if (decision.ShouldBreak)
            {
                endedByProviderFailure = decision.EndedByProviderFailure;
                break;
            }

            // Record the error that triggered this real fix attempt. Enqueuing here (after the
            // ShouldContinue / ShouldBreak guards) ensures transient 429/503 iterations and
            // session-restart iterations — which never reach the QG validation below — do not
            // add entries. Only iterations where the fix agent genuinely ran and QG will be
            // re-evaluated contribute to run.RetryErrors.
            run.RetryErrors.Enqueue(errorSummary);

            callbacks.TransitionTo(PipelineStep.RunningQualityGates);
            report = await RunQualityGateValidationAsync(context, run.WorkspacePath!, ct);

            report = await AppendExternalCiIfNeededAsync(context, report, allowEmptyCommit: true, ct: ct);
            if (run.CurrentStep.IsQualityGateExitState()) return (report, false);

            LogAndRecordReport(context, report, "retry quality gates");
        }

        return (report, endedByProviderFailure);
    }

    /// <summary>
    /// Runs the fix agent once, records what it changed and applies the caps on rounds in a row. The returned decision
    /// ends the loop after <see cref="MaxConsecutiveSessionRestarts"/> empty answers or
    /// <see cref="MaxConsecutiveUnchangedFixes"/> rounds without a change. A transient or empty answer neither counts as
    /// an unchanged round nor resets the count.
    /// </summary>
    private async Task<RetryDecision> RunFixRoundAsync(
        QualityGateContext context,
        string fixPrompt,
        string retryAgentDescription,
        int pendingAttemptNum,
        FixRoundCounters counters,
        CancellationToken ct)
    {
        var run = context.Run;
        var before = await TryCaptureTreeStateAsync(context, ct);
        var decision = await RunFixAgentIterationAsync(
            context, fixPrompt, retryAgentDescription, pendingAttemptNum, counters.TransientRetries, ct);
        var after = await TryCaptureTreeStateAsync(context, ct);
        BrainEvidenceRecorder.RecordFixFingerprints(run, before?.Files, after?.Files);

        counters.TransientRetries = decision.ConsecutiveTransientRetries;
        counters.SessionRestarts = decision.IsSessionRestart ? counters.SessionRestarts + 1 : 0;
        if (HasHitEmptyAnswerCap(run, context.Callbacks, counters.SessionRestarts))
            return decision with { ShouldBreak = true, ShouldContinue = false, EndedByProviderFailure = true };

        if (decision.ShouldContinue || decision.ShouldBreak)
            return decision;

        counters.UnchangedFixes = IsSameTreeState(before, after) ? counters.UnchangedFixes + 1 : 0;
        return HasHitUnchangedFixCap(run, context.Callbacks, counters.UnchangedFixes)
            ? decision with { ShouldBreak = true }
            : decision;
    }

    private bool HasHitEmptyAnswerCap(PipelineRun run, IPipelineCallbacks callbacks, int consecutiveSessionRestarts)
    {
        if (consecutiveSessionRestarts < MaxConsecutiveSessionRestarts)
            return false;

        _logger.Warning(
            "Pipeline {RunId} retry {RetryCount}: the fix agent returned {Count} empty answers in a row, breaking retry loop",
            run.RunId, run.RetryCount, consecutiveSessionRestarts);
        callbacks.EmitOutputLine($"❌ The fix agent returned {consecutiveSessionRestarts} empty answers in a row — stopping the retries");
        return true;
    }

    private bool HasHitUnchangedFixCap(PipelineRun run, IPipelineCallbacks callbacks, int consecutiveUnchangedFixes)
    {
        if (consecutiveUnchangedFixes < MaxConsecutiveUnchangedFixes)
            return false;

        _logger.Warning(
            "Pipeline {RunId} retry {RetryCount}: the fix agent changed nothing {Count} times in a row, breaking retry loop",
            run.RunId, run.RetryCount, consecutiveUnchangedFixes);
        callbacks.EmitOutputLine("⏹️ The fix agent changed nothing twice in a row — stopping the retries");
        run.FailureReason = UnchangedFixesFailureReason;
        return true;
    }

    /// <summary>
    /// Executes one fix-agent invocation inside the retry loop, classifies the result, and
    /// dispatches to the appropriate named handler. Returns a <see cref="RetryDecision"/>
    /// carrying the control-flow intent (<see cref="RetryDecision.ShouldBreak"/> /
    /// <see cref="RetryDecision.ShouldContinue"/>), the updated consecutive-transient counter,
    /// and the retry-count delta to apply. Extracted from <see cref="RunRetryLoopAsync"/> to
    /// reduce cognitive complexity.
    /// </summary>
    /// <summary>Captures a working-tree fingerprint; returns null on any non-OCE exception (spec 054 DD5).</summary>
    private async Task<IReadOnlyDictionary<string, string>?> TryFingerprintAsync(
        QualityGateContext context, CancellationToken ct)
    {
        try
        {
            return await context.RepoProvider.GetWorkingTreeFingerprintAsync(
                context.Run.WorkspacePath!,
                [.. context.Config.BlacklistedPaths, .. context.Config.PipelineInjectedPaths],
                ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Working-tree fingerprint failed for run {RunId}, continuing without it", context.Run.RunId);
            return null;
        }
    }

    /// <summary>
    /// Captures the commit and the working-tree fingerprint, so a comparison also notices an agent that
    /// committed its change. Returns null when either is unavailable.
    /// </summary>
    private async Task<TreeState?> TryCaptureTreeStateAsync(QualityGateContext context, CancellationToken ct)
    {
        var head = await _ciPollingCoordinator.TryReadHeadShaAsync(context, "could not read HEAD to detect changes", ct);
        var files = await TryFingerprintAsync(context, ct);
        return head is null || files is null ? null : new TreeState(head, files);
    }

    /// <summary>True only when both states are known and equal: an unknown state counts as changed.</summary>
    private static bool IsSameTreeState(TreeState? before, TreeState? after) =>
        before is not null && after is not null
        && before.Head == after.Head
        && HasSameFiles(before.Files, after.Files);

    /// <summary>Whether two working-tree fingerprints name the same files with the same content.</summary>
    internal static bool HasSameFiles(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after) =>
        before.Count == after.Count
        && before.All(f => after.TryGetValue(f.Key, out var hash) && hash == f.Value);

    private sealed record TreeState(string Head, IReadOnlyDictionary<string, string> Files);

    private async Task<RetryDecision> RunFixAgentIterationAsync(
        QualityGateContext context,
        string fixPrompt,
        string retryAgentDescription,
        int pendingAttemptNum,
        int consecutiveTransientRetries,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        var callbacks = context.Callbacks;

        try
        {
            var agentResult = await AgentPhaseExecutor.ExecuteAgentAndRecordAsync(
                new AgentExecutionRequest
                {
                    AgentProvider = context.AgentProvider,
                    Prompt = fixPrompt,
                    Run = run,
                    Config = config,
                    Description = $"{retryAgentDescription} (attempt {pendingAttemptNum})",
                    Logger = _logger,
                    // Counts the fix agent's sessions, time and tokens under the quality_gate phase.
                    Phase = PipelineTelemetry.RunPhases.QualityGate,
                    EnvironmentVariables = context.InjectedSecrets,
                    ReportStallEvent = AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent)
                },
                callbacks, ct,
                resumeSessionId: run.CodegenSessionId);

            // run.RetryCount is mutated once here — after the handler returns —
            // via decision.RetryCountDelta, so that all four outcome paths share a single
            // mutation site rather than incrementing independently.
            var outcome = ClassifyRetryOutcome(agentResult);
            var decision = outcome switch
            {
                RetryOutcome.TransientWait => await HandleTransientAsync(run, config, consecutiveTransientRetries, ct),
                RetryOutcome.AbortAuth => await HandleAuthAbortAsync(context, agentResult!, consecutiveTransientRetries),
                RetryOutcome.RestartSession => await HandleSessionRestartAsync(run, consecutiveTransientRetries),
                _ => await HandleDefaultRetryAsync(run, agentResult, context.RepoProvider)
            };
            run.RetryCount += decision.RetryCountDelta;
            return decision;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // NOTE: This catch block is a defensive guard. In the current implementation,
            // ExecuteAgentAndRecordAsync absorbs all non-cancellation exceptions and returns null,
            // so exceptions cannot propagate to here from the agent call. If that contract is ever
            // broken, or if code is added between the agent call and the switch in the future,
            // this catch provides a safety net.
            //
            // IMPORTANT: This catch block must NOT delegate to HandleTransientAsync. HandleTransientAsync
            // returns ShouldContinue: true (skip QG validation), but the catch path must return
            // ShouldContinue: false (proceed to QG validation). The asymmetric
            // ConsecutiveTransientRetries treatment (no increment in the catch path) is intentional.
            //
            // NOTE: If ExecuteAgentAndRecordAsync's exception-absorption contract changes, revisit
            // whether ShouldBreak/ShouldContinue semantics here still match TransientWait.
            _logger.Warning(ex, "Pipeline {RunId} retry fix agent call failed", run.RunId);
            run.ChatHistory.Enqueue(new ChatEntry
            {
                Role = ChatRole.System,
                Content = $"Agent error during retry fix: {ex.Message}"
            });
            return new RetryDecision(
                ShouldBreak: false,
                ShouldContinue: false,
                ConsecutiveTransientRetries: consecutiveTransientRetries,
                RetryCountDelta: 0);
        }
    }

    /// <summary>
    /// Handles a <see cref="RetryOutcome.TransientWait"/> iteration. Increments the consecutive
    /// transient counter and either breaks the loop (cap reached) or delays and continues.
    /// Does not consume a retry-budget slot (<c>RetryCountDelta: 0</c>).
    /// </summary>
    private async Task<RetryDecision> HandleTransientAsync(
        PipelineRun run,
        PipelineConfiguration config,
        int consecutiveTransientRetries,
        CancellationToken ct)
    {
        consecutiveTransientRetries++;

        if (consecutiveTransientRetries >= MaxConsecutiveTransientRetries)
        {
            _logger.Warning(
                "Pipeline {RunId} retry {RetryCount}: reached consecutive transient error cap " +
                "({Cap} consecutive transient responses), breaking retry loop",
                run.RunId, run.RetryCount, MaxConsecutiveTransientRetries);
            return new RetryDecision(
                ShouldBreak: true,
                ShouldContinue: false,
                ConsecutiveTransientRetries: consecutiveTransientRetries,
                RetryCountDelta: 0,
                EndedByProviderFailure: true);
        }

        _logger.Warning(
            "Pipeline {RunId} retry {RetryCount}: transient agent result, " +
            "not consuming retry budget, waiting before next attempt " +
            "({Consecutive}/{Cap} consecutive transient retries)",
            run.RunId, run.RetryCount,
            consecutiveTransientRetries, MaxConsecutiveTransientRetries);
        await Task.Delay(config.TransientRetryDelay, ct);
        return new RetryDecision(
            ShouldBreak: false,
            ShouldContinue: true,
            ConsecutiveTransientRetries: consecutiveTransientRetries,
            RetryCountDelta: 0);
    }

    /// <summary>
    /// Handles a <see cref="RetryOutcome.AbortAuth"/> iteration. Breaks the loop immediately.
    /// Does not consume a retry-budget slot (<c>RetryCountDelta: 0</c>), consistent with
    /// <see cref="HandleTransientAsync"/> and <see cref="HandleSessionRestartAsync"/>.
    /// </summary>
    private Task<RetryDecision> HandleAuthAbortAsync(QualityGateContext context, AgentResult agentResult, int consecutiveTransientRetries)
    {
        var run = context.Run;
        // Spec 056 DD14: remembered so the run ends Failed without a draft PR when the provider cannot be used.
        context.AbortCategory = agentResult.ErrorCategory;
        // Key-shaped strings are masked here too: the detail becomes the run's failure text, which leaves the pod (req 9.4).
        context.AbortDetail = agentResult.ProviderFailure?.Detail is { } detail ? SecretPatternRedactor.Redact(detail) : null;
        _logger.Error(
            "Pipeline {RunId} retry {RetryCount}: permanent provider failure (rejected credentials or configuration), aborting retry loop",
            run.RunId, run.RetryCount);
        return Task.FromResult(new RetryDecision(
            ShouldBreak: true,
            ShouldContinue: false,
            ConsecutiveTransientRetries: consecutiveTransientRetries,
            RetryCountDelta: 0,
            EndedByProviderFailure: true));
    }

    /// <summary>
    /// Handles a <see cref="RetryOutcome.RestartSession"/> iteration. Clears
    /// <c>run.CodegenSessionId</c> and continues the loop without running QG validation.
    /// Does not consume a retry-budget slot (<c>RetryCountDelta: 0</c>).
    /// Consecutive empty answers are capped by <see cref="MaxConsecutiveSessionRestarts"/> in <see cref="RunFixRoundAsync"/>.
    /// </summary>
    private Task<RetryDecision> HandleSessionRestartAsync(PipelineRun run, int consecutiveTransientRetries)
    {
        _logger.Warning(
            "Pipeline {RunId} retry {RetryCount}: agent returned empty response (0 tokens), " +
            "clearing session affinity for next attempt",
            run.RunId, run.RetryCount);
        run.CodegenSessionId = null;
        return Task.FromResult(new RetryDecision(
            ShouldBreak: false,
            ShouldContinue: true,
            ConsecutiveTransientRetries: consecutiveTransientRetries,
            RetryCountDelta: 0,
            IsSessionRestart: true));
    }

    /// <summary>
    /// Handles the default <see cref="RetryOutcome.Retry"/> iteration. The fix agent produced
    /// real code changes — proceed to QG validation and consume a retry-budget slot
    /// (<c>RetryCountDelta: 1</c>). Resets the consecutive-transient counter to 0.
    /// </summary>
    private async Task<RetryDecision> HandleDefaultRetryAsync(
        PipelineRun run,
        AgentResult? agentResult,
        IRepositoryProvider repoProvider)
    {
        if (agentResult != null)
            await _prOrchestrator.UpdateFileChangeStatsAsync(run, repoProvider);
        return new RetryDecision(
            ShouldBreak: false,
            ShouldContinue: false,
            ConsecutiveTransientRetries: 0,
            RetryCountDelta: 1);
    }

    /// <summary>
    /// Classifies a single retry-loop agent result into a discrete <see cref="RetryOutcome"/>.
    /// Pure function — no I/O, no side effects.
    /// </summary>
    /// <param name="agentResult">
    /// The result returned by <see cref="AgentPhaseExecutor.ExecuteAgentAndRecordAsync"/>, or
    /// <see langword="null"/> when that method absorbed a non-cancellation exception. A null result
    /// is treated as <see cref="RetryOutcome.TransientWait"/> so the consecutive-transient cap can
    /// fire for exception-surfaced provider failures, not just <see cref="AgentErrorCategory"/>-based ones.
    /// </param>
    internal static RetryOutcome ClassifyRetryOutcome(AgentResult? agentResult)
    {
        // null means ExecuteAgentAndRecordAsync absorbed a non-cancellation exception.
        // Treat as transient so the consecutive counter increments and the cap can fire.
        // NOTE: All absorbed exceptions are classified as transient — this is slightly broad
        // (also catches programming errors like NullReferenceException), but the 10-iteration
        // cap bounds the blast radius and the simplicity outweighs the risk.
        if (agentResult is null)
            return RetryOutcome.TransientWait;

        if (agentResult.ErrorCategory is AgentErrorCategory.ProviderRateLimit
            or AgentErrorCategory.ProviderOverload)
            return RetryOutcome.TransientWait;

        if (ProviderUnavailableException.IsPermanentProviderFailure(agentResult.ErrorCategory))
            return RetryOutcome.AbortAuth;

        // Dead/exhausted session: agent returned successfully but produced nothing.
        if (agentResult is { ExitCode: 0 } &&
            agentResult.Usage?.TotalTokens == 0 &&
            agentResult.OutputLines.Count == 0)
            return RetryOutcome.RestartSession;

        return RetryOutcome.Retry;
    }

    /// <summary>
    /// Logs quality gate results and records the report in the run's history.
    /// </summary>
    private void LogAndRecordReport(QualityGateContext context, QualityGateReport report, string phase)
    {
        var run = context.Run;
        var callbacks = context.Callbacks;

        run.LatestQualityReport = report;
        run.QualityGateHistory.Enqueue(report);
        callbacks.ReportQualityGateResult(report);
        callbacks.EmitOutputLine(PipelineFormatting.FormatQualityGateSummary(report));

        // Brain v2 evidence recording (spec 054, req 4)
        CodingAgent.Pipeline.Brain.BrainEvidenceRecorder.RecordReport(run, run.QualityGateHistory.Count, report);

        _logger.Information("Pipeline {RunId} {Phase}: AllPassed={AllPassed}, Compilation={CompilationPassed}, Tests={TestsPassed}, ExternalCi={ExternalCiResult}",
            run.RunId, phase, report.AllPassed, report.Compilation.Passed, FormatGateLogValue(report.Tests),
            FormatGateLogValue(report.ExternalCi));
    }
}
