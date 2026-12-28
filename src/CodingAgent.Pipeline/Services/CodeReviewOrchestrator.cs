using System.Diagnostics;
using CodingAgent.Pipeline.CodeReview;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;
using Serilog.Context;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Orchestrates the code review iteration loop: dispatches review agents (sequential or parallel),
/// merges findings, runs acceptance criteria checks, and sends fix prompts.
/// Extracted from <see cref="AgentPhaseExecutor"/> to reduce nesting and eliminate goto patterns.
/// </summary>
internal class CodeReviewOrchestrator
{
    private readonly Serilog.ILogger _logger;

    internal CodeReviewOrchestrator(Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Runs the review iteration loop. Each iteration dispatches review agents, collects findings,
    /// and decides whether to send a fix prompt and continue, exit early, or skip.
    /// </summary>
    /// <remarks>
    /// The method returns when the loop exits — either all iterations are exhausted, or an early-exit
    /// decision is made (no findings, or warnings-only with fix prompt sent). This replaces the
    /// <c>goto exitLoop</c> pattern that was previously used in the inlined loop.
    /// </remarks>
    // NOTE: Add ArgumentNullException.ThrowIfNull for `context` and `agents` parameters to match constructor validation pattern
    internal async Task RunReviewLoopAsync(
        AgentPhaseContext context,
        IReadOnlyList<ReviewAgentConfig> agents,
        int maxIterations,
        bool skipFixPrompt,
        bool useParallel,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;

        for (var i = 0; i < maxIterations; i++)
        {
            // The Activity must span the entire iteration (agents + fix prompt), not just the setup call.
            // We own the lifetime here and dispose it at the end of the loop body.
            using var iterationActivity = SetupIterationTelemetry(context, run, i, maxIterations, useParallel);

            AnnounceIterationStart(context, agents, i, maxIterations, useParallel);

            // Re-compute diff artifacts every iteration (fix agent may have committed since last iteration)
            await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, _logger, ct);

            // Delete consolidated findings from prior iteration (hygiene — prevents accidental prior-finding influence)
            DeleteConsolidatedFindings(run);

            var iterationFindings = new System.Text.StringBuilder();
            var iterationCriticalCount = 0;
            var acceptanceInjectedCount = 0;
            var agentsRun = new List<string>();

            try
            {
                // The acceptance criteria check reads the same code as the reviewers, in a session and with an
                // output file of its own, so where the reviewers run in parallel it runs next to them.
                var acceptanceTask = StartAcceptanceCriteriaTaskIfParallel(context, config, useParallel, ct);
                var dispatchTask = DispatchReviewAgentsAsync(
                    context, agents, i, useParallel, iterationFindings, agentsRun, ct);
                await Task.WhenAll(dispatchTask, (Task?)acceptanceTask ?? Task.CompletedTask);

                var (dispatchCriticalCount, crashedCount) = await dispatchTask;
                iterationCriticalCount = dispatchCriticalCount;

                run.CodeReviewAgentsRun = agentsRun;
                var iterationFindingsText = iterationFindings.ToString();
                run.CodeReviewIterationsCompleted++;

                if (await HandleAllAgentsCrashAsync(context, run, i, agentsRun, crashedCount, acceptanceTask))
                    return;

                // Run acceptance criteria check on every iteration so the report reflects current code state
                (acceptanceInjectedCount, iterationFindingsText) = await ApplyAcceptanceCriteriaAsync(
                    context, config, acceptanceTask, iterationFindings, ct);
                iterationCriticalCount += acceptanceInjectedCount;

                // NOTE: [UX-16] CodeReview*Count fields are cumulative across iterations — per-iteration counters deferred to separate issue
                context.Callbacks.EmitOutputLine($"📝 Code review: {run.CodeReviewCriticalCount} critical, {run.CodeReviewWarningCount} warning, {run.CodeReviewSuggestionCount} suggestion");

                var decision = AgentPhaseExecutor.DetermineFixPromptAction(skipFixPrompt, config.CodeReview.FixPrompt, iterationCriticalCount, iterationFindingsText);
                var shouldContinue = await HandleIterationDecisionAsync(context, decision, i, iterationFindingsText, config, run, ct);
                await RecheckAcceptanceAfterFinalFixIfNeededAsync(context, decision, acceptanceInjectedCount, i, maxIterations, ct);

                if (!shouldContinue)
                    return;
            }
            catch (OperationCanceledException) when (context.OrchestratorCts?.IsCancellationRequested == true)
            {
                run.CodeReviewAgentsRun = agentsRun;
                throw;
            }
            catch (Exception ex)
            {
                run.CodeReviewAgentsRun = agentsRun;
                RecordIterationFailure(context, ex, i);
                break;
            }
        }
    }

    /// <summary>
    /// Starts the acceptance criteria task up front when the check is enabled and the reviewers run in
    /// parallel, so it can run next to them. Returns null otherwise.
    /// </summary>
    private Task<AgentResult?>? StartAcceptanceCriteriaTaskIfParallel(
        AgentPhaseContext context,
        PipelineConfiguration config,
        bool useParallel,
        CancellationToken ct)
    {
        return config.AcceptanceCriteriaEnabled && useParallel
            ? ExecuteAcceptanceCriteriaSafeAsync(context, ct)
            : null;
    }

    /// <summary>
    /// Applies the acceptance criteria check for this iteration: reuses the parallel task when one was
    /// started, otherwise runs the check now, injects non-compliant criteria as CRITICAL findings, and
    /// returns the injected count with the updated findings text.
    /// </summary>
    private async Task<(int injectedCount, string findingsText)> ApplyAcceptanceCriteriaAsync(
        AgentPhaseContext context,
        PipelineConfiguration config,
        Task<AgentResult?>? acceptanceTask,
        System.Text.StringBuilder iterationFindings,
        CancellationToken ct)
    {
        var iterationFindingsText = iterationFindings.ToString();
        var injectedCount = 0;

        if (config.AcceptanceCriteriaEnabled)
        {
            var acceptanceResult = acceptanceTask is not null
                ? await acceptanceTask
                : await ExecuteAcceptanceCriteriaSafeAsync(context, ct);
            injectedCount = await InjectAcceptanceCriteriaFindingsAsync(context, acceptanceResult, iterationFindings, ct);
            iterationFindingsText = iterationFindings.ToString();
        }

        return (injectedCount, iterationFindingsText);
    }

    /// <summary>
    /// Runs the acceptance criteria check once more after the final iteration's fix.
    /// </summary>
    private async Task RecheckAcceptanceAfterFinalFixIfNeededAsync(
        AgentPhaseContext context,
        AgentPhaseExecutor.FixPromptDecision decision,
        int acceptanceInjectedCount,
        int iteration,
        int maxIterations,
        CancellationToken ct)
    {
        if (decision == AgentPhaseExecutor.FixPromptDecision.SendFixAndContinue
            && acceptanceInjectedCount > 0
            && iteration == maxIterations - 1)
        {
            await RecheckAcceptanceCriteriaAfterFinalFixAsync(context, ct);
        }
    }

    /// <summary>
    /// Logs a failed review iteration, records it in chat history and notifies the UI.
    /// </summary>
    private void RecordIterationFailure(AgentPhaseContext context, Exception ex, int i)
    {
        var run = context.Run;
        _logger.Warning(ex, "Pipeline {RunId} code review iteration {Iteration} failed, skipping remaining reviews",
            run.RunId, i + 1);
        run.ChatHistory.Enqueue(new ChatEntry
        {
            Role = ChatRole.System,
            Content = $"Code review iteration {i + 1} failed: {ex.Message}"
        });
        context.Callbacks.NotifyChange();
    }

    /// <summary>
    /// Handles the all-agents-crashed guard. When every dispatched agent failed, emits a warning
    /// and returns true to signal the caller should return early. Otherwise returns false.
    /// </summary>
    private async Task<bool> HandleAllAgentsCrashAsync(
        AgentPhaseContext context,
        PipelineRun run,
        int i,
        List<string> agentsRun,
        int crashedCount,
        Task<AgentResult?>? acceptanceTask)
    {
        // All-agents-crashed guard: when every dispatched agent failed (crashed), emit a
        // distinguishable Warning and exit early. This prevents the all-crash scenario from
        // being silently treated as legitimately clean code (NoFindingsBreak).
        // Uses return (not break) to skip remaining iterations — a structural crash is
        // unlikely to resolve in subsequent iterations.
        // NOTE: [WARNING] The condition `crashedCount == agentsRun.Count` relies on agentsRun being
        // populated unconditionally (including for failed agents) inside DispatchReviewAgentsAsync.
        // If a future refactor changes agentsRun to exclude failed agents (to match CodeReviewAgentFindings
        // semantics), both sides of the comparison would be 0 for an all-crash case and the guard would
        // never fire. The issue's suggested approach used `!run.CodeReviewAgentFindings.Keys.Any(k =>
        // agentsRun.Contains(k))` as a more robust discriminator. Consider aligning with that pattern.
        // NOTE: [WARNING] This guard only fires when ALL agents crash. A partial-crash scenario where some
        // agents crash and some succeed with zero findings still exits via DetermineFixPromptAction →
        // NoFindingsBreak with no crash signal — indistinguishable from legitimately clean code. This is
        // within scope per issue #2660 (only "all agents crash" is required), but the silent path for
        // partial failures remains. Track as a separate improvement.
        if (crashedCount != agentsRun.Count || agentsRun.Count == 0)
            return false;

        run.CodeReviewAllAgentsFailed = true;
        _logger.Warning(
            "Pipeline {RunId} code review iteration {Iteration}: all {AgentCount} agents failed — findings unavailable",
            run.RunId, i + 1, agentsRun.Count);
        context.Callbacks.EmitOutputLine(
            $"⚠️ Code review iteration {i + 1}: all review agents failed — no findings produced");
        context.Callbacks.NotifyChange();
        if (acceptanceTask is not null && await acceptanceTask is { } unusedAcceptanceResult)
            run.AccumulateTokenUsage(unusedAcceptanceResult, phase: "acceptance_criteria");
        return true;
    }

    /// <summary>
    /// Starts the OpenTelemetry Activity for this review iteration and sets initial tags/state.
    /// The caller is responsible for disposing the returned Activity at the end of the iteration,
    /// so that all child spans (agent execution, fix prompt) are recorded inside it.
    /// </summary>
    private System.Diagnostics.Activity? SetupIterationTelemetry(AgentPhaseContext context, PipelineRun run, int i, int maxIterations, bool useParallel)
    {
        var iterationActivity = PipelineTelemetry.ActivitySource.StartActivity("CodeReview.Iteration");
        iterationActivity?.SetTag("pipeline.run_id", run.RunId);
        iterationActivity?.SetTag("pipeline.issue", run.IssueIdentifier);
        iterationActivity?.SetTag("code_review.iteration", i + 1);
        iterationActivity?.SetTag("code_review.max_iterations", maxIterations);
        iterationActivity?.SetTag("code_review.parallel", useParallel);

        run.CodeReviewIterationInProgress = i + 1;
        context.Callbacks.TransitionTo(PipelineStep.ReviewingCode);
        _logger.Information("Pipeline {RunId} starting code review iteration {Iteration}/{MaxIterations}",
            run.RunId, i + 1, maxIterations);

        return iterationActivity;
    }

    /// <summary>
    /// Emits the iteration-start output line and chat history entry, then notifies the UI.
    /// </summary>
    private static void AnnounceIterationStart(
        AgentPhaseContext context, IReadOnlyList<ReviewAgentConfig> agents, int i, int maxIterations, bool useParallel)
    {
        var agentNames = string.Join(", ", agents.Select(a => a.Name));
        context.Callbacks.EmitOutputLine(useParallel
            ? $"🔍 Starting code review iteration {i + 1}/{maxIterations} — parallel (agents: {agentNames})"
            : $"🔍 Starting code review iteration {i + 1}/{maxIterations} (agents: {agentNames})");

        context.Run.ChatHistory.Enqueue(new ChatEntry
        {
            Role = ChatRole.System,
            Content = $"Code review iteration {i + 1}/{context.Config.CodeReview.MaxIterations} starting{(useParallel ? " (parallel)" : "")}..."
        });
        context.Callbacks.NotifyChange();
    }

    private static void DeleteConsolidatedFindings(PipelineRun run)
    {
        var consolidatedFindingsPath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.ReviewFindingsFilePath);
        if (File.Exists(consolidatedFindingsPath))
            File.Delete(consolidatedFindingsPath);
    }

    private async Task<(int criticalCount, int crashCount)> DispatchReviewAgentsAsync(
        AgentPhaseContext context,
        IReadOnlyList<ReviewAgentConfig> agents,
        int iterationIndex,
        bool useParallel,
        System.Text.StringBuilder iterationFindings,
        List<string> agentsRun,
        CancellationToken ct)
    {
        if (useParallel)
            return await ExecuteReviewAgentsParallelAsync(context, agents, iterationIndex, iterationFindings, agentsRun, ct);
        else
            return await ExecuteReviewAgentsSequentialAsync(context, agents, iterationIndex, iterationFindings, agentsRun, ct);
    }

    /// <summary>
    /// Processes the fix prompt decision for one iteration.
    /// Returns false when the loop should exit early, true to continue.
    /// </summary>
    private async Task<bool> HandleIterationDecisionAsync(
        AgentPhaseContext context, AgentPhaseExecutor.FixPromptDecision decision,
        int i, string iterationFindingsText, PipelineConfiguration config, PipelineRun run, CancellationToken ct)
    {
        switch (decision)
        {
            case AgentPhaseExecutor.FixPromptDecision.SendFixAndContinue:
                _logger.Information("Pipeline {RunId} code review iteration {Iteration}: CRITICAL findings detected, sending fix prompt",
                    run.RunId, i + 1);
                context.Callbacks.EmitOutputLine($"📝 Code review: critical findings — sending fix prompt");
                await SendFixPromptAsync(context, i, iterationFindingsText,
                    $"[Code review fix {i + 1}/{config.CodeReview.MaxIterations}] Applied CRITICAL fixes", "fix_critical", ct);
                return true;

            case AgentPhaseExecutor.FixPromptDecision.SendFixAndBreak:
                _logger.Information("Pipeline {RunId} code review iteration {Iteration}: no CRITICAL findings but warnings present, sending fix prompt then exiting",
                    run.RunId, i + 1);
                context.Callbacks.EmitOutputLine($"📝 Code review: no critical findings, applying warning fixes then completing review");
                await SendWarningsFixPromptAsync(context, run, config, i, iterationFindingsText,
                    $"[Code review fix {i + 1}/{config.CodeReview.MaxIterations}] Applied WARNING fixes (TODO comments)", ct);
                return false; // Exit the loop

            case AgentPhaseExecutor.FixPromptDecision.NoFindingsBreak:
                _logger.Information("Pipeline {RunId} code review iteration {Iteration}: no critical or warning findings, exiting review loop",
                    run.RunId, i + 1);
                return false; // Exit the loop — re-reviewing won't produce different results

            default: // Skip
                return true;
        }
    }

    /// <summary>
    /// Reads the acceptance criteria check's report and injects non-compliant criteria as CRITICAL findings.
    /// Returns the number of additional critical findings injected.
    /// </summary>
    // NOTE: Add targeted unit tests for InjectAcceptanceCriteriaFindingsAsync branching logic
    // (acResult null, no criteria, no non-compliant criteria). Currently only covered at integration level.
    private async Task<int> InjectAcceptanceCriteriaFindingsAsync(
        AgentPhaseContext context,
        AgentResult? acResult,
        System.Text.StringBuilder iterationFindings,
        CancellationToken ct)
    {
        var run = context.Run;
        if (acResult is null)
            return 0;

        run.AccumulateTokenUsage(acResult, phase: "acceptance_criteria");
        run.AcceptanceCriteriaReport = await AcceptanceCriteriaParser.ParseAsync(
            run.WorkspacePath!, _logger, ct) ?? run.AcceptanceCriteriaReport;

        // Inject non-compliant criteria as CRITICAL findings so the fix agent addresses them
        if (run.AcceptanceCriteriaReport is not { Criteria.Count: > 0 })
            return 0;

        var nonCompliant = run.AcceptanceCriteriaReport.Criteria
            .Where(c => c.Status == CriterionStatus.NonCompliant)
            .ToList();

        if (nonCompliant.Count == 0)
            return 0;

        _logger.Information(
            "Pipeline {RunId} injecting {Count} non-compliant acceptance criteria as CRITICAL findings",
            run.RunId, nonCompliant.Count);
        context.Callbacks.EmitOutputLine($"📋 Acceptance criteria: {nonCompliant.Count} non-compliant → injected as CRITICAL");

        if (iterationFindings.Length > 0)
            iterationFindings.AppendLine("--- Agent: AcceptanceCriteria ---");

        foreach (var criterion in nonCompliant)
        {
            var reasoning = criterion.Reasoning ?? "No reasoning provided";
            iterationFindings.AppendLine($"[CRITICAL] — Acceptance criterion not met: \"{criterion.Criterion}\". {reasoning}");
        }

        run.AddCodeReviewCounts(nonCompliant.Count, 0, 0);
        return nonCompliant.Count;
    }

    /// <summary>
    /// Runs the acceptance criteria check once more after the final iteration's fix, so the PR body shows the
    /// state of the code that ships. Sends no fix prompt and adds no CRITICAL count.
    /// </summary>
    private async Task RecheckAcceptanceCriteriaAfterFinalFixAsync(AgentPhaseContext context, CancellationToken ct)
    {
        var run = context.Run;

        // The fix agent changed the code, so the diff artifacts are stale.
        await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, _logger, ct);

        // Delete the previous report: a re-check that writes no file would otherwise re-read the old one and
        // look like a fresh report.
        var acceptanceCriteriaPath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.AcceptanceCriteriaFilePath);
        if (File.Exists(acceptanceCriteriaPath))
            File.Delete(acceptanceCriteriaPath);

        _logger.Information("Pipeline {RunId} re-checking acceptance criteria after the final fix", run.RunId);
        context.Callbacks.EmitOutputLine("📋 Re-checking acceptance criteria after the final fix...");

        var result = await ExecuteAcceptanceCriteriaSafeAsync(context, ct);
        if (result is null)
            return;

        run.AccumulateTokenUsage(result, phase: "acceptance_criteria");

        var report = await AcceptanceCriteriaParser.ParseAsync(run.WorkspacePath!, _logger, ct);
        if (report is null)
        {
            _logger.Warning("Pipeline {RunId} acceptance criteria re-check wrote no valid report, keeping the previous one", run.RunId);
        }
        else
        {
            run.AcceptanceCriteriaReport = report;
            var nonCompliantCount = report.Criteria.Count(c => c.Status == CriterionStatus.NonCompliant);
            _logger.Information("Pipeline {RunId} acceptance criteria re-check: {Count} non-compliant", run.RunId, nonCompliantCount);
            context.Callbacks.EmitOutputLine($"📋 Acceptance criteria after the final fix: {nonCompliantCount} non-compliant");
        }

        context.Callbacks.NotifyChange();
    }

    /// <summary>
    /// Writes review findings to the workspace file, builds and executes the fix prompt,
    /// and records the fix action to chat history.
    /// </summary>
    private async Task SendFixPromptAsync(
        AgentPhaseContext context,
        int iterationIndex,
        string iterationFindingsText,
        string fixDescription,
        string phase,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;

        // Write concatenated findings from all agents to the file so the fix agent can read it
        var findingsFileForFix = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.ReviewFindingsFilePath);
        await File.WriteAllTextAsync(findingsFileForFix, iterationFindingsText, ct);

        var fixPrompt = PromptBuilder.BuildFixPrompt(config.CodeReview.FixPrompt!);
        fixPrompt = EpicScopeText.Append(fixPrompt, EpicScopeText.ForWork(run));
        _logger.Debug("Pipeline {RunId} fix prompt (iteration {Iteration}):\n{Prompt}", run.RunId, iterationIndex + 1, fixPrompt);

        await AgentPhaseExecutor.ExecuteAgentAndRecordAsync(
            new AgentExecutionRequest
            {
                AgentProvider = context.AgentProvider,
                Prompt = fixPrompt,
                Run = run,
                Config = config,
                Description = $"Code review fix agent (iteration {iterationIndex + 1})",
                Logger = _logger,
                EnvironmentVariables = context.InjectedSecrets,
                Phase = phase
            },
            context.Callbacks, ct,
            recordOutputToHistory: false,
            resumeSessionId: run.CodegenSessionId);

        run.ChatHistory.Enqueue(new ChatEntry
        {
            Role = ChatRole.Agent,
            Content = fixDescription
        });
        context.Callbacks.NotifyChange();
    }

    /// <summary>
    /// Writes review findings to the workspace file and runs the warnings-only fix in a fresh session
    /// (not the code generation session), then records the fix action to chat history.
    /// Non-cancellation failures are logged and recorded so the review loop continues.
    /// </summary>
    private async Task SendWarningsFixPromptAsync(
        AgentPhaseContext context,
        PipelineRun run,
        PipelineConfiguration config,
        int iterationIndex,
        string iterationFindingsText,
        string fixDescription,
        CancellationToken ct)
    {
        var findingsFileForFix = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.ReviewFindingsFilePath);
        await File.WriteAllTextAsync(findingsFileForFix, iterationFindingsText, ct);

        var fixPrompt = PromptBuilder.BuildWarningsFixPrompt(config.CodeReview.FixPrompt!, addNoteComments: context.ReviewScope is null);
        fixPrompt = EpicScopeText.Append(fixPrompt, EpicScopeText.ForWork(run));
        _logger.Debug("Pipeline {RunId} warnings fix prompt (iteration {Iteration}):\n{Prompt}", run.RunId, iterationIndex + 1, fixPrompt);

        var description = $"Code review warnings fix agent (iteration {iterationIndex + 1})";
        run.ChangedBySeparateAgent = true; // set first: a failed agent may still have changed files
        try
        {
            await AgentPhaseExecutor.ExecuteAgentRawAsync(
                new AgentExecutionRequest
                {
                    AgentProvider = context.AgentProvider,
                    Prompt = fixPrompt,
                    Run = run,
                    Config = config,
                    Description = description,
                    Logger = _logger,
                    Phase = "fix_warnings",
                    UseLightTier = true,
                    OnChange = context.Callbacks.NotifyChange,
                    OnOutputLine = line => context.Callbacks.EmitOutputLine(line),
                    EnvironmentVariables = context.InjectedSecrets,
                    ReportStallEvent = AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent)
                },
                ct);
            await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, _logger, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} {Description} failed", run.RunId, description);
            run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.System, Content = $"Agent error during {description}: {ex.Message}" });
        }

        run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.Agent, Content = fixDescription });
        context.Callbacks.NotifyChange();
    }

    /// <summary>
    /// Merges a single successful review agent result into the shared accumulation state:
    /// token usage, severity counts, findings text, agent findings dictionary, log, and chat history.
    /// Returns the agent's critical finding count for caller accumulation.
    /// </summary>
    /// <remarks>
    /// Callers are responsible for <c>agentsRun.Add</c> (placement differs between sequential/parallel)
    /// and <c>context.Callbacks.NotifyChange()</c> (per-agent in sequential, once-after-loop in parallel).
    /// </remarks>
    private int MergeReviewAgentResult(
        AgentPhaseContext context,
        ReviewAgentConfig agent,
        ReviewAgentResult result,
        int iterationIndex,
        System.Text.StringBuilder iterationFindings)
    {
        var run = context.Run;
        var config = context.Config;

        run.AccumulateTokenUsage(result.AgentResult, phase: $"review_{agent.Name}");
        run.AddCodeReviewCounts(result.Severity.Critical, result.Severity.Warning, result.Severity.Suggestion);

        if (!string.IsNullOrEmpty(result.FindingsText))
        {
            if (iterationFindings.Length > 0)
                iterationFindings.AppendLine($"--- Agent: {agent.Name} ---");
            iterationFindings.AppendLine(result.FindingsText);
            run.CodeReviewAgentFindings[agent.Name] = result.FindingsText;
        }

        _logger.Information(
            "Pipeline {RunId} review agent '{AgentName}' (iteration {Iteration}) completed with exit code {ExitCode}. " +
            "CodeReviewFindings: {Critical} critical, {Warning} warning, {Suggestion} suggestion",
            run.RunId, agent.Name, iterationIndex + 1, result.AgentResult.ExitCode,
            result.Severity.Critical, result.Severity.Warning, result.Severity.Suggestion);

        run.ChatHistory.Enqueue(new ChatEntry
        {
            Role = ChatRole.Agent,
            Content = $"[Code review {iterationIndex + 1}/{config.CodeReview.MaxIterations} — {agent.Name}] " +
                      (result.AgentResult.OutputLines.Count > 0
                          ? string.Join(Environment.NewLine, result.AgentResult.OutputLines.TakeLast(PipelineConstants.OutputTailLineCount))
                          : PipelineConstants.NoOutputFallback)
        });

        return result.Severity.Critical;
    }

    /// <summary>
    /// Executes review agents sequentially (original behavior).
    /// Used for Kiro CLI or when parallel review is disabled.
    /// Returns a tuple of (criticalCount, crashCount) for this iteration.
    /// </summary>
    private async Task<(int criticalCount, int crashCount)> ExecuteReviewAgentsSequentialAsync(
        AgentPhaseContext context,
        IReadOnlyList<ReviewAgentConfig> agents,
        int iterationIndex,
        System.Text.StringBuilder iterationFindings,
        List<string> agentsRun,
        CancellationToken ct)
    {
        var run = context.Run;
        var criticalCount = 0;
        var crashCount = 0;

        for (var a = 0; a < agents.Count; a++)
        {
            var agent = agents[a];
            _logger.Information("Pipeline {RunId} iteration {Iteration}: running review agent '{AgentName}' ({AgentIndex}/{AgentCount})",
                run.RunId, iterationIndex + 1, agent.Name, a + 1, agents.Count);

            run.ChatHistory.Enqueue(new ChatEntry
            {
                Role = ChatRole.System,
                Content = $"Review agent '{agent.Name}' ({a + 1}/{agents.Count}) starting..."
            });
            context.Callbacks.NotifyChange();

            var result = await ExecuteSingleReviewAgentSafeAsync(context, agent, iterationIndex, ct);
            agentsRun.Add(agent.Name); // unconditional — records even crashed agents, matching parallel path behavior

            if (result.Failed)
            {
                run.AccumulateTokenUsage(result.AgentResult, phase: $"review_{agent.Name}");
                crashCount++;
                _logger.Warning("Pipeline {RunId} sequential review agent '{AgentName}' failed: {Error}",
                    run.RunId, agent.Name, result.Error);
                run.ChatHistory.Enqueue(new ChatEntry
                {
                    Role = ChatRole.System,
                    Content = $"Review agent '{agent.Name}' failed: {result.Error}"
                });
                context.Callbacks.NotifyChange();
                continue;
            }

            criticalCount += MergeReviewAgentResult(context, agent, result, iterationIndex, iterationFindings);
            context.Callbacks.NotifyChange();
        }

        return (criticalCount, crashCount);
    }

    /// <summary>
    /// Executes review agents in parallel (OpenCode only).
    /// Each agent runs in its own fresh session since UseResume=false creates
    /// independent server-side sessions via the OpenCode HTTP API.
    /// Returns a tuple of (criticalCount, crashCount) for this iteration.
    /// </summary>
    private async Task<(int criticalCount, int crashCount)> ExecuteReviewAgentsParallelAsync(
        AgentPhaseContext context,
        IReadOnlyList<ReviewAgentConfig> agents,
        int iterationIndex,
        System.Text.StringBuilder iterationFindings,
        List<string> agentsRun,
        CancellationToken ct)
    {
        var run = context.Run;

        _logger.Information(
            "Pipeline {RunId} iteration {Iteration}: launching {AgentCount} review agents in parallel (provider={ProviderType})",
            run.RunId, iterationIndex + 1, agents.Count, context.AgentProvider.ProviderType);
        context.Callbacks.EmitOutputLine($"⚡ Running {agents.Count} review agents in parallel...");

        var sw = Stopwatch.StartNew();

        // Launch all agents concurrently
        var tasks = agents.Select(agent => ExecuteSingleReviewAgentSafeAsync(context, agent, iterationIndex, ct)).ToList();
        var results = await Task.WhenAll(tasks);

        sw.Stop();
        var successCount = results.Count(r => !r.Failed);
        var failedCount = results.Count(r => r.Failed);
        _logger.Information(
            "Pipeline {RunId} iteration {Iteration}: parallel review completed in {Duration}s — {SuccessCount} succeeded, {FailedCount} failed",
            run.RunId, iterationIndex + 1, sw.Elapsed.TotalSeconds.ToString("F1"), successCount, failedCount);

        // Merge results sequentially (deterministic ordering by agent index)
        var localCriticalCount = 0;
        var crashCount = 0;
        for (var a = 0; a < agents.Count; a++)
        {
            var agent = agents[a];
            var result = results[a];

            agentsRun.Add(agent.Name);

            if (result.Failed)
            {
                // NOTE: [WARNING] This AccumulateTokenUsage call is not exercised by any test.
                // SupportsParallelExecution is hardcoded to false in the test class constructor, so
                // all three new tests (issue #3649) run through the sequential dispatcher only. A
                // regression that removes or misplaces this call in the parallel path would go
                // undetected. Add a parallel-path test with SupportsParallelExecution = true and a
                // non-zero-exit agent that has a non-null Usage to cover this branch.
                run.AccumulateTokenUsage(result.AgentResult, phase: $"review_{agent.Name}");
                crashCount++;
                _logger.Warning("Pipeline {RunId} parallel review agent '{AgentName}' failed: {Error}",
                    run.RunId, agent.Name, result.Error);
                run.ChatHistory.Enqueue(new ChatEntry
                {
                    Role = ChatRole.System,
                    Content = $"Review agent '{agent.Name}' failed: {result.Error}"
                });
                continue;
            }

            localCriticalCount += MergeReviewAgentResult(context, agent, result, iterationIndex, iterationFindings);
        }

        context.Callbacks.NotifyChange();

        return (localCriticalCount, crashCount);
    }

    /// <summary>
    /// Executes the acceptance criteria compliance agent in isolation.
    /// Returns the AgentResult for token accumulation, or null on failure.
    /// Never throws — failures are logged and result in a null report.
    /// </summary>
    private async Task<AgentResult?> ExecuteAcceptanceCriteriaSafeAsync(
        AgentPhaseContext context, CancellationToken ct)
    {
        try
        {
            var run = context.Run;
            var config = context.Config;

            _logger.Information("Pipeline {RunId} launching acceptance criteria compliance check", run.RunId);
            context.Callbacks.EmitOutputLine("📋 Launching acceptance criteria compliance check...");

            var prompt = PromptBuilder.BuildAcceptanceCriteriaPrompt(config.AcceptanceCriteriaPrompt, linkedIssuesAreContext: run.RunType == PipelineRunType.Implementation && run.LinkedIssueContexts is { Count: > 0 });

            var agentResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
                new AgentMonitorContext(context.AgentProvider, run, config, "Acceptance criteria compliance", context.Callbacks.NotifyChange, _logger),
                new AgentRequest
                {
                    Prompt = prompt,
                    WorkspacePath = run.WorkspacePath!,
                    Timeout = config.AgentTimeout,
                    UseResume = false
                },
                line => context.Callbacks.EmitOutputLine($"[AcceptanceCriteria] {line}"),
                reportStallEvent: AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent),
                phase: "code_review",
                ct: ct);

            _logger.Information(
                "Pipeline {RunId} acceptance criteria check completed with exit code {ExitCode}",
                run.RunId, agentResult.ExitCode);

            return agentResult;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Propagate cancellation
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} acceptance criteria check failed, skipping", context.Run.RunId);
            return null;
        }
    }

    /// <summary>
    /// Wraps <see cref="ExecuteSingleReviewAgentAsync"/> with exception handling for fault isolation.
    /// Returns a failed result instead of throwing, so one agent failure doesn't cancel the remaining agents.
    /// Used by both the sequential and parallel paths.
    /// </summary>
    private async Task<ReviewAgentResult> ExecuteSingleReviewAgentSafeAsync(
        AgentPhaseContext context, ReviewAgentConfig agent, int iterationIndex, CancellationToken ct)
    {
        try
        {
            return await ExecuteSingleReviewAgentAsync(context, agent, iterationIndex, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Propagate cancellation — all agents should stop
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} review agent '{AgentName}' threw exception (iteration {IterationIndex})",
                context.Run.RunId, agent.Name, iterationIndex + 1);
            return ReviewAgentResult.Failure(ex.Message);
        }
    }

    /// <summary>
    /// Executes a single review agent and returns its result.
    /// Shared by both sequential and parallel paths.
    /// </summary>
    private async Task<ReviewAgentResult> ExecuteSingleReviewAgentAsync(
        AgentPhaseContext context, ReviewAgentConfig agent, int iterationIndex, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("CodeReview.Agent");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        activity?.SetTag("code_review.agent_name", agent.Name);
        activity?.SetTag("code_review.iteration", iterationIndex + 1);

        using var _logCtxAgent = LogContext.PushProperty("ReviewAgentName", agent.Name);
        using var _logCtxIter = LogContext.PushProperty("ReviewIteration", iterationIndex + 1);

        var run = context.Run;
        var config = context.Config;

        _logger.Information("Pipeline {RunId} iteration {Iteration}: starting review agent '{AgentName}'",
            run.RunId, iterationIndex + 1, agent.Name);

        var agentFindingsRelativePath = AgentWorkspacePaths.GetReviewFindingsFilePath(agent.Name);
        var findingsFilePath = Path.Combine(run.WorkspacePath!, agentFindingsRelativePath);
        if (File.Exists(findingsFilePath))
            File.Delete(findingsFilePath);

        var reviewPrompt = PromptBuilder.BuildReviewPrompt(agent.Prompt, context.Issue, context.ParsedIssue, agentFindingsRelativePath, inlineCommentsEnabled: config.CodeReview.InlineComments.Enabled, hasLinkedPr: run.LinkedPullRequest is not null, imageCount: context.DownloadedImages?.Count ?? 0);
        if (context.ReviewScope is not null)
            reviewPrompt += Environment.NewLine + Environment.NewLine + PromptBuilder.BuildReviewScopeSection(agent.Name);
        reviewPrompt = EpicScopeText.Append(reviewPrompt, EpicScopeText.ForReview(run));
        _logger.Debug("Pipeline {RunId} review prompt (iteration {Iteration}, agent '{AgentName}'):\n{Prompt}", run.RunId, iterationIndex + 1, agent.Name, reviewPrompt);
        activity?.SetTag("pipeline.prompt_length_chars", reviewPrompt.Length);

        var reviewResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(context.AgentProvider, run, config, $"Code review agent '{agent.Name}'", context.Callbacks.NotifyChange, _logger),
            new AgentRequest
            {
                Prompt = reviewPrompt,
                WorkspacePath = run.WorkspacePath!,
                Timeout = config.AgentTimeout,
                UseResume = false,
                ImagePaths = context.Config.EnableNativeImageParts
                    ? context.DownloadedImages?.Select(d => d.LocalPath).ToList()
                    : null
            },
            line => context.Callbacks.EmitOutputLine($"[{agent.Name}] {line}"),
            reportStallEvent: AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent),
            phase: "code_review",
            ct: ct);

        if (reviewResult.ExitCode != 0)
        {
            var tailLines = reviewResult.OutputLines.TakeLast(20);
            _logger.Warning(
                "Pipeline {RunId} review agent '{AgentName}' (iteration {Iteration}) exited with code {ExitCode}. Last output:\n{Output}",
                run.RunId, agent.Name, iterationIndex + 1, reviewResult.ExitCode,
                string.Join(Environment.NewLine, tailLines));
            activity?.SetStatus(ActivityStatusCode.Error, $"Exit code {reviewResult.ExitCode}");
        }

        activity?.SetTag("code_review.exit_code", reviewResult.ExitCode);

        string findingsText;
        IReadOnlyList<string> findingsLines;
        if (File.Exists(findingsFilePath))
        {
            findingsText = await File.ReadAllTextAsync(findingsFilePath, ct);
            findingsLines = findingsText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _logger.Information("Pipeline {RunId} review agent '{AgentName}' wrote findings to {FindingsFile} ({Length} chars)",
                run.RunId, agent.Name, findingsFilePath, findingsText.Length);
        }
        else
        {
            _logger.Warning("Pipeline {RunId} review agent '{AgentName}' did not write findings file at {FindingsFile}",
                run.RunId, agent.Name, findingsFilePath);
            if (reviewResult.ExitCode != 0)
            {
                activity?.SetTag("code_review.has_findings_file", false);
                return new ReviewAgentResult
                {
                    AgentResult = reviewResult,
                    FindingsText = "",
                    Severity = new SeverityCounts(0, 0, 0),
                    Error = $"exited with code {reviewResult.ExitCode} without writing a findings file"
                };
            }
            findingsText = "";
            findingsLines = Array.Empty<string>();
        }

        var severityCounts = CodeReview.SeverityParser.Parse(findingsLines);

        activity?.SetTag("code_review.findings_critical", severityCounts.Critical);
        activity?.SetTag("code_review.findings_warning", severityCounts.Warning);
        activity?.SetTag("code_review.findings_suggestion", severityCounts.Suggestion);
        activity?.SetTag("code_review.has_findings_file", File.Exists(findingsFilePath));

        return new ReviewAgentResult
        {
            AgentResult = reviewResult,
            FindingsText = findingsText,
            Severity = severityCounts
        };
    }

    /// <summary>Result of a single review agent execution.</summary>
    private sealed class ReviewAgentResult
    {
        public required AgentResult AgentResult { get; init; }
        public required string FindingsText { get; init; }
        public required SeverityCounts Severity { get; init; }
        public string? Error { get; init; }
        public bool Failed => Error is not null;

        public static ReviewAgentResult Failure(string error) => new()
        {
            AgentResult = new AgentResult { ExitCode = -1, OutputLines = [] },
            FindingsText = "",
            Severity = new SeverityCounts(0, 0, 0),
            Error = error
        };
    }
}
