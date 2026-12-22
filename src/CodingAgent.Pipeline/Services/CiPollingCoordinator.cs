using System.Diagnostics;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Encapsulates the CI-polling sub-loops extracted from <see cref="QualityGateExecutor"/>:
/// not-started-retry polling, infrastructure-retry polling, and post-PR CI waiting.
/// All methods are pure coordination — no commit/push logic lives here except for
/// empty re-trigger commits inside the retry paths.
/// </summary>
internal sealed class CiPollingCoordinator
{
    private readonly Serilog.ILogger _logger;
    private readonly CiLogWriter _ciLogWriter;

    internal CiPollingCoordinator(
        Serilog.ILogger logger,
        CiLogWriter ciLogWriter)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(ciLogWriter);

        _logger = logger;
        _ciLogWriter = ciLogWriter;
    }

    // ── Public phase methods ───────────────────────────────────────────────────

    /// <summary>
    /// Polls CI and automatically retries on infrastructure failures up to
    /// <see cref="PipelineConfiguration.MaxInfrastructureRetries"/> times.
    /// Returns (ciPassed, finalStatus, ciLogPaths).
    /// The <paramref name="pollCt"/> must already be budget-limited (e.g. linked to an
    /// ExternalCiTimeout CTS) — this method does not create its own timeout.
    /// </summary>
    /// <remarks>
    /// NOTE [WARNING]: The <paramref name="pollCt"/> budget contract is not enforced by any runtime
    /// guard. A caller that passes the raw pipeline token (without an ExternalCiTimeout-linked CTS)
    /// will violate the contract silently — the post-PR path was affected exactly this way before the
    /// fix in PollPostPrCiWithTelemetryAsync. If the method is ever called from a new site, the
    /// contract must be honoured manually. Consider adding a diagnostic assertion or renaming the
    /// parameter to <c>budgetedCt</c> to make the requirement visible at every call site.
    /// </remarks>
    internal async Task<(bool ciPassed, PipelineRunStatus ciStatus, IReadOnlyDictionary<long, string>? ciLogPaths)>
        PollAndHandleInfraRetryAsync(
            QualityGateContext context,
            string? pollSha,
            PipelineConfiguration config,
            IPipelineCallbacks callbacks,
            DateTime? notBefore,
            CancellationToken pollCt)
    {
        var run = context.Run;

        var ciStatus = await PollCiWithNotStartedRetryAsync(context, pollSha, config, callbacks, notBefore, pollCt);
        var ciPassed = ciStatus.State == PipelineRunState.Passed;
        IReadOnlyDictionary<long, string>? ciLogPaths = null;

        if (ciStatus.State is PipelineRunState.ConflictRestart or PipelineRunState.PrMerged or PipelineRunState.PrClosed)
            return (false, ciStatus, null);

        (ciPassed, ciStatus) = await HandleBranchMovedRetryLoopAsync(
            context, ciStatus, ciPassed, pollSha, config, callbacks, pollCt);

        if (ciStatus.State is PipelineRunState.ConflictRestart or PipelineRunState.PrMerged or PipelineRunState.PrClosed)
            return (false, ciStatus, null);

        if (!ciPassed && run.WorkspacePath != null)
            ciLogPaths = _ciLogWriter.WriteJobLogs(ciStatus, run.WorkspacePath, run.RunId);

        if (!ciPassed)
        {
            var classification = CiFailureClassifier.Classify(ciStatus);
            while (!ciPassed
                   && classification == CiFailureClassifier.CiFailureCategory.Infrastructure
                   && run.InfrastructureRetryCount < config.MaxInfrastructureRetries)
            {
                (ciPassed, ciStatus, ciLogPaths) = await ExecuteInfraRetryAsync(
                    context, config, callbacks, pollCt);

                if (!ciPassed)
                    classification = CiFailureClassifier.Classify(ciStatus);
            }

            if (!ciPassed)
                BrainEvidenceRecorder.RecordCiFailure(run, ciStatus, classification);
        }

        return (ciPassed, ciStatus, ciLogPaths);
    }

    // ── Backward-compatible overload for pre-PR callers (no notBefore filter) ─

    /// <summary>
    /// Backward-compatible overload used by the pre-PR CI polling path
    /// (<see cref="QualityGateExecutor.AppendExternalCiIfNeededAsync"/>). Does not apply a
    /// <c>notBefore</c> filter because the push-event CI is the intended target on that path.
    /// </summary>
    internal Task<(bool ciPassed, PipelineRunStatus ciStatus, IReadOnlyDictionary<long, string>? ciLogPaths)>
        PollAndHandleInfraRetryAsync(
            QualityGateContext context,
            string? pollSha,
            PipelineConfiguration config,
            IPipelineCallbacks callbacks,
            CancellationToken pollCt)
        => PollAndHandleInfraRetryAsync(context, pollSha, config, callbacks, notBefore: null, pollCt);

    /// <summary>
    /// Polls CI with automatic retry when CI never starts (GitHub Actions sometimes doesn't trigger).
    /// First waits up to <see cref="PipelineConfiguration.CiNotStartedTimeout"/> for any runs to appear.
    /// If no runs appear, performs a branch-wide CI check (SHA=null) to detect runs that already passed
    /// on a prior commit — if found, returns immediately without creating a re-trigger commit.
    /// Otherwise creates an empty commit and re-pushes to trigger CI, repeating up to
    /// <see cref="PipelineConfiguration.CiNotStartedMaxRetries"/> times.
    /// Before each empty-commit push (and before the exhaustion failure), checks PR mergeability.
    /// If <see cref="PrMergeabilityStatus.Conflicted"/>, returns <see cref="PipelineRunState.ConflictRestart"/>
    /// immediately without pushing any commit.
    /// When retries are exhausted, sets <see cref="PipelineRun.FailureReason"/> and returns a
    /// deterministic <see cref="PipelineRunState.Failed"/> status without blocking on a full timeout.
    /// </summary>
    /// <param name="notBefore">
    /// When set, only CI runs whose <see cref="PipelineRunStatus.StartedAt"/> is after this timestamp
    /// are accepted as satisfying the "CI appeared" check. Used on the post-PR CI path to ignore
    /// push-event CI runs that completed before the PR mark-ready event was sent. When
    /// <see langword="null"/>, all runs are accepted (pre-PR polling behavior is unchanged).
    /// </param>
    internal async Task<PipelineRunStatus> PollCiWithNotStartedRetryAsync(
        QualityGateContext context,
        string? pollSha,
        PipelineConfiguration config,
        IPipelineCallbacks callbacks,
        DateTime? notBefore,
        CancellationToken ct)
    {
        var run = context.Run;
        var maxRetries = config.CiNotStartedMaxRetries;
        var pipelineProvider = context.PipelineProvider
            ?? throw new InvalidOperationException("PipelineProvider must not be null when entering CI polling");

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var runResult = await TryCompleteCiOnCurrentShaAsync(
                pipelineProvider, run, pollSha, config, notBefore, ct);
            if (runResult is not null)
                return runResult;

            var conflictResult = await CheckForMergeConflictAsync(context, callbacks, ct);
            if (conflictResult is not null)
                return conflictResult;

            var prStateResult = await CheckPullRequestStillOpenAsync(context, callbacks, ct);
            if (prStateResult is not null)
                return prStateResult;

            if (attempt >= maxRetries)
            {
                return BuildNotStartedFailureStatus(run, maxRetries, callbacks);
            }

            _logger.Warning(
                "Pipeline {RunId} CI never started (attempt {Attempt}/{MaxRetries}, waited {Timeout}). Re-pushing to trigger.",
                run.RunId, attempt + 1, maxRetries, config.CiNotStartedTimeout);
            callbacks.EmitOutputLine(
                $"⚠️ CI never started (attempt {attempt + 1}/{maxRetries}) — re-pushing to trigger GitHub Actions...");

            var guardResult = await TryDetectAlreadyRunningCiAsync(
                pipelineProvider, run, pollSha, config, callbacks, notBefore, ct);
            if (guardResult is not null)
                return guardResult;

            await context.RepoProvider.CommitAllAsync(
                run.WorkspacePath!,
                $"chore: re-trigger CI (not started, attempt {attempt + 1})",
                config.BlacklistedPaths, allowEmpty: true, ct,
                config.PipelineInjectedPaths);
            await context.RepoProvider.PushBranchAsync(run.WorkspacePath!, run.BranchName!, forcePush: true, ct);

            // Report CI re-trigger event to the API (server-side metric, issue #2979).
            context.ReportPipelineRunEvent?.Invoke(new PipelineRunEventReport
            {
                Kind = PipelineRunEventKind.CiNotStartedRetrigger
            });

            pollSha = await TryReadHeadShaAsync(context, "could not read HEAD after re-push", ct);
        }

        // Should not reach here — the attempt >= maxRetries branch always returns.
        return new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = Array.Empty<PipelineJobResult>() };
    }

    // ── Backward-compatible overload for pre-PR callers (no notBefore filter) ─

    /// <summary>
    /// Backward-compatible overload used by <see cref="HandleBranchMovedRetryLoopAsync"/> and
    /// other pre-PR callers. Does not apply a <c>notBefore</c> filter.
    /// </summary>
    internal Task<PipelineRunStatus> PollCiWithNotStartedRetryAsync(
        QualityGateContext context,
        string? pollSha,
        PipelineConfiguration config,
        IPipelineCallbacks callbacks,
        CancellationToken ct)
        => PollCiWithNotStartedRetryAsync(context, pollSha, config, callbacks, notBefore: null, ct);

    /// <summary>
    /// Polls external CI after the PR has been promoted to ready-for-review. This validates
    /// CI workflows that only trigger on <c>pull_request</c> events (not on branch pushes),
    /// which would not have been caught by the pre-PR CI pass if that pass exited early via
    /// the <c>skipCiIfNoChanges</c> path.
    /// </summary>
    /// <param name="context">Quality gate context.</param>
    /// <param name="report">Current quality gate report (compilation + tests).</param>
    /// <param name="notBefore">
    /// When set, only CI runs that started AFTER this timestamp are accepted as satisfying the
    /// post-PR CI check. This prevents an already-completed push-event CI run (which finished
    /// before mark-ready fired) from masking a later-starting pull_request-event CI failure.
    /// Captured in <see cref="QualityGateExecutor"/> just before <c>FinalizePullRequest</c> is called.
    /// Pass <see langword="null"/> to disable filtering (preserves pre-#3114 behavior for non-post-PR callers).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<QualityGateReport> WaitForPostPrCiAsync(
        QualityGateContext context,
        QualityGateReport report,
        DateTime? notBefore,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        var callbacks = context.Callbacks;

        if (context.PipelineProvider is null || string.IsNullOrEmpty(run.BranchName))
            return report;

        _logger.Information("Pipeline {RunId} waiting for post-PR CI on branch {BranchName}", run.RunId, run.BranchName);
        callbacks.EmitOutputLine("⏳ Waiting for post-PR CI...");

        var commitSha = await TryReadHeadShaAsync(context, "could not read HEAD SHA for post-PR CI wait", ct);

        var priorInfraRetryCount = run.InfrastructureRetryCount;
        run.InfrastructureRetryCount = 0;

        var waitSw = Stopwatch.StartNew();
        using var ciSpan = PipelineTelemetry.ActivitySource.StartActivity("WaitForCi");
        ciSpan?.SetTag("pipeline.run_id", run.RunId);
        ciSpan?.SetTag("pipeline.run_type", run.RunType.ToString());
        ciSpan?.SetTag("pipeline.ci_path", "post_pr");
        GateResult ciGate;
        try
        {
            // Grace period: give ready_for_review-triggered workflows time to register before the
            // first poll. Without this delay, WaitForCiRunsToAppearAsync would immediately find and
            // accept the already-completed push-event CI (now accepted because exact-SHA queries no
            // longer apply notBefore), and return before any newly triggered run appears. After the
            // delay, WaitForCompletionAsync aggregates all runs on the SHA so it waits for both.
            if (commitSha is not null && notBefore is not null)
            {
                _logger.Information(
                    "Pipeline {RunId} post-PR CI: polling head {CommitSha} including runs that started before mark-ready",
                    run.RunId, commitSha);
                await Task.Delay(config.ExternalCiPollInterval, ct);
            }

            ciGate = await PollPostPrCiWithTelemetryAsync(
                context, commitSha, config, callbacks, priorInfraRetryCount, notBefore, ct);
            // Set final status tags after successful poll (infra count before restoration).
            ciSpan?.SetTag("pipeline.ci_infra_retries", run.InfrastructureRetryCount);
            ciSpan?.SetTag("pipeline.ci_status", ciGate.Passed ? "passed" : "failed");
        }
        catch
        {
            ciSpan?.SetTag("pipeline.ci_infra_retries", run.InfrastructureRetryCount);
            ciSpan?.SetTag("pipeline.ci_status", "error");
            throw;
        }
        finally
        {
            waitSw.Stop();
        }

        return new QualityGateReport
        {
            Compilation = report.Compilation,
            Tests = report.Tests,
            ExternalCi = ciGate
        };
    }

    // ── Internal read-head helper (also used by QualityGateExecutor shells) ──

    /// <summary>
    /// Best-effort read of the HEAD commit SHA for the current run's workspace.
    /// Returns <see langword="null"/> and logs at Debug level when the read fails for any
    /// non-cancellation reason. Callers use the result as an optional SHA hint for CI polling;
    /// a null value causes CI polling to fall back to branch-only filtering.
    /// </summary>
    internal async Task<string?> TryReadHeadShaAsync(
        QualityGateContext context, string purpose, CancellationToken ct)
    {
        try
        {
            return await context.RepoProvider.GetHeadCommitShaAsync(context.Run.WorkspacePath!, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Pipeline {RunId} {Purpose}", context.Run.RunId, purpose);
            return null;
        }
    }

    // ── Static gate-result builders ───────────────────────────────────────────

    /// <summary>
    /// Builds a <see cref="GateResult"/> for an external CI poll result and emits a UI status line.
    /// Used by both <see cref="QualityGateExecutor.AppendExternalCiIfNeededAsync"/> and
    /// <see cref="WaitForPostPrCiAsync"/>.
    /// </summary>
    internal static GateResult BuildCiGateResult(
        bool ciPassed,
        PipelineRunStatus ciStatus,
        IReadOnlyDictionary<long, string>? ciLogPaths,
        string detailsPrefix,
        string uiPrefix,
        IPipelineCallbacks callbacks)
    {
        var details = ciPassed
            ? $"{detailsPrefix} passed. {ciStatus.Jobs.Count} job(s) completed."
            : QualityGateValidator.BuildCiFailureDetails(ciStatus, ciLogPaths);

        // GateName is intentionally "External CI" for all call sites.
        var gate = new GateResult
        {
            GateName = ExternalCiGateName,
            Passed = ciPassed,
            Details = details,
            FromCompletedCiRun = ciPassed ? null : true
        };

        callbacks.EmitOutputLine(ciPassed
            ? $"✅ {uiPrefix} passed ({ciStatus.Jobs.Count} jobs)"
            : $"❌ {uiPrefix} failed: {details}");

        return gate;
    }

    /// <summary>
    /// Applies the conflict-restart run mutations and returns a corresponding <see cref="GateResult"/>.
    /// Sets <see cref="PipelineRun.FinalLabel"/> = <c>agent:next</c>,
    /// <see cref="PipelineRun.FailureReason"/>, <see cref="PipelineRun.CurrentStep"/> =
    /// <see cref="PipelineStep.ConflictRestart"/>, emits a UI output line, transitions the
    /// pipeline step, and calls <see cref="PipelineRun.MarkCompleted"/>.
    /// Used by both the pre-PR path (<c>QualityGateExecutor.BuildConflictRestartReport</c>) and
    /// the post-PR path (<see cref="PollPostPrCiWithTelemetryAsync"/>).
    /// </summary>
    internal static GateResult ApplyConflictRestartToRun(PipelineRun run, IPipelineCallbacks callbacks)
    {
        run.FinalLabel = AgentLabels.Next;
        run.FailureReason = "PR conflicted with main — restarting pipeline";
        run.CurrentStep = PipelineStep.ConflictRestart;
        callbacks.EmitOutputLine("🔄 PR conflicted with main — re-queuing as agent:next for rework...");
        callbacks.TransitionTo(PipelineStep.ConflictRestart);
        run.MarkCompleted();
        return new GateResult
        {
            GateName = ExternalCiGateName,
            Passed = false,
            Details = "Conflict restart — PR conflicted with main; re-dispatched as agent:next"
        };
    }

    /// <summary>
    /// Builds a <see cref="GateResult"/> for the post-PR CI poll result, propagating
    /// <see cref="PipelineRunStatus.IsInfrastructureFailure"/> when set so that
    /// <c>RunRetryLoopAsync</c> can short-circuit LLM invocation on infrastructure failures.
    /// Mirrors the identical propagation block in
    /// <c>QualityGateExecutor.AppendExternalCiIfNeededAsync</c> for the pre-PR path.
    /// </summary>
    private static GateResult BuildCiGateResultWithInfraFlag(
        bool ciPassed,
        PipelineRunStatus ciStatus,
        IReadOnlyDictionary<long, string>? ciLogPaths,
        IPipelineCallbacks callbacks)
    {
        var gate = BuildCiGateResult(ciPassed, ciStatus, ciLogPaths, PostPrCiPrefix, PostPrCiPrefix, callbacks);
        if (!ciStatus.IsInfrastructureFailure)
            return gate;

        // GateResult is a sealed class — copy all fields and set the flag.
        return new GateResult
        {
            GateName = gate.GateName,
            Passed = gate.Passed,
            Details = gate.Details,
            TestsFailed = gate.TestsFailed,
            TestsPassed = gate.TestsPassed,
            TestsSkipped = gate.TestsSkipped,
            IsInfrastructureFailure = true
        };
    }

    /// <summary>
    /// Builds a <see cref="GateResult"/> for an external CI timeout.
    /// </summary>
    internal static GateResult BuildCiTimeoutGateResult(TimeSpan timeout, string prefix) =>
        new GateResult
        {
            GateName = ExternalCiGateName,
            Passed = false,
            Details = $"{prefix} timed out after {timeout}"
        };

    /// <summary>
    /// Builds a <see cref="GateResult"/> for an unexpected external CI exception.
    /// </summary>
    internal static GateResult BuildCiErrorGateResult(string prefix, string message) =>
        new GateResult
        {
            GateName = ExternalCiGateName,
            Passed = false,
            Details = $"{prefix} error: {message}"
        };

    /// <summary>
    /// Builds the <see cref="GateResult"/> for a push refused because someone else pushed to the branch. It counts as an
    /// infrastructure failure, so the retry loop starts no fix agent: a code change cannot resolve it.
    /// </summary>
    internal static GateResult BuildPushRefusedGateResult(string prefix, string message) =>
        new GateResult
        {
            GateName = ExternalCiGateName,
            Passed = false,
            Details = $"{prefix} error: {message}",
            IsInfrastructureFailure = true
        };

    // ── Private helpers: PollCiWithNotStartedRetryAsync decomposition ─────────

    /// <summary>
    /// Waits for CI runs to appear on the current SHA and, if they appear,
    /// waits for completion. Returns the final status, or null if no runs appeared
    /// within <see cref="PipelineConfiguration.CiNotStartedTimeout"/>.
    /// </summary>
    private async Task<PipelineRunStatus?> TryCompleteCiOnCurrentShaAsync(
        IPipelineProvider pipelineProvider,
        PipelineRun run,
        string? pollSha,
        PipelineConfiguration config,
        DateTime? notBefore,
        CancellationToken ct)
    {
        var appeared = await WaitForCiRunsToAppearAsync(
            pipelineProvider, run.BranchName!, pollSha,
            config.CiNotStartedTimeout, config.ExternalCiPollInterval, pollSha is null ? notBefore : null, ct);

        if (!appeared)
            return null;

        return await pipelineProvider.WaitForCompletionAsync(
            run.BranchName!, pollSha, config.ExternalCiTimeout, ct);
    }

    /// <summary>
    /// Performs the last-check-before-re-push guard and the branch-wide running/passed
    /// detection. Returns a terminal status when one of these conditions fires, or null
    /// when the caller should proceed to creating an empty re-trigger commit.
    /// </summary>
    private async Task<PipelineRunStatus?> TryDetectAlreadyRunningCiAsync(
        IPipelineProvider pipelineProvider,
        PipelineRun run,
        string? pollSha,
        PipelineConfiguration config,
        IPipelineCallbacks callbacks,
        DateTime? notBefore,
        CancellationToken ct)
    {
        // Final SHA-specific check before re-pushing — avoid racing with GitHub's delayed trigger.
        // On the post-PR CI path (notBefore set, pollSha non-null), the exact-SHA query guarantees
        // we are looking at the right commit, so notBefore is not needed here. A push-event CI run
        // that started before mark-ready on this exact SHA is a valid run to accept — the fix for
        // issue #3912. Branch-wide queries (pollSha null) still apply notBefore to prevent accepting
        // a prior SHA's result.
        var lastCheck = await pipelineProvider.GetRunStatusAsync(run.BranchName!, pollSha, ct);
        if ((lastCheck.State != PipelineRunState.Pending || lastCheck.Jobs.Count > 0)
            && SatisfiesNotBefore(lastCheck.StartedAt, pollSha is null ? notBefore : null))
        {
            _logger.Information("Pipeline {RunId} CI appeared just before re-push (race avoided), proceeding to full wait", run.RunId);
            return await pipelineProvider.WaitForCompletionAsync(
                run.BranchName!, pollSha, config.ExternalCiTimeout, ct);
        }

        // Branch-wide check: detect if CI is already running or passed on a prior SHA of this branch.
        var branchStatus = await pipelineProvider.GetRunStatusAsync(run.BranchName!, commitSha: null, ct);
        if (branchStatus?.State == PipelineRunState.Passed
            && SatisfiesNotBefore(branchStatus.StartedAt, notBefore))
        {
            _logger.Information(
                "Pipeline {RunId} CI already passed on a prior SHA on branch {Branch} — skipping re-trigger",
                run.RunId, run.BranchName);
            callbacks.EmitOutputLine("✅ CI already passed on this branch — skipping re-trigger");
            return branchStatus;
        }

        // NOTE [WARNING] (Correctness #3114): The Running arm applies the same SatisfiesNotBefore guard
        // as the Passed arm above. Without this guard, a push-event CI run started before prReadyAt that
        // is still Running when TryDetectAlreadyRunningCiAsync fires would be waited on unconditionally,
        // and its eventual (potentially Passed) outcome would satisfy the post-PR CI gate — masking a
        // later-starting pull_request-event CI failure. The guard below ensures consistency: both Passed
        // and Running pre-mark-ready runs are rejected on the post-PR path.
        if (branchStatus?.State == PipelineRunState.Running
            && SatisfiesNotBefore(branchStatus.StartedAt, notBefore))
        {
            _logger.Information(
                "Pipeline {RunId} CI already running on branch {Branch} — waiting for completion instead of re-triggering",
                run.RunId, run.BranchName);
            callbacks.EmitOutputLine("⏳ CI already running on this branch — waiting for completion...");
            return await pipelineProvider.WaitForCompletionAsync(
                run.BranchName!, commitSha: null, config.ExternalCiTimeout, ct);
        }

        return null;
    }

    /// <summary>
    /// Builds a deterministic CI-never-started failure status, sets
    /// <see cref="PipelineRun.FailureReason"/> and <see cref="PipelineRun.FailureCategory"/>,
    /// and emits a UI error line. The returned status carries
    /// <see cref="PipelineRunStatus.IsInfrastructureFailure"/> = <c>true</c> so that the
    /// quality-gate retry loop does not invoke the LLM fix agent — this is an infrastructure
    /// problem (CI never triggered), not a code-level failure.
    /// </summary>
    private PipelineRunStatus BuildNotStartedFailureStatus(
        PipelineRun run, int maxRetries, IPipelineCallbacks callbacks)
    {
        var msg = $"CI never started after {maxRetries} retries";
        run.FailureReason = msg;
        run.FailureCategory = FailureReason.InfrastructureFailure;
        _logger.Error("Pipeline {RunId} {Message} — failing run (InfrastructureFailure)", run.RunId, msg);
        callbacks.EmitOutputLine($"❌ {msg} — treating as infrastructure failure (no code fix needed)");
        return new PipelineRunStatus
        {
            State = PipelineRunState.Failed,
            Jobs = Array.Empty<PipelineJobResult>(),
            IsInfrastructureFailure = true
        };
    }

    // ── Private helpers: PollAndHandleInfraRetryAsync decomposition ───────────

    /// <summary>
    /// Runs the branch-moved cancellation retry loop: when CI is Cancelled and the branch HEAD
    /// has moved to a new commit, re-enters CI polling on the new HEAD SHA.
    /// Returns updated (ciPassed, ciStatus).
    /// </summary>
    private async Task<(bool ciPassed, PipelineRunStatus ciStatus)> HandleBranchMovedRetryLoopAsync(
        QualityGateContext context,
        PipelineRunStatus ciStatus,
        bool ciPassed,
        string? initialPollSha,
        PipelineConfiguration config,
        IPipelineCallbacks callbacks,
        CancellationToken pollCt)
    {
        var run = context.Run;
        var branchMovedRetries = 0;
        var lastPolledSha = initialPollSha;

        // NOTE [WARNING]: The two exit conditions from this loop are handled identically:
        // (a) HEAD unchanged → genuine pre-emption, infra-retry path correct.
        // (b) branchMovedRetries >= CiCancelledMoveMaxRetries → retries exhausted.
        // Consider adding an explicit log/comment when exiting due to exhausted retries.
        while (ciStatus.State == PipelineRunState.Cancelled
               && run.WorkspacePath != null
               && branchMovedRetries < config.CiCancelledMoveMaxRetries)
        {
            var currentHead = await TryReadHeadShaAsync(context, "could not read HEAD after Cancelled", pollCt);

            if (currentHead == null || currentHead == lastPolledSha)
                break;

            branchMovedRetries++;
            _logger.Information(
                "Pipeline {RunId} CI cancelled because branch moved ({OldSha} → {NewSha}), re-polling on new HEAD (attempt {N}/{Max})",
                run.RunId, lastPolledSha, currentHead, branchMovedRetries, config.CiCancelledMoveMaxRetries);
            callbacks.EmitOutputLine(
                $"⏳ CI superseded by new commit on branch — re-polling on updated HEAD (attempt {branchMovedRetries}/{config.CiCancelledMoveMaxRetries})...");

            lastPolledSha = currentHead;
            ciStatus = await PollCiWithNotStartedRetryAsync(context, currentHead, config, callbacks, pollCt);

            if (ciStatus.State is PipelineRunState.ConflictRestart or PipelineRunState.PrMerged or PipelineRunState.PrClosed)
                return (false, ciStatus);

            ciPassed = ciStatus.State == PipelineRunState.Passed;
        }

        return (ciPassed, ciStatus);
    }

    // ── Private helpers: ExecuteInfraRetryAsync ───────────────────────────────

    /// <summary>
    /// Performs one infrastructure-failure retry: increments the counter, logs, creates an empty
    /// commit, re-pushes, and polls CI again. Returns (ciPassed, newStatus, ciLogPaths).
    /// The <paramref name="ct"/> must be the timeout-budgeted token from
    /// <see cref="PollAndHandleInfraRetryAsync"/>.
    /// </summary>
    private async Task<(bool ciPassed, PipelineRunStatus ciStatus, IReadOnlyDictionary<long, string>? ciLogPaths)>
        ExecuteInfraRetryAsync(
            QualityGateContext context,
            PipelineConfiguration config,
            IPipelineCallbacks callbacks,
            CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var run = context.Run;
        run.InfrastructureRetryCount++;
        _logger.Warning("Pipeline {RunId} CI infrastructure failure detected, auto-retrying ({Attempt}/{Max})",
            run.RunId, run.InfrastructureRetryCount, config.MaxInfrastructureRetries);
        callbacks.EmitOutputLine($"⚠️ CI infrastructure failure — auto-retrying ({run.InfrastructureRetryCount}/{config.MaxInfrastructureRetries})...");

        await PushInfraRetryCommitAsync(context, config, run, ct);

        var retrySha = await TryReadHeadShaAsync(context, "could not read HEAD commit SHA for infra retry", ct);

        callbacks.EmitOutputLine("⏳ Waiting for external CI (infrastructure retry)...");
        var ciStatus = await PollCiWithNotStartedRetryAsync(context, retrySha, config, callbacks, ct);
        var ciPassed = ciStatus.State == PipelineRunState.Passed;

        IReadOnlyDictionary<long, string>? ciLogPaths = (!ciPassed && run.WorkspacePath != null)
            ? _ciLogWriter.WriteJobLogs(ciStatus, run.WorkspacePath, run.RunId)
            : null;

        return (ciPassed, ciStatus, ciLogPaths);
    }

    /// <summary>
    /// Creates an empty commit and pushes it to re-trigger CI after an infrastructure failure.
    /// Extracted from <see cref="ExecuteInfraRetryAsync"/> to keep that method under 60 lines.
    /// </summary>
    private static async Task PushInfraRetryCommitAsync(
        QualityGateContext context,
        PipelineConfiguration config,
        PipelineRun run,
        CancellationToken ct)
    {
        // NOTE [WARNING] (#2359): The empty-commit push below precedes PollCiWithNotStartedRetryAsync,
        // which means if PollCiWithNotStartedRetryAsync detects a Conflicted PR on the infra-retry path,
        // one unnecessary empty commit has already been sent to the conflicted branch. The ConflictRestart
        // status still propagates correctly, but consider calling CheckForMergeConflictAsync before the
        // CommitAllAsync/PushBranchAsync below, mirroring the primary path.
        await context.RepoProvider.CommitAllAsync(run.WorkspacePath!,
            $"chore: re-trigger CI after infrastructure failure ({run.InfrastructureRetryCount})",
            config.BlacklistedPaths, allowEmpty: true, ct,
            config.PipelineInjectedPaths);
        await context.RepoProvider.PushBranchAsync(run.WorkspacePath!, run.BranchName!, forcePush: true, ct);
    }

    // ── Private helpers: WaitForPostPrCiAsync decomposition ──────────────────

    /// <summary>
    /// Runs the actual CI poll for post-PR CI, recording post-PR CI duration, handling
    /// the InfrastructureRetryCount restore, and mapping exceptions to gate results.
    /// Extracted to keep <see cref="WaitForPostPrCiAsync"/> under 60 lines.
    /// The inner finally restores InfrastructureRetryCount; the outer finally in
    /// WaitForPostPrCiAsync records step telemetry (guarded by !ct.IsCancellationRequested).
    /// </summary>
    private async Task<GateResult> PollPostPrCiWithTelemetryAsync(
        QualityGateContext context,
        string? commitSha,
        PipelineConfiguration config,
        IPipelineCallbacks callbacks,
        int priorInfraRetryCount,
        DateTime? notBefore,
        CancellationToken ct)
    {
        var run = context.Run;
        GateResult ciGate;
        try
        {
            var ciPollStopwatch = Stopwatch.StartNew();
            // Apply the same single-window ExternalCiTimeout budget as the pre-PR path
            // (RunExternalCiPollAsync in QualityGateExecutor.ExternalCi.cs). Without this,
            // PollAndHandleInfraRetryAsync would receive the raw pipeline token (no timeout),
            // allowing post-PR CI to block indefinitely when CI hangs or infra-retry loops
            // run repeatedly. The linked token fires after ExternalCiTimeout, and the
            // OperationCanceledException handler below (filtered to non-pipeline cancellation)
            // then produces the "Post-PR CI timed out after X" gate result.
            using var timeoutCts = new CancellationTokenSource(config.ExternalCiTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var poll = await PollWithInfraRetryAsync(context, commitSha, config, callbacks, notBefore, linkedCts.Token);
            var pollResult = poll.Result;

            if (pollResult is null && poll.LocalRetry > 0)
            {
                // Re-poll attempts exhausted: classify as infrastructure failure so the
                // retry loop short-circuit in RunRetryLoopAsync skips the LLM invocation.
                ciGate = BuildInfraPollFailureGate(poll.LastException);
            }
            else if (pollResult is null)
            {
                // MaxInfrastructureRetries = 0: no retries configured — re-throw so the outer
                // catch (Exception ex) handles this with the original pre-fix behaviour.
                throw poll.LastException!;
            }
            else
            {
                var (ciPassed, ciStatus, ciLogPaths) = pollResult.Value;

                // Report CI wait duration server-side (issue #2979): replaces the agent-side
                // _metrics.PostPrCiDuration recording so the histogram is recorded in the API.
                context.ReportPipelineRunEvent?.Invoke(new PipelineRunEventReport
                {
                    Kind = PipelineRunEventKind.CiWait,
                    DurationSeconds = ciPollStopwatch.Elapsed.TotalSeconds,
                    Stage = PipelineTelemetry.CiWaitStages.PostPr,
                    Result = ciPassed ? "pass" : "fail"
                });

                ciGate = ciStatus.State == PipelineRunState.ConflictRestart
                    ? ApplyConflictRestartToRun(run, callbacks)
                    : BuildCiGateResultWithInfraFlag(ciPassed, ciStatus, ciLogPaths, callbacks);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            BrainEvidenceRecorder.RecordCiTimeout(run);
            ciGate = BuildCiTimeoutGateResult(config.ExternalCiTimeout, PostPrCiPrefix);
            callbacks.EmitOutputLine($"❌ {PostPrCiPrefix} timed out after {config.ExternalCiTimeout}");
        }
        catch (OperationCanceledException) { throw; }
        catch (BranchPushRefusedException ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} post-PR CI push refused: someone else pushed to the branch", run.RunId);
            callbacks.EmitOutputLine($"⛔ {ex.Message}");
            ciGate = BuildPushRefusedGateResult(PostPrCiPrefix, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} post-PR CI check failed, treating as gate failure", run.RunId);
            BrainEvidenceRecorder.RecordCiStatusError(run, PostPrCiPrefix, ex.Message);
            ciGate = BuildCiErrorGateResult(PostPrCiPrefix, ex.Message);
        }
        finally
        {
            // Restore the accumulated count so the run summary reflects total infra retries
            // across both pre-PR and post-PR CI polls.
            // NOTE [WARNING]: This inner finally is intentionally distinct from the outer finally
            // in WaitForPostPrCiAsync (which records step telemetry). The two-layer nesting must
            // be preserved: the outer finally must not assume InfrastructureRetryCount has already
            // been restored when it records metrics, because the inner finally runs first (closest
            // to the throw site). Removing or merging these finally blocks would break the invariant
            // that telemetry is recorded with the correct count. See review finding from DotNetSpecialist.
            run.InfrastructureRetryCount += priorInfraRetryCount;
        }

        return ciGate;
    }

    private sealed record CiPollOutcome(
        (bool ciPassed, PipelineRunStatus ciStatus, IReadOnlyDictionary<long, string>? ciLogPaths)? Result,
        int LocalRetry,
        Exception? LastException);

    /// <summary>
    /// Polls post-PR CI, retrying transient provider failures up to
    /// <see cref="PipelineConfiguration.MaxInfrastructureRetries"/>. Each retry increments
    /// <see cref="PipelineRun.InfrastructureRetryCount"/>; the caller restores the prior count in
    /// its finally. OperationCanceledException propagates unconditionally so the ExternalCiTimeout
    /// and pipeline cancellation are not swallowed.
    /// </summary>
    private async Task<CiPollOutcome> PollWithInfraRetryAsync(
        QualityGateContext context,
        string? commitSha,
        PipelineConfiguration config,
        IPipelineCallbacks callbacks,
        DateTime? notBefore,
        CancellationToken linkedToken)
    {
        var run = context.Run;
        (bool ciPassed, PipelineRunStatus ciStatus, IReadOnlyDictionary<long, string>? ciLogPaths)? pollResult = null;
        var localRetry = 0;
        Exception? lastEx = null;
        while (true)
        {
            try
            {
                pollResult = await PollAndHandleInfraRetryAsync(
                    context, commitSha, config, callbacks, notBefore, linkedToken);
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (BranchPushRefusedException) { throw; }
            catch (Exception ex)
            {
                lastEx = ex;
                if (localRetry >= config.MaxInfrastructureRetries)
                    break; // exhausted — produce infra-failure gate below
                localRetry++;
                run.InfrastructureRetryCount++;
                _logger.Warning(ex,
                    "Pipeline {RunId} could not read the CI status ({Error}), polling again ({Attempt}/{Max})",
                    run.RunId, ex.Message, localRetry, config.MaxInfrastructureRetries);
                callbacks.EmitOutputLine(
                    $"⚠️ Could not read the CI status — polling again ({localRetry}/{config.MaxInfrastructureRetries})...");
                await Task.Delay(config.ExternalCiPollInterval, linkedToken);
            }
        }

        return new CiPollOutcome(pollResult, localRetry, lastEx);
    }

    private static GateResult BuildInfraPollFailureGate(Exception? lastEx)
    {
        var errorGate = BuildCiErrorGateResult(
            PostPrCiPrefix, "CI status unavailable — " + lastEx!.Message);
        return new GateResult
        {
            GateName = errorGate.GateName,
            Passed = errorGate.Passed,
            Details = errorGate.Details,
            IsInfrastructureFailure = true
        };
    }

    // ── Private helper: CheckForMergeConflictAsync ────────────────────────────

    /// <summary>
    /// Resolves the pull request number for the current run, preferring
    /// <see cref="PipelineRun.PullRequestNumber"/> (string) and falling back to
    /// <see cref="PipelineRun.LinkedPullRequest"/>.<c>Number</c> (int).
    /// Returns <c>null</c> if neither is available or parseable.
    /// </summary>
    private static int? ResolvePullRequestNumber(PipelineRun run)
    {
        var raw = run.PullRequestNumber ?? run.LinkedPullRequest?.Number.ToString();
        return raw is not null && int.TryParse(raw, out var n) ? n : null;
    }

    /// <summary>
    /// Checks whether the PR associated with the current run is still open.
    /// Returns a <see cref="PipelineRunStatus"/> with <see cref="PipelineRunState.PrMerged"/>
    /// or <see cref="PipelineRunState.PrClosed"/> if the PR is no longer open, or <c>null</c>
    /// if the PR is open or the check fails (fail-open).
    /// </summary>
    private async Task<PipelineRunStatus?> CheckPullRequestStillOpenAsync(
        QualityGateContext context,
        IPipelineCallbacks callbacks,
        CancellationToken ct)
    {
        var run = context.Run;
        var prNum = ResolvePullRequestNumber(run);
        if (prNum is null)
            return null;  // No PR number resolvable — fail open

        PullRequestState state;
        try
        {
            state = await context.RepoProvider.GetPullRequestStateAsync(prNum.Value, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Pipeline {RunId} PR state check failed for PR #{PrNum} — falling through", run.RunId, prNum);
            return null;  // Fail open on any error
        }

        return state switch
        {
            PullRequestState.Merged => BuildPrMergedStatus(run, prNum.Value, callbacks),
            PullRequestState.Closed => BuildPrClosedStatus(run, prNum.Value, callbacks),
            _ => null   // Open or unknown — keep polling
        };
    }

    /// <summary>
    /// Builds a terminal <see cref="PipelineRunStatus"/> for a run whose PR was merged.
    /// Marks the run completed and transitions to <see cref="PipelineStep.PrMerged"/>.
    /// </summary>
    private PipelineRunStatus BuildPrMergedStatus(PipelineRun run, int prNum, IPipelineCallbacks callbacks)
    {
        run.FinalLabel = null;    // Run succeeds — no error label
        run.FailureReason = null;
        run.MarkCompleted();
        run.CurrentStep = PipelineStep.PrMerged;
        callbacks.EmitOutputLine($"✅ PR #{prNum} was merged — nothing left to do");
        callbacks.TransitionTo(PipelineStep.PrMerged);
        _logger.Information("Pipeline {RunId} PR #{PrNum} was merged — terminating run as Succeeded", run.RunId, prNum);
        return new PipelineRunStatus { State = PipelineRunState.PrMerged, Jobs = Array.Empty<PipelineJobResult>() };
    }

    /// <summary>
    /// Builds a terminal <see cref="PipelineRunStatus"/> for a run whose PR was closed without merging.
    /// Marks the run completed and transitions to <see cref="PipelineStep.PrClosed"/>.
    /// </summary>
    private PipelineRunStatus BuildPrClosedStatus(PipelineRun run, int prNum, IPipelineCallbacks callbacks)
    {
        run.FinalLabel = AgentLabels.Cancelled;
        run.MarkCompleted();
        run.CurrentStep = PipelineStep.PrClosed;
        callbacks.EmitOutputLine($"🚫 PR #{prNum} was closed without merge — cancelling run");
        callbacks.TransitionTo(PipelineStep.PrClosed);
        _logger.Information("Pipeline {RunId} PR #{PrNum} was closed without merge — terminating run as Cancelled", run.RunId, prNum);
        return new PipelineRunStatus { State = PipelineRunState.PrClosed, Jobs = Array.Empty<PipelineJobResult>() };
    }

    /// <summary>
    /// Checks whether the PR associated with the current run is conflicted with the base branch.
    /// Returns a <see cref="PipelineRunStatus"/> with <see cref="PipelineRunState.ConflictRestart"/>
    /// if the PR is <see cref="PrMergeabilityStatus.Conflicted"/>, or <c>null</c> otherwise.
    /// </summary>
    private async Task<PipelineRunStatus?> CheckForMergeConflictAsync(
        QualityGateContext context,
        IPipelineCallbacks callbacks,
        CancellationToken ct)
    {
        var run = context.Run;

        var prNum = ResolvePullRequestNumber(run);
        if (prNum is null)
        {
            _logger.Debug("Pipeline {RunId} skipping mergeability check — no resolvable PR number", run.RunId);
            return null;
        }

        PrMergeabilityStatus mergeability;
        try
        {
            mergeability = await context.RepoProvider.IsPullRequestBehindBaseAsync(prNum.Value, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Pipeline {RunId} mergeability check failed for PR #{PrNum}, falling through to normal re-trigger", run.RunId, prNum);
            return null;
        }

        if (mergeability == PrMergeabilityStatus.Conflicted)
        {
            _logger.Warning("Pipeline {RunId} PR #{PrNum} is conflicted (dirty) — signalling conflict restart", run.RunId, prNum);
            callbacks.EmitOutputLine("⚠️ PR has merge conflicts with main — restarting pipeline from beginning...");
            return new PipelineRunStatus { State = PipelineRunState.ConflictRestart, Jobs = Array.Empty<PipelineJobResult>() };
        }

        _logger.Debug("Pipeline {RunId} PR #{PrNum} mergeability is {Status} — continuing with normal re-trigger", run.RunId, prNum, mergeability);
        return null;
    }

    // ── Private helper: WaitForCiRunsToAppearAsync ────────────────────────────

    /// <summary>
    /// Polls GetRunStatusAsync until at least one workflow run/job is detected or the timeout expires.
    /// Returns true if runs appeared, false if the timeout expired with no runs.
    /// </summary>
    /// <param name="notBefore">
    /// When set, a non-Pending status is only accepted as "runs appeared" if the status's
    /// <see cref="PipelineRunStatus.StartedAt"/> is after this timestamp (or null — fail-open).
    /// This prevents push-event CI runs that completed before mark-ready from being treated as
    /// the post-PR CI result. When null, all non-Pending statuses are accepted (pre-#3114 behavior).
    /// </param>
    private async Task<bool> WaitForCiRunsToAppearAsync(
        IPipelineProvider provider,
        BranchName branchName,
        string? commitSha,
        TimeSpan timeout,
        TimeSpan pollInterval,
        DateTime? notBefore,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var status = await provider.GetRunStatusAsync(branchName, commitSha, ct);
                if ((status.State != PipelineRunState.Pending || status.Jobs.Count > 0)
                    && SatisfiesNotBefore(status.StartedAt, notBefore))
                    return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.Debug(ex, "WaitForCiRunsToAppearAsync transient error polling {Branch}, will retry", branchName);
            }

            await Task.Delay(pollInterval, ct);
        }
        return false;
    }

    // ── Private helper: SatisfiesNotBefore ───────────────────────────────────

    /// <summary>
    /// Returns <see langword="true"/> when the CI run's <paramref name="startedAt"/> satisfies
    /// the <paramref name="notBefore"/> filter.
    /// <list type="bullet">
    ///   <item>If <paramref name="notBefore"/> is null → filter disabled, all runs accepted.</item>
    ///   <item>If <paramref name="startedAt"/> is null → unknown timestamp, fail-open (accepted).</item>
    ///   <item>Otherwise → accepted only if <paramref name="startedAt"/> &gt; <paramref name="notBefore"/>.</item>
    /// </list>
    /// </summary>
    private static bool SatisfiesNotBefore(DateTime? startedAt, DateTime? notBefore)
        => notBefore is null || startedAt is null || startedAt.Value > notBefore.Value;

    // ── Constants ─────────────────────────────────────────────────────────────

    private const string PostPrCiPrefix = "Post-PR CI";
    private const string ExternalCiGateName = "External CI";
}
