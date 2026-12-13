using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Handles agent execution phases: analysis, code generation (with stall monitoring),
/// and code review iterations. Extracted from PipelineOrchestrationService.
/// Split into partial classes by phase for maintainability.
/// </summary>
public partial class AgentPhaseExecutor : IAgentPhaseExecutor
{
    /// <summary>Minimum length in bytes for analysis.md to be considered valid.</summary>
    internal const int MinAnalysisLength = PipelineConstants.MinAnalysisLength;

    private readonly Serilog.ILogger _logger;

    public AgentPhaseExecutor(Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Unified agent execution helper that encapsulates the standard pattern:
    /// build AgentRequest → execute with stall monitoring → enqueue output → record to ChatHistory → handle exceptions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This helper consolidates the repeated agent execution pattern found across QualityGateExecutor retry loops,
    /// CodeReview fix agent calls, and similar sites. It handles:
    /// </para>
    /// <list type="bullet">
    /// <item>Building an <see cref="AgentRequest"/> with UseResume=true, WorkspacePath, and Timeout from config</item>
    /// <item>Executing via <see cref="AgentStallMonitor.ExecuteWithMonitoringAsync"/> with output line callback</item>
    /// <item>Enqueuing output lines to <c>run.OutputLines</c> and emitting via <c>callbacks.EmitOutputLine</c></item>
    /// <item>Recording the output summary (last 10 lines) to <c>run.ChatHistory</c></item>
    /// <item>Exception handling: rethrows <see cref="OperationCanceledException"/>, logs and records other exceptions</item>
    /// </list>
    /// <para>
    /// <b>Sites NOT consolidated into this helper:</b>
    /// </para>
    /// <list type="bullet">
    /// <item><c>AgentPhaseExecutor.CodeGeneration</c> — has unique post-execution logic: exit code inspection,
    /// timeout detection via plain OperationCanceledException (distinct from orchestrator cancellation), and fail-phase
    /// transitions that cannot be cleanly parameterized without making the helper overly complex.</item>
    /// <item><c>AgentPhaseExecutor.Analysis</c> — has its own retry loop with AnalysisIncompleteException handling
    /// and post-execution file validation that is fundamentally different from the simple execute-and-record pattern.</item>
    /// <item><c>AgentPhaseExecutor.CodeReview</c> (ExecuteFollowUpAsync, GenerateReviewSummarySafeAsync) — consolidated
    /// into <see cref="ExecuteAgentRawAsync"/> which handles the subset pattern without history recording or exception absorption.</item>
    /// </list>
    /// </remarks>
    /// <returns>The <see cref="AgentResult"/> on success, or <c>null</c> if a non-cancellation exception was caught and absorbed.</returns>
    internal static async Task<AgentResult?> ExecuteAgentAndRecordAsync(
        AgentExecutionRequest request,
        IPipelineCallbacks callbacks,
        CancellationToken ct,
        bool recordOutputToHistory = true,
        string? resumeSessionId = null)
    {
        try
        {
            var agentResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
                new AgentMonitorContext(request.AgentProvider, request.Run, request.Config, request.Description, callbacks.NotifyChange, request.Logger),
                new AgentRequest
                {
                    Prompt = request.Prompt,
                    WorkspacePath = request.Run.WorkspacePath!,
                    Timeout = request.Config.AgentTimeout,
                    UseResume = resumeSessionId is null,
                    ResumeSessionId = resumeSessionId,
                    EnvironmentVariables = request.EnvironmentVariables
                },
                line => callbacks.EmitOutputLine(line),
                reportStallEvent: request.ReportStallEvent,
                phase: request.Phase,
                ct: ct);

            request.Run.AccumulateTokenUsage(agentResult, phase: request.Phase);

            if (recordOutputToHistory)
            {
                var outputSummary = agentResult.OutputLines.Count > 0
                    ? string.Join(Environment.NewLine, agentResult.OutputLines.TakeLast(PipelineConstants.OutputTailLineCount))
                    : PipelineConstants.NoOutputFallback;
                request.Run.ChatHistory.Enqueue(new ChatEntry { Role = ChatRole.Agent, Content = outputSummary });
            }

            return agentResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            request.Logger.Warning(ex, "Pipeline {RunId} {Description} failed", request.Run.RunId, request.Description);
            request.Run.ChatHistory.Enqueue(new ChatEntry
            {
                Role = ChatRole.System,
                Content = $"Agent error during {request.Description}: {ex.Message}"
            });
            return null;
        }
    }

    /// <summary>
    /// Executes an agent prompt with stall monitoring and token accumulation, without recording
    /// output to ChatHistory or absorbing exceptions. Suitable for call sites where the caller
    /// handles output processing and exception semantics independently.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="ExecuteAgentAndRecordAsync"/>, this method:
    /// <list type="bullet">
    /// <item>Always sets <c>UseResume = false</c> (fresh prompt, no session resume)</item>
    /// <item>Forwards <see cref="AgentExecutionRequest.UseLightTier"/>, which applies because the session is fresh</item>
    /// <item>Does NOT record output to <c>run.ChatHistory</c></item>
    /// <item>Does NOT catch or absorb exceptions — all exceptions propagate to the caller</item>
    /// </list>
    /// Used by <c>ExecuteFollowUpAsync</c> and <c>GenerateReviewSummarySafeAsync</c> in the CodeReview partial.
    /// </remarks>
    internal static async Task<AgentResult> ExecuteAgentRawAsync(
        AgentExecutionRequest request,
        CancellationToken ct)
    {
        var agentResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(request.AgentProvider, request.Run, request.Config, request.Description, request.OnChange, request.Logger),
            new AgentRequest
            {
                Prompt = request.Prompt,
                WorkspacePath = request.Run.WorkspacePath!,
                Timeout = request.Config.AgentTimeout,
                UseResume = false,
                EnvironmentVariables = request.EnvironmentVariables,
                UseLightTier = request.UseLightTier
            },
            request.OnOutputLine,
            reportStallEvent: request.ReportStallEvent,
            phase: request.Phase,
            ct: ct);

        request.Run.AccumulateTokenUsage(agentResult, phase: request.Phase);
        return agentResult;
    }

    /// <summary>
    /// Unified failure helper that encapsulates the standard fail-phase pattern:
    /// set FailureReason → set CompletedAt → swap label → transition step → add to history → return false.
    /// </summary>
    private static async Task<bool> FailPhaseAsync(FailPhaseRequest request)
    {
        var run = request.Run;
        run.FailureReason = request.FailureReason;
        run.FinalLabel = request.Label;
        run.MarkCompleted();
        await request.IssueOps.SwapLabelAsync(run.IssueIdentifier, request.Label, request.Ct);
        request.Callbacks.TransitionTo(request.Step);
        await request.Callbacks.AddRunToHistoryAsync(run);
        return false;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>
    /// Builds the stall callback for <see cref="AgentStallMonitor"/>: it sends each stall
    /// <c>(phase, kind)</c> to the API as an <see cref="PipelineRunEventKind.AgentStall"/> event via
    /// <paramref name="reportAction"/> (issue #2979). Returns null when <paramref name="reportAction"/>
    /// is null (test/orchestrator path), so no server-side call is attempted.
    /// </summary>
    internal static Action<string, string>? BuildStallEventReporter(Action<PipelineRunEventReport>? reportAction) =>
        reportAction is null
            ? null
            : (phase, kind) => reportAction(new PipelineRunEventReport
            {
                Kind = PipelineRunEventKind.AgentStall,
                Stage = phase,
                Result = kind
            });

    /// <summary>
    /// Builds the <c>ExecuteAgent</c> delegate every reviewed phase passes to
    /// <see cref="AdversarialReviewHelper.ExecuteReviewAsync"/>: the review and refinement calls run through
    /// <see cref="AgentStallMonitor"/> with their own human-readable label and phase key, so they get the
    /// provider retry, stall monitoring and per-phase session accounting.
    /// </summary>
    internal static Func<AgentRequest, AdversarialReviewCall, CancellationToken, Task<AgentResult>>
        BuildReviewExecuteAgent(
            IAgentProvider agentProvider,
            PipelineRun run,
            PipelineConfiguration config,
            IPipelineCallbacks callbacks,
            Action<PipelineRunEventReport>? reportPipelineRunEvent,
            Serilog.ILogger logger,
            AdversarialReviewAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(agentProvider);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(callbacks);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);

        return (request, call, callToken) => AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(agentProvider, run, config,
                call == AdversarialReviewCall.Review ? options.ReviewLabel : options.RefinementLabel,
                callbacks.NotifyChange, logger),
            request,
            callbacks.EmitOutputLine,
            reportStallEvent: BuildStallEventReporter(reportPipelineRunEvent),
            phase: call == AdversarialReviewCall.Review ? options.ReviewPhase : options.RefinementPhase,
            ct: callToken);
    }

    /// <summary>
    /// Counts the review and refinement agent calls toward the run's token usage and cost, each under
    /// its own phase key. Uses the <see cref="AgentResult"/> overload so cost, tool calls, rate limits
    /// and context-only usage are recorded too.
    /// </summary>
    internal static void AccumulateReviewTokenUsage(
        PipelineRun run,
        AdversarialReviewResult result,
        AdversarialReviewAgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(options);

        run.AccumulateTokenUsage(result.ReviewAgentResult, phase: options.ReviewPhase);
        run.AccumulateTokenUsage(result.RefinementAgentResult, phase: options.RefinementPhase);
    }
}

/// <summary>
/// The labels and phase keys of the two agent calls an adversarial review pass makes. The phase keys
/// are also the keys the calls' token usage and session counts are recorded under.
/// </summary>
internal sealed record AdversarialReviewAgentOptions(
    string ReviewLabel,
    string RefinementLabel,
    string ReviewPhase,
    string RefinementPhase);
