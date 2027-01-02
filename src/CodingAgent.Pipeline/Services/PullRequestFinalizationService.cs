using System.Diagnostics;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;
using OpenTelemetry.Trace;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Encapsulates the shared post-PR-creation logic (reflection, brain sync, feedback collection)
/// that was previously duplicated between PipelineOrchestrationService and LocalPipelineExecutor.
/// Stateless service — all dependencies are passed per-call.
/// </summary>
public sealed class PullRequestFinalizationService
{
    private readonly Serilog.ILogger _logger;
    private const int GuardHeadAttempts = 6;
    private static readonly TimeSpan GuardHeadDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MarkReadyRetryDelay = TimeSpan.FromSeconds(5);

    private readonly Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>> _getChangedFiles;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private const string PipelineRunIdTag = "pipeline.run_id";

    public PullRequestFinalizationService(
        Serilog.ILogger logger,
        Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>>? getChangedFiles = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _getChangedFiles = getChangedFiles
            ?? ((provider, prNumber, ct) => provider.GetPullRequestChangedFilesAsync(prNumber, ct));
        _delay = delay ?? ((wait, ct) => Task.Delay(wait, ct));
    }

    /// <summary>
    /// Runs the full PR creation and post-PR finalization flow: transition → create PR → post-PR sequence → set final state.
    /// Encapsulates the complete lifecycle from "ready to create PR" through to "run completed/failed".
    /// Sets CompletedAt, CurrentStep, FinalLabel, and (on failure) FailureReason on the run.
    /// </summary>
    // TODO: Validate non-nullable parameters (run, report, prOrchestrator, repoProvider, agentProvider, config, feedbackService, emitOutputLine, transitionCallback) with ArgumentNullException.ThrowIfNull for fail-fast behavior on public API surface.
    public async Task RunFullPrCreationAsync(
        PrCreationRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = request.Run;
        var isDraft = request.IsDraft;
        var prOrchestrator = request.PrOrchestrator;
        var repoProvider = request.RepoProvider;
        var agentProvider = request.AgentProvider;
        var brainProvider = request.BrainProvider;
        var brainSync = request.BrainSync;
        var config = request.Config;
        var issue = request.Issue;
        var issueComments = request.IssueComments;
        var feedbackService = request.FeedbackService;
        var historyService = request.HistoryService;
        var emitOutputLine = request.EmitOutputLine;
        var transitionCallback = request.TransitionCallback;
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("CreatePullRequest");
        activity?.SetTag(PipelineRunIdTag, run.RunId);
        activity?.SetTag("pipeline.issue", run.IssueIdentifier);
        activity?.SetTag("pipeline.pr.is_draft", isDraft);
        PipelineTelemetry.SetProjectTags(activity, run.ProjectId, run.ProjectName);

        try
        {
            // NOTE: QualityGateExecutor already transitions to PreparingForPullRequest
            // during its cleanup phase, so we skip that transition here to avoid duplicates.

            await transitionCallback(PipelineStep.FinalizingPullRequest);

            if (run.LinkedPullRequest is not null)
            {
                run.PullRequestUrl = run.LinkedPullRequest.Url;
                run.PullRequestNumber = run.LinkedPullRequest.Number.ToString();
            }

            var prUrl = await prOrchestrator.CreatePullRequestAsync(
                new PullRequestPublishRequest
                {
                    Run = run,
                    IsDraft = isDraft,
                    RepoProvider = repoProvider,
                    Issue = issue,
                    IssueComments = issueComments,
                    Config = config,
                    OnOutputLine = emitOutputLine,
                    Secrets = request.Secrets
                },
                isRework: run.LinkedPullRequest is not null,
                ct: ct);

            if (prUrl is null)
            {
                run.FailureReason = "Agent did not produce any changes. No commits ahead of base branch.";
                run.MarkCompleted();
                run.CurrentStep = PipelineStep.Failed;
                return;
            }

            if (isDraft)
            {
                // Preserve a more specific failure reason if already set (e.g., "CI never started after N retries").
                // Fall back to the generic draft message for all other exhaustion paths.
                run.FailureReason ??= "Quality gates failed after max retries; draft PR created.";

                // For draft PRs GeneratePrDescriptionAsync is skipped, so inject the not-re-applied
                // section directly here if there are any identifiers to report (issue #3435).
                if (run.NotReappliedIdentifiersByFile.Count > 0 && !string.IsNullOrEmpty(run.PullRequestNumber))
                {
                    try
                    {
                        var updatedBody = AppendDroppedIdentifiersSection(run.PullRequestBody ?? "", run);
                        // TODO: If PullRequestNumber is non-empty but not a valid integer, int.TryParse
                        // silently fails here and UpdatePullRequestAsync is never called — the
                        // dropped-identifier section is silently lost for draft PRs with non-numeric PR
                        // numbers and no diagnostic trace is emitted. Add a warning log branch for the
                        // TryParse failure path (consistent with the warning in GeneratePrDescriptionAsync).
                        if (int.TryParse(run.PullRequestNumber, out var draftPrNumber))
                        {
                            await repoProvider.UpdatePullRequestAsync(draftPrNumber, updatedBody, null, ct);
                            run.PullRequestBody = updatedBody;
                            _logger.Information(
                                "Pipeline {RunId} appended not-re-applied section to draft PR body", run.RunId);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.Warning(ex,
                            "Pipeline {RunId} failed to append not-re-applied section to draft PR body, continuing",
                            run.RunId);
                    }
                }
            }
            // Label swap (agent:state:done / agent:state:error) is handled by the orchestrator in ReportJobCompleted.
        }
        // Log-before-rethrow is the intended observability contract here (pinned by ThrowLoggingTests);
        // the original exception type must propagate unchanged to the step runner.
        catch (Exception ex) when (ex is not OperationCanceledException) // NOSONAR S2139 — logged here by design, see above
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.Error(ex, "Pipeline {RunId} PR creation failed", run.RunId);
            throw;
        }

        var finalStep = isDraft ? PipelineStep.Failed : PipelineStep.Completed;

        try
        {
            await RunPostPrSequenceAsync(
                new PostPrSequenceRequest
                {
                    Run = run,
                    IsDraft = isDraft,
                    AgentProvider = agentProvider,
                    RepoProvider = repoProvider,
                    Config = config,
                    BrainSync = brainSync,
                    BrainProvider = brainProvider,
                    FeedbackService = feedbackService,
                    HistoryService = historyService,
                    EmitOutputLine = emitOutputLine,
                    TransitionCallback = transitionCallback,
                    Secrets = request.Secrets
                },
                ct);
        }
        finally
        {
            // Always set terminal state regardless of whether RunPostPrSequenceAsync threw
            // (including OperationCanceledException from brain sync or reflection steps).
            // A run that reached PR creation must always exit with CompletedAt set so that
            // DatabaseMaintenanceService retention sweeps can clean it up and the Active Runs
            // panel does not accumulate ghost records with null CompletedAt.
            run.MarkCompleted();
            run.CurrentStep = finalStep;
            // FinalLabel is set unconditionally in the finally block so that it is assigned on all
            // exit paths including OperationCanceledException from RunPostPrSequenceAsync. The OCE
            // case is covered by RunFullPrCreationAsync_DraftOce_SetsFinalLabelError (draft) and
            // RunFullPrCreationAsync_OceFromRunPostPrSequenceAsync_StillSetsCompletedAt (non-draft).
            // The caller (orchestrator) may apply a further label-swap via ReportJobCompleted; that
            // interaction is intentional and documented in AgentJobLifecycleService.
            run.FinalLabel = isDraft ? AgentLabels.Error : AgentLabels.Done;
        }
    }

    /// <summary>
    /// Ends a PR rework run: pushes the changes the quality gates passed on, posts one comment on the pull request
    /// and sets the run's final state. <see cref="PrCreationRequest.IsDraft"/> only says that the run failed (the
    /// gates, or an agent call that changed nothing): nothing is pushed, a failure reason already set on the run is
    /// kept, and the pull request's title, description and draft state stay as they are.
    /// </summary>
    public async Task FinalizeReworkAsync(PrCreationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = request.Run;
        var runFailed = request.IsDraft;

        using var activity = PipelineTelemetry.ActivitySource.StartActivity("FinalizeRework");
        activity?.SetTag(PipelineRunIdTag, run.RunId);
        activity?.SetTag("pipeline.issue", run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, run.ProjectId, run.ProjectName);

        await request.TransitionCallback(PipelineStep.FinalizingPullRequest);

        // Without a quality report no gate has seen the files, so nothing of them may reach the pull request.
        var pushFailed = !runFailed && run.LatestQualityReport is not null
            && !await TryPushReworkAsync(request, ct);

        var head = await request.RepoProvider.GetHeadCommitShaAsync(run.WorkspacePath!, ct);
        var pushed = run.HasPushedCommits && head != run.ReworkStartSha;
        var summary = await ReadReworkSummaryAsync(run, ct);

        var failed = runFailed || pushFailed || (!pushed && summary is null);
        if (failed)
        {
            run.FailureReason ??= DefaultReworkFailureReason(runFailed, pushed);
            // The reason can quote an agent error, and it also goes to the database, the UI and the notifications.
            run.FailureReason = SecretPatternRedactor.Redact(SecretMasker.Mask(run.FailureReason, request.Secrets));
        }

        var status = ReworkStatusLine(run, failed, pushed, head);
        // Masked before Build cuts it, so that no part of a secret survives at the cut.
        var maskedSummary = summary is null ? null : SecretMasker.Mask(summary, request.Secrets);
        var body = SecretMasker.Mask(PullRequestReworkComment.Build(run, maskedSummary, status), request.Secrets);
        await PullRequestReworkComment.TryPostAsync(request.RepoProvider, run, body, _logger, ct);

        run.MarkCompleted();
        run.CurrentStep = failed ? PipelineStep.Failed : PipelineStep.Completed;
        run.FinalLabel = failed ? AgentLabels.Error : AgentLabels.Done;
    }

    /// <summary>Commits and pushes a rework run's changes. False, with the run's failure reason set, when that fails.</summary>
    private async Task<bool> TryPushReworkAsync(PrCreationRequest request, CancellationToken ct)
    {
        var run = request.Run;
        try
        {
            await request.PrOrchestrator.CommitAndPushReworkAsync(run, request.RepoProvider, request.Config, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} could not push the rework changes", run.RunId);
            run.FailureReason = $"The changes could not be pushed: {SecretMasker.Mask(ex.Message, request.Secrets)}";
            return false;
        }
    }

    private static async Task<string?> ReadReworkSummaryAsync(PipelineRun run, CancellationToken ct)
    {
        var path = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.ReworkSummaryFilePath);
        if (!File.Exists(path))
            return null;

        var summary = await File.ReadAllTextAsync(path, ct);
        return string.IsNullOrWhiteSpace(summary) ? null : summary.TrimEnd();
    }

    private static string ReworkStatusLine(PipelineRun run, bool failed, bool pushed, string head) => (failed, pushed) switch
    {
        (true, _) => $"❌ {PullRequestReworkComment.Neutralize(run.FailureReason!)}",
        (false, true) => $"✅ Pushed to `{run.BranchName}`, now at {head[..Math.Min(8, head.Length)]}.",
        _ => "ℹ️ No code was changed."
    };

    // A failed agent call brings its own reason, so a run that failed without one failed at the quality gates.
    private static string DefaultReworkFailureReason(bool gatesFailed, bool pushed) => (gatesFailed, pushed) switch
    {
        (true, true) => "Quality gates failed after the retries. The commits pushed so far stay on the branch.",
        (true, false) => "Quality gates failed after the retries. Nothing was pushed.",
        _ => "The agent changed nothing and did not say why."
    };

    /// <summary>
    /// Runs the full post-PR finalization sequence: PR description → reflection → brain sync → feedback.
    /// Conditionally skips steps based on isDraft, brain provider availability, and config.
    /// Does not set CompletedAt or CurrentStep — those remain the caller's responsibility.
    /// </summary>
    // TODO: Validate non-nullable parameters (run, agentProvider, repoProvider, config, feedbackService, emitOutputLine, transitionCallback) with ArgumentNullException.ThrowIfNull for fail-fast consistency.
    public async Task RunPostPrSequenceAsync(
        PostPrSequenceRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var run = request.Run;
        var isDraft = request.IsDraft;
        var agentProvider = request.AgentProvider;
        var repoProvider = request.RepoProvider;
        var config = request.Config;
        var brainSync = request.BrainSync;
        var brainProvider = request.BrainProvider;
        var feedbackService = request.FeedbackService;
        var historyService = request.HistoryService;
        var emitOutputLine = request.EmitOutputLine;
        var transitionCallback = request.TransitionCallback;

        if (!isDraft && !string.IsNullOrEmpty(run.PullRequestNumber))
        {
            // The guard runs first: the description below is an LLM call, and a ready rework PR must not
            // stay ready with gate files changed while that runs.
            var hasPrNumber = int.TryParse(run.PullRequestNumber, out var prNum);
            var guard = hasPrNumber ? await CheckGateConfigAsync(run, prNum, repoProvider, ct) : null;

            await GeneratePrDescriptionAsync(run, agentProvider, repoProvider, config, emitOutputLine, ct, request.Secrets);

            // Mark ready-for-review last — after description is applied so reviewers see the complete body.
            // Non-fatal: a failure to mark-ready is logged but does not abort the post-PR sequence.
            if (guard is null)
            {
                _logger.Warning("Pipeline {RunId} mark-ready skipped — PullRequestNumber '{PrNumber}' is not a valid integer",
                    run.RunId, run.PullRequestNumber);
            }
            else if (guard.Status == GateConfigGuardStatus.Clean)
            {
                await MarkReadyAsync(run, prNum, repoProvider, emitOutputLine, ct);
            }
            else
            {
                await LeaveAsDraftAsync(run, prNum, guard, repoProvider, emitOutputLine, ct);
            }
        }
        else
        {
            _logger.Information(
                "Pipeline {RunId} skipping PR description: isDraft={IsDraft}, hasPrNumber={HasPrNumber}",
                run.RunId, isDraft, !string.IsNullOrEmpty(run.PullRequestNumber));
        }

        if (!isDraft && brainProvider is not null && brainSync is not null && !config.BrainReadOnly)
        {
            await transitionCallback(PipelineStep.ReflectingOnRun);
            var candidates = await RunReflectionAsync(run, agentProvider, config, emitOutputLine, ct);

            await transitionCallback(PipelineStep.SyncingBrainRepoPostRun);
            await WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider, config, IsDraft: false, candidates, request.Secrets, emitOutputLine), ct);
        }
        else if (brainProvider is not null && brainSync is not null && !config.BrainReadOnly)
        {
            // Draft: evidence only, no agent call (D13, D18)
            await transitionCallback(PipelineStep.SyncingBrainRepoPostRun);
            await WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider, config, IsDraft: true, null, request.Secrets, emitOutputLine), ct);
        }
        else
        {
            _logger.Information(
                "Pipeline {RunId} skipping brain post-run sync: isDraft={IsDraft}, brainProvider={HasProvider}, brainSync={HasSync}, brainReadOnly={ReadOnly}",
                run.RunId, isDraft, brainProvider is not null, brainSync is not null, config.BrainReadOnly);
        }

        // No step transition for feedback — intentionally matches existing behavior
        if (!isDraft)
        {
            await CollectFeedbackAsync(run, agentProvider, feedbackService, historyService, emitOutputLine, config, ct);
        }
    }

    /// <summary>
    /// Reads the PR's changed files from the provider and classifies them. When the result is not clean, converts
    /// a ready PR to draft at once. A clean result changes nothing on the PR. Never fails open: any failure is
    /// <see cref="GateConfigGuardStatus.Unverifiable"/>. Replaces the workspace-based guard from issue 3585.
    /// </summary>
    private async Task<GateConfigGuardResult> CheckGateConfigAsync(
        PipelineRun run, int prNum, IRepositoryProvider repoProvider, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("GateConfigGuard");
        activity?.SetTag(PipelineRunIdTag, run.RunId);

        var result = await ReadGateConfigAsync(run, prNum, repoProvider, ct);
        activity?.SetTag("pipeline.pr.guard_result", result.Status.ToString().ToLowerInvariant());

        if (result.Status != GateConfigGuardStatus.Clean)
        {
            try
            {
                await repoProvider.UpdatePullRequestAsync(prNum, null, false, ct);
                run.IsDraftPr = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex, "Pipeline {RunId} could not convert PR {PrNumber} to draft, continuing", run.RunId, prNum);
            }
        }
        return result;
    }

    private async Task<GateConfigGuardResult> ReadGateConfigAsync(
        PipelineRun run, int prNum, IRepositoryProvider repoProvider, CancellationToken ct)
    {
        var unverifiable = new GateConfigGuardResult(GateConfigGuardStatus.Unverifiable, []);

        // Only to detect provider lag: the local HEAD never adds to or removes from the file list.
        string? expectedHead = null;
        try
        {
            expectedHead = await repoProvider.GetHeadCommitShaAsync(run.WorkspacePath!, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} could not read HEAD for the quality-gate configuration check", run.RunId);
        }

        for (var attempt = 1; attempt <= GuardHeadAttempts; attempt++)
        {
            var result = await EvaluateChangedFilesAttemptAsync(run, prNum, expectedHead, attempt, repoProvider, ct);
            if (result is not null)
                return result;
        }

        _logger.Warning("Pipeline {RunId} PR {PrNumber}'s head never matched the pushed commit", run.RunId, prNum);
        return unverifiable;
    }

    private async Task<GateConfigGuardResult?> EvaluateChangedFilesAttemptAsync(
        PipelineRun run, int prNum, string? expectedHead, int attempt, IRepositoryProvider repoProvider, CancellationToken ct)
    {
        PullRequestChangedFiles? changed;
        try
        {
            changed = await _getChangedFiles(repoProvider, prNum, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} could not list PR {PrNumber}'s changed files from the provider", run.RunId, prNum);
            return new GateConfigGuardResult(GateConfigGuardStatus.Unverifiable, []);
        }

        if (changed is null)
        {
            _logger.Warning("Pipeline {RunId} provider does not report PR {PrNumber}'s changed files", run.RunId, prNum);
            return new GateConfigGuardResult(GateConfigGuardStatus.Unverifiable, []);
        }

        if (!string.IsNullOrEmpty(expectedHead)
            && !string.IsNullOrEmpty(changed.HeadSha)
            && !string.Equals(changed.HeadSha, expectedHead, StringComparison.OrdinalIgnoreCase))
        {
            // Retry on every mismatch, including the last: the loop wrapper then logs
            // "head never matched" exactly as before.
            if (attempt < GuardHeadAttempts)
                await _delay(GuardHeadDelay, ct);
            return null;
        }

        var gateFiles = GateConfigGuard.FindGateConfigFiles(changed.Files);
        if (gateFiles.Count > 0)
            return new GateConfigGuardResult(GateConfigGuardStatus.Changed, gateFiles);
        if (!changed.IsComplete)
        {
            _logger.Warning("Pipeline {RunId} PR {PrNumber}'s changed files are incomplete", run.RunId, prNum);
            return new GateConfigGuardResult(GateConfigGuardStatus.Unverifiable, []);
        }
        return new GateConfigGuardResult(run.HasOutsideInput ? GateConfigGuardStatus.OutsideInput : GateConfigGuardStatus.Clean, []);
    }

    private async Task MarkReadyAsync(
        PipelineRun run, int prNum, IRepositoryProvider repoProvider, Action<string> emitOutputLine, CancellationToken ct)
    {
        try
        {
            // NOTE [WARNING]: TaskCanceledException is a subclass of OperationCanceledException, so the
            // "when (ex is not OperationCanceledException)" filter correctly excludes both. This is the
            // intended behavior matching all other UpdatePullRequestAsync guards in this file.
            await repoProvider.UpdatePullRequestAsync(prNum, null, true, ct);
            var stillDraft = await IsStillDraftAsync(run, prNum, repoProvider, ct);
            if (stillDraft)
            {
                await _delay(MarkReadyRetryDelay, ct);
                await repoProvider.UpdatePullRequestAsync(prNum, null, true, ct);
                stillDraft = await IsStillDraftAsync(run, prNum, repoProvider, ct);
            }

            if (stillDraft)
            {
                run.IsDraftPr = true;
                emitOutputLine($"⚠️ PR #{run.PullRequestNumber} is still a draft after marking it ready for review — mark it ready by hand");
                _logger.Warning("Pipeline {RunId} PR {PrNumber} is still a draft after two mark-ready attempts", run.RunId, run.PullRequestNumber);
                return;
            }

            run.IsDraftPr = false;
            emitOutputLine($"✅ PR #{run.PullRequestNumber} marked ready for review");
            // Record the mark-ready timestamp so post-PR CI polling can use it as the
            // notBefore anchor (filters out push-event CI runs that completed before
            // mark-ready, ensuring only the pull_request-event CI is observed).
            // NOTE [WARNING] (DotNetSpecialist): DateTime.UtcNow is captured after the
            // async continuation resumes, not at the exact instant the HTTP call returned.
            // On a busy thread pool the delta between HTTP completion and this assignment
            // can be a few ms. This cannot produce a false-negative (timestamp is always
            // >= actual mark-ready, never before it), so no CI run will be wrongly accepted
            // due to this. The XML doc on PrMarkedReadyAt describes the field as set after
            // UpdatePullRequestAsync(markReady:true) completes successfully — that approximation
            // is acceptable given the usage as a filter anchor, but reviewers should be aware
            // of the imprecision if clock resolution requirements tighten.
            run.PrMarkedReadyAt = DateTime.UtcNow;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mark-ready was not confirmed: keep the draft state so the API never treats the PR as final.
            run.IsDraftPr = true;
            _logger.Warning(ex, "Pipeline {RunId} failed to mark PR ready for review, continuing", run.RunId);
        }
    }

    private async Task<bool> IsStillDraftAsync(
        PipelineRun run, int prNum, IRepositoryProvider repoProvider, CancellationToken ct)
    {
        try
        {
            var updatedPr = await repoProvider.GetOpenPullRequestAsync(prNum, ct);
            return updatedPr?.IsDraft == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} could not read back PR {PrNumber} after mark-ready", run.RunId, run.PullRequestNumber);
            return false;
        }
    }

    private async Task LeaveAsDraftAsync(
        PipelineRun run, int prNum, GateConfigGuardResult guard, IRepositoryProvider repoProvider, Action<string> emitOutputLine, CancellationToken ct)
    {
        try
        {
            var (readBackFailed, updatedPr) = await ApplyDraftConversionAsync(run, prNum, guard, repoProvider, ct);
            LogDraftConversionOutcome(run, readBackFailed, updatedPr, guard, emitOutputLine, _logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to leave PR as draft for quality-gate configuration change or outside text, continuing", run.RunId);
        }
    }

    private async Task<(bool readBackFailed, PullRequestSummary? updatedPr)> ApplyDraftConversionAsync(
        PipelineRun run, int prNum, GateConfigGuardResult guard, IRepositoryProvider repoProvider, CancellationToken ct)
    {
        var body = run.PullRequestBody ?? "";
        var (heading, append) = guard.Status switch
        {
            GateConfigGuardStatus.Changed => (GateConfigGuard.WarningHeading, (Func<string, string>)(b => GateConfigGuard.AppendWarningSection(b, guard.GateFiles))),
            GateConfigGuardStatus.OutsideInput => (GateConfigGuard.OutsideInputHeading, GateConfigGuard.AppendOutsideInputSection),
            _ => (GateConfigGuard.UnverifiableHeading, GateConfigGuard.AppendUnverifiableSection)
        };
        if (!body.Contains(heading, StringComparison.Ordinal))
            body = append(body);

        await repoProvider.UpdatePullRequestAsync(prNum, body, false, ct);
        run.PullRequestBody = body;
        run.IsDraftPr = true;
        // Read back the PR to verify the draft conversion actually took effect.
        // The GitHub provider swallows conversion failures and returns normally (non-fatal design),
        // so the only way to confirm the PR is actually a draft is to re-fetch its current state.
        // Three outcomes are all handled non-fatally:
        //   (a) IsDraft == true  → conversion confirmed
        //   (b) IsDraft == false → conversion silently failed; PR is still ready for review
        //   (c) null             → PR closed or not found; cannot confirm draft state
        // The catch also handles NotSupportedException from the default IPullRequestProvider
        // implementation and any other non-OCE provider failure.
        PullRequestSummary? updatedPr = null;
        var readBackFailed = false;
        try
        {
            updatedPr = await repoProvider.GetOpenPullRequestAsync(prNum, ct);
        }
        catch (Exception readEx) when (readEx is not OperationCanceledException)
        {
            readBackFailed = true;
            _logger.Warning(readEx, "Pipeline {RunId} could not read back PR {PrNumber} to confirm draft state", run.RunId, run.PullRequestNumber);
        }

        return (readBackFailed, updatedPr);
    }

    private static void LogDraftConversionOutcome(
        PipelineRun run, bool readBackFailed, PullRequestSummary? updatedPr, GateConfigGuardResult guard,
        Action<string> emitOutputLine, Serilog.ILogger logger)
    {
        var isChanged = guard.Status == GateConfigGuardStatus.Changed;
        var what = guard.Status switch
        {
            GateConfigGuardStatus.Changed => $"changes quality-gate configuration ({string.Join(", ", guard.GateFiles)})",
            GateConfigGuardStatus.OutsideInput => "was built from text by people outside the repository",
            _ => "could not have its changed files verified"
        };

        if (!readBackFailed && updatedPr?.IsDraft == true)
        {
            emitOutputLine($"⚠️ PR #{run.PullRequestNumber} {what} — left as draft for review");
            if (isChanged)
                logger.Warning("Pipeline {RunId} left PR {PrNumber} as draft: it changes quality-gate configuration {Files}",
                    run.RunId, run.PullRequestNumber, guard.GateFiles);
            else if (guard.Status == GateConfigGuardStatus.OutsideInput)
                logger.Information("Pipeline {RunId} left PR {PrNumber} as draft: it was built from text by people outside the repository",
                    run.RunId, run.PullRequestNumber);
            else
                logger.Warning("Pipeline {RunId} left PR {PrNumber} as draft: its changed files could not be verified",
                    run.RunId, run.PullRequestNumber);
        }
        else
        {
            emitOutputLine($"⚠️ PR #{run.PullRequestNumber} {what} — draft conversion could not be confirmed; the PR must be reviewed before merging");
            if (isChanged)
                logger.Warning("Pipeline {RunId} PR {PrNumber} draft state unconfirmed: changes quality-gate configuration {Files} but draft conversion result could not be verified",
                    run.RunId, run.PullRequestNumber, guard.GateFiles);
            else
                logger.Warning("Pipeline {RunId} PR {PrNumber} draft state unconfirmed: it {DraftReason}",
                    run.RunId, run.PullRequestNumber, what);
        }
    }

    /// <summary>
    /// Runs the guard again after a post-PR CI retry, which runs the agent and force-pushes a PR that may already be
    /// ready. A clean result changes nothing: it must not mark ready a PR the first check left a draft.
    /// </summary>
    public async Task RecheckGateConfigAfterRetryAsync(
        PipelineRun run, IRepositoryProvider repoProvider, Action<string> emitOutputLine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(repoProvider);
        ArgumentNullException.ThrowIfNull(emitOutputLine);

        if (!int.TryParse(run.PullRequestNumber, out var prNum))
        {
            _logger.Warning("Pipeline {RunId} quality-gate configuration re-check skipped — PullRequestNumber '{PrNumber}' is not a valid integer",
                run.RunId, run.PullRequestNumber);
            return;
        }

        var guard = await CheckGateConfigAsync(run, prNum, repoProvider, ct);
        if (guard.Status != GateConfigGuardStatus.Clean)
            await LeaveAsDraftAsync(run, prNum, guard, repoProvider, emitOutputLine, ct);
    }

    /// <summary>
    /// Generates an agent-written PR description and updates the PR body.
    /// Does not throw on failure — logs a warning and returns.
    /// Emits <c>pipeline.step.duration{step_name="GeneratePrDescription"}</c> unconditionally (including on failure).
    /// The new body is masked with the run output secrets when they are given.
    /// </summary>
    public async Task GeneratePrDescriptionAsync(
        PipelineRun run, IAgentProvider agentProvider, IRepositoryProvider repoProvider,
        PipelineConfiguration config, Action<string> emitOutputLine, CancellationToken ct,
        IReadOnlyDictionary<string, string>? secrets = null)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("GeneratePrDescription");
        activity?.SetTag(PipelineRunIdTag, run.RunId);

        emitOutputLine("📝 Generating PR description...");
        try
        {
            await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, _logger, ct);
            var prompt = PromptBuilder.BuildPrDescriptionPrompt(run);
            // NOTE [WARNING] The PR description agent cannot see what the implementation or fix agents report as left out:
            // it starts a fresh session (ExecuteAgentRawAsync sets UseResume = false) and BuildPrDescriptionPrompt points
            // it only to the diff, the issue context and analysis.md, while EpicScopeText.WorkRule tells agents to say it
            // "in your analysis or final answer, so that the PR description can name it". What an agent says only in its
            // final answer during code generation or a fix round does not reach the description.
            prompt = EpicScopeText.Append(prompt, EpicScopeText.ForPrDescription(run));

            await AgentPhaseExecutor.ExecuteAgentRawAsync(
                new AgentExecutionRequest
                {
                    AgentProvider = agentProvider,
                    Prompt = prompt,
                    Run = run,
                    Config = config,
                    Description = "PR description",
                    Logger = _logger,
                    OnOutputLine = emitOutputLine,
                    Phase = "pr_description",
                    UseLightTier = true
                },
                ct);

            var filePath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.PrDescriptionFilePath);
            string rawDescription;
            try
            {
                rawDescription = await File.ReadAllTextAsync(filePath, ct);
            }
            // A missing .agent/ directory throws DirectoryNotFoundException, a sibling of FileNotFoundException;
            // both mean the agent wrote no description.
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // The agent's stdout mixes in tool output and reasoning, so it never becomes the PR body
                // (decisions.md: the PR narrative never comes from the agent's stdout).
                _logger.Warning("Pipeline {RunId} PR description file not found at {Path}, keeping the generated PR body", // NOSONAR S6667 — expected missing file; the message says so
                    run.RunId, filePath);
                await TryAppendDroppedIdentifiersSectionAsync(run, repoProvider, ct);
                return;
            }

            var description = StripBlockquotePrefix(rawDescription);
            if (string.IsNullOrWhiteSpace(description))
            {
                _logger.Warning("Pipeline {RunId} PR description generation returned empty output", run.RunId);
                await TryAppendDroppedIdentifiersSectionAsync(run, repoProvider, ct);
                return;
            }

            // Prepend agent summary above existing PR body
            if (!int.TryParse(run.PullRequestNumber, out var prNumber))
            {
                _logger.Warning("Pipeline {RunId} PR description skipped — PullRequestNumber '{PrNumber}' is not a valid integer", run.RunId, run.PullRequestNumber);
                await TryAppendDroppedIdentifiersSectionAsync(run, repoProvider, ct);
                return;
            }
            var currentBody = run.PullRequestBody;
            var newBody = string.IsNullOrWhiteSpace(currentBody)
                ? description
                : $"{description}\n\n---\n\n{currentBody}";
            newBody = AppendDroppedIdentifiersSection(newBody, run);
            if (secrets is not null) newBody = SecretMasker.Mask(newBody, secrets);
            await repoProvider.UpdatePullRequestAsync(prNumber, newBody, null, ct);
            run.PullRequestBody = newBody;

            _logger.Information("Pipeline {RunId} PR description generated and applied", run.RunId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            _logger.Warning(ex, "Pipeline {RunId} PR description generation failed, continuing", run.RunId);
        }
    }

    /// <summary>
    /// Executes the reflection step v2 (spec 054, req 3.3): deletes stale candidates file,
    /// asks the agent to propose brain lessons, reads and validates the output.
    /// Returns the candidates text, or null if nothing was written or the step failed.
    /// </summary>
    public async Task<string?> RunReflectionAsync(
        PipelineRun run, IAgentProvider agentProvider, PipelineConfiguration config,
        Action<string> emitOutputLine, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("Reflection");
        activity?.SetTag(PipelineRunIdTag, run.RunId);

        emitOutputLine("🧠 Writing brain candidates...");
        try
        {
            // Delete stale candidates file
            var candidatesPath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.BrainCandidatesFilePath);
            if (File.Exists(candidatesPath))
                File.Delete(candidatesPath);

            var evidenceMd = Brain.BrainInboxComposer.RenderEvidence(run.BrainEvidence ?? new());
            var reflectionPrompt = PromptBuilder.BuildReflectionPrompt(
                run, evidenceMd, run.StackLabels, DateOnly.FromDateTime(DateTime.UtcNow), run.GetPromptIssueTitle());
            _logger.Debug("Pipeline {RunId} reflection prompt:\n{Prompt}", run.RunId, reflectionPrompt);

            var reflectionResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
                new AgentMonitorContext(agentProvider, run, config, "Reflection agent", null, _logger),
                new AgentRequest
                {
                    Prompt = reflectionPrompt,
                    WorkspacePath = run.WorkspacePath!,
                    Timeout = config.AgentTimeout,
                    UseResume = true
                },
                line => emitOutputLine(line),
                phase: "reflection",
                ct: ct);

            run.AccumulateTokenUsage(reflectionResult, phase: "reflection");

            // Read the candidates file
            if (!File.Exists(candidatesPath))
                return null;

            var info = new FileInfo(candidatesPath);
            if (info.Length > Brain.BrainLayout.MaxInboxBytes)
            {
                _logger.Warning("Brain candidates file over {MaxBytes} bytes for run {RunId}, ignored",
                    Brain.BrainLayout.MaxInboxBytes, run.RunId);
                return null;
            }

            try
            {
                var text = await File.ReadAllTextAsync(candidatesPath,
                    new System.Text.UTF8Encoding(false, true), ct);

                var validation = Brain.BrainInboxComposer.ValidateCandidates(text, run.StackLabels);
                activity?.SetTag("pipeline.brain.candidates_kept", validation.Kept.Count);
                activity?.SetTag("pipeline.brain.candidates_dropped", validation.Dropped);

                _logger.Information("Pipeline {RunId} reflection step completed", run.RunId);
                return text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex, "Pipeline {RunId} could not read brain candidates file: {Error}", run.RunId, ex.Message);
                return null;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            _logger.Warning(ex, "Pipeline {RunId} reflection step failed, continuing", run.RunId);
            return null;
        }
    }

    /// <summary>
    /// Composes the inbox file and writes it to the brain repo (spec 054, req 3, D13, D18).
    /// </summary>
    public async Task WriteBrainInboxAsync(BrainInboxWriteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (run, brainSync, brainProvider, config, isDraft, candidatesText, secrets, _) = request;
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("BrainSyncPostRun");
        activity?.SetTag(PipelineRunIdTag, run.RunId);

        try
        {
            var relativePath = run.BrainInboxFile
                ?? Brain.BrainLayout.InboxFileName(DateOnly.FromDateTime(DateTime.UtcNow), run.RunId);

            // Rewrite support (DD8), from memory: the file in .brain/ can be changed by the agent.
            var existingText = run.BrainInboxFile is null ? null : run.BrainInboxText;

            var header = new Brain.BrainInboxHeader(
                RunId: run.RunId,
                RunType: run.RunType.ToString().ToLowerInvariant(),
                Outcome: isDraft ? "draft" : "succeeded",
                RepositoryFullName: run.RepositoryName ?? "",
                ProjectName: run.ProjectName,
                StackLabels: run.StackLabels,
                Issue: $"#{run.IssueIdentifier}",
                PullRequestUrl: run.PullRequestUrl,
                SkillsCommit: run.BrainSkillsCommit,
                SkillsFiles: run.BrainSkills?.FilesInjected ?? []);

            var composition = Brain.BrainInboxComposer.Compose(
                header, candidatesText, run.BrainEvidence ?? new(), existingText, secrets);

            await brainSync.WriteInboxAsync(run, brainProvider, relativePath, composition.Text, ct,
                config.BrainPushMaxRetries);

            activity?.SetTag("pipeline.brain.inbox_bytes", composition.Text.Length);
            activity?.SetTag("pipeline.brain.evidence_attempts", run.BrainEvidence?.Attempts.Count ?? 0);
            activity?.SetTag("pipeline.brain.push_result", run.BrainUpdatesPushed ? "pushed" : "failed");

            _logger.Information(
                "Pipeline {RunId} wrote brain inbox {InboxFile}: {BrainCandidatesKept} candidates kept, {BrainCandidatesDropped} dropped, {EvidenceAttempts} attempts",
                run.RunId, relativePath, composition.KeptCandidates.Count, composition.DroppedCandidates,
                run.BrainEvidence?.Attempts.Count ?? 0);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            _logger.Warning(ex, "Pipeline {RunId} WriteBrainInboxAsync failed: {Error}", run.RunId, ex.Message);
            run.BrainUpdatesPushed = false;
            run.BrainPushFailed = true;
        }
    }
    /// <summary>
    /// Collects structured feedback from the agent about the run.
    /// Delegates to <see cref="FeedbackService.CollectFeedbackCoreAsync"/> for the shared
    /// collect-parse-fallback sequence. Pipeline-level cancellation propagates; timeouts and
    /// non-OCE exceptions produce a fallback record via <see cref="FeedbackService.CreateFallbackFeedback"/>.
    /// Emits <c>pipeline.step.duration{step_name="FeedbackCollection"}</c> unconditionally (including on failure).
    /// </summary>
    public async Task CollectFeedbackAsync(
        PipelineRun run, IAgentProvider agentProvider, FeedbackService feedbackService,
        IPipelineRunHistoryService? historyService, Action<string> emitOutputLine,
        PipelineConfiguration config,
        CancellationToken ct = default)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("FeedbackCollection");
        activity?.SetTag(PipelineRunIdTag, run.RunId);

        emitOutputLine("📋 Collecting run feedback...");
        try
        {
            var elapsed = DateTimeOffset.UtcNow - run.StartedAtOffset;
            await feedbackService.CollectFeedbackCoreAsync(
                new FeedbackCollectionRequest
                {
                    Run = run,
                    AgentProvider = agentProvider,
                    HistoryService = historyService,
                    PromptFactory = cats => FeedbackPromptBuilder.BuildStandaloneFeedbackPrompt(
                        run, elapsed, cats.HarnessCategories, cats.IssueCategories),
                    Outcome = FeedbackOutcome.Success,
                    FeedbackTimeoutSeconds = config.FeedbackTimeoutSeconds,
                    TransientRetryDelay = config.TransientRetryDelay,
                    EmitOutputLine = emitOutputLine
                },
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // CollectFeedbackCoreAsync absorbs non-OCE exceptions internally (producing a fallback),
            // so this outer catch is a safety guard for exceptions raised outside the agent call
            // (e.g., from the elapsed computation). Pipeline-level OCE propagates.
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            _logger.Warning(ex, "Pipeline {RunId} feedback collection failed, using fallback", run.RunId);
            run.Feedback = feedbackService.CreateFallbackFeedback(FeedbackOutcome.Success,
                $"Feedback collection failed: {ex.Message}", DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Strips leading blockquote prefix (<c>&gt; </c>) from each line.
    /// Kiro CLI prefixes assistant response lines with <c>&gt;</c> on stdout.
    /// Lines starting with "<c>&gt; </c>" have the prefix removed; bare "<c>&gt;</c>" lines become empty strings.
    /// Mid-line <c>&gt;</c> characters (code, comparisons) are preserved.
    /// </summary>
    private static string StripBlockquotePrefix(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var stripped = lines.Select(line =>
        {
            if (line.StartsWith("> ")) return line[2..];
            if (line == ">") return "";
            return line;
        });
        return string.Join("\n", stripped).Trim();
    }

    /// <summary>
    /// Appends the "Dropped changes not re-applied" section to <paramref name="body"/> when
    /// <see cref="PipelineRun.NotReappliedIdentifiersByFile"/> is non-empty.
    /// Returns <paramref name="body"/> unchanged when there are no not-re-applied identifiers.
    /// The section is appended after the agent description and before any <c>---</c> divider.
    /// </summary>
    private static string AppendDroppedIdentifiersSection(string body, PipelineRun run)
    {
        if (run.NotReappliedIdentifiersByFile.Count == 0)
            return body;

        var section = new System.Text.StringBuilder();
        section.AppendLine();
        section.AppendLine("## ⚠️ Dropped changes not re-applied");
        section.AppendLine();
        section.AppendLine("The force-resolved rebase dropped the following identifiers that this branch had added. " +
            "They were not re-applied during code generation:");
        section.AppendLine();
        foreach (var (path, ids) in run.NotReappliedIdentifiersByFile)
        {
            var idList = ids.Count == 0 ? "the whole file is missing" : string.Join(", ", ids.Select(id => $"`{id}`"));
            section.AppendLine($"- `{path}`: {idList}");
        }
        section.AppendLine();
        section.Append("These may have been intentionally dropped (if outside the issue scope) or accidentally omitted.");

        return body + section.ToString();
    }

    /// <summary>
    /// Appends the "Dropped changes not re-applied" section to the PR body and calls
    /// <see cref="IRepositoryProvider.UpdatePullRequestAsync"/> when
    /// <see cref="PipelineRun.NotReappliedIdentifiersByFile"/> is non-empty and
    /// <see cref="PipelineRun.PullRequestNumber"/> parses to a valid integer.
    /// No-op when there are no dropped identifiers or the PR number is non-numeric.
    /// Uses <see cref="PipelineRun.PullRequestBody"/> as the base body (correct for early-return
    /// paths where no agent description has been prepended yet).
    /// Non-OCE exceptions are caught and logged as warnings — pipeline execution continues.
    /// </summary>
    private async Task TryAppendDroppedIdentifiersSectionAsync(
        PipelineRun run, IRepositoryProvider repoProvider, CancellationToken ct)
    {
        if (run.NotReappliedIdentifiersByFile.Count == 0)
            return;
        if (!int.TryParse(run.PullRequestNumber, out var prNumber))
            return;
        try
        {
            var updatedBody = AppendDroppedIdentifiersSection(run.PullRequestBody ?? "", run);
            await repoProvider.UpdatePullRequestAsync(prNumber, updatedBody, null, ct);
            run.PullRequestBody = updatedBody;
            _logger.Information("Pipeline {RunId} appended not-re-applied section to PR body", run.RunId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // TODO: This catch suppresses all non-OCE exceptions from UpdatePullRequestAsync, including
            // transient network errors. A failed update (e.g. on the file-not-found early-return path)
            // is only logged as a warning; the orchestrator is not notified and the dropped-identifier
            // section will be permanently absent from that run's PR body. Consistent with the pre-existing
            // draft-path behavior but means no retry is possible. Consider surfacing the failure if
            // retry logic is added to the outer pipeline in future.
            _logger.Warning(ex,
                "Pipeline {RunId} failed to append not-re-applied section to PR body, continuing", run.RunId);
        }
    }
}
