using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using KiroCliLib.Core;

namespace CodingAgent.Pipeline.Services;

public partial class AgentPhaseExecutor
{
    /// <summary>
    /// Executes the code generation phase with stall monitoring.
    /// Returns true if the pipeline should continue to quality gates, false if it should stop (already failed).
    /// </summary>
    public async Task<bool> ExecuteCodeGenerationAsync(
        AgentPhaseContext context,
        CancellationToken ct,
        string? promptOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var run = context.Run;
        var config = context.Config;
        context.Callbacks.TransitionTo(PipelineStep.GeneratingCode);
        try
        {
            var prompt = promptOverride
                ?? PromptBuilder.BuildPrompt(config.ImplementationPrompt, context.Issue, context.ParsedIssue, imageCount: context.DownloadedImages?.Count ?? 0, hasLinkedIssues: context.Run.LinkedIssueContexts is { Count: > 0 });
            if (run.BaselineFailureDetails is { Count: > 0 } details)
                prompt += "\n\n" + PromptBuilder.BuildBaselineFailureSection(details);
            prompt = EpicScopeText.Append(prompt, EpicScopeText.ForWork(run));
            _logger.Debug("Pipeline {RunId} implementation prompt:\n{Prompt}", run.RunId, prompt);
            Activity.Current?.SetTag("pipeline.prompt_length_chars", prompt.Length);

            var agentResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
                new AgentMonitorContext(context.AgentProvider, run, config, "Code generation agent", context.Callbacks.NotifyChange, _logger),
                new AgentRequest
                {
                    Prompt = prompt,
                    WorkspacePath = run.WorkspacePath!,
                    Timeout = config.AgentTimeout,
                    UseResume = true,
                    ImagePaths = context.Config.EnableNativeImageParts
                        ? context.DownloadedImages?.Select(d => d.LocalPath).ToList()
                        : null,
                    EnvironmentVariables = context.InjectedSecrets
                },
                line => context.Callbacks.EmitOutputLine(line),
                reportStallEvent: BuildStallEventReporter(context.ReportPipelineRunEvent),
                phase: "codegen",
                ct: ct);

            run.AccumulateTokenUsage(agentResult, phase: "codegen");

            var outputSummary = agentResult.OutputLines.Count > 0
                ? string.Join(Environment.NewLine, agentResult.OutputLines.TakeLast(PipelineConstants.OutputTailLineCount))
                : PipelineConstants.NoOutputFallback;

            run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.Agent, Content = outputSummary });

            _logger.Information("Pipeline {RunId} initial code generation completed with exit code {ExitCode} after {Elapsed}",
                run.RunId, agentResult.ExitCode, DateTimeOffset.UtcNow - run.StartedAtOffset);

            // Capture the codegen session ID for use by fix prompts (--resume-id)
            try
            {
                run.CodegenSessionId = await context.AgentProvider.GetLatestSessionIdAsync(run.WorkspacePath!, ct);
                if (run.CodegenSessionId is not null)
                    _logger.Information("Pipeline {RunId} captured codegen session ID: {SessionId}", run.RunId, run.CodegenSessionId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex, "Pipeline {RunId} failed to capture codegen session ID", run.RunId);
            }

            await context.Callbacks.UpdateFileChangeStats(run);

            // Rejected credentials or a CLI that refused its configuration fail every later call as
            // well, so the quality gate fix loop could only spend its retries without an agent.
            if (!agentResult.Success && ProviderUnavailableException.IsPermanentProviderFailure(agentResult.ErrorCategory))
            {
                await FailForUnavailableProviderAsync(context,
                    new ProviderUnavailableException(agentResult.ErrorCategory, ProviderUnavailableException.Describe(agentResult)));
                return false;
            }

            if (agentResult.ExitCode != ExitCodes.Success)
            {
                _logger.Warning("Pipeline {RunId} agent exited with non-zero code {ExitCode}, continuing to quality gates",
                    run.RunId, agentResult.ExitCode);
                run.ChatHistory.Enqueue(new ChatEntry
                {
                    Role = ChatRole.System,
                    Content = $"Agent process exited with code {agentResult.ExitCode} after {(DateTimeOffset.UtcNow - run.StartedAtOffset):hh\\:mm\\:ss}. " +
                              $"Output lines captured: {agentResult.OutputLines.Count}. " +
                              $"The process may have stopped unexpectedly."
                });

                if (agentResult.ExitCode == ExitCodes.Timeout)
                {
                    return await RunFailure.FailAsync(new FailPhaseRequest(
                        run,
                        $"Agent timed out after {config.AgentTimeout}. Implementation is incomplete.",
                        PipelineStep.Failed, context.Callbacks, ct)
                    {
                        Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.Error)
                    });
                }

                // A provider that stayed busy through the retries ends here too; the bare exit code would not say so.
                var category = agentResult.ErrorCategory == AgentErrorCategory.None ? "" : $" ({agentResult.ErrorCategory})";
                context.ReportAgentFailure?.Invoke(
                    $"Agent exited with code {agentResult.ExitCode}{category}", FailureReason.ExitCodeFailure);
            }
        }
        catch (OperationCanceledException) when (context.OrchestratorCts?.IsCancellationRequested == true)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("Pipeline {RunId} agent timed out after {Duration}", run.RunId, config.AgentTimeout); // NOSONAR S6667 — expected timeout; the message says so
            run.ChatHistory.Enqueue(new ChatEntry
            {
                Role = ChatRole.System,
                Content = $"Agent timed out after {config.AgentTimeout}"
            });
            return await RunFailure.FailAsync(new FailPhaseRequest(
                run,
                $"Agent timed out after {config.AgentTimeout}. Implementation is incomplete.",
                PipelineStep.Failed, context.Callbacks, ct)
            {
                Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.Error)
            });
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} code generation failed", run.RunId);
            run.ChatHistory.Enqueue(new ChatEntry
            {
                Role = ChatRole.System,
                Content = $"Agent process failed: {ex.Message}."
            });

            // Fail fast if no code was generated
            await context.Callbacks.UpdateFileChangeStats(run);
            if (run.FilesChangedCount == 0)
            {
                return await RunFailure.FailAsync(new FailPhaseRequest(
                    run,
                    $"Code generation failed with no file changes: {ex.Message}",
                    PipelineStep.Failed, context.Callbacks, ct)
                {
                    Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.Error)
                });
            }

            context.ReportAgentFailure?.Invoke($"Code generation failed: {ex.Message}", FailureReason.InfrastructureFailure);
        }

        return true;
    }
}
