using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Phase 3 of the epic flow: the agent compares the epic's goals with the code and writes
/// <see cref="AgentWorkspacePaths.EpicReviewResultFilePath"/>; a second agent checks the result.
/// </summary>
public sealed class EpicReviewStep : IPipelineStep
{
    private const string ReviewPhase = "epic_review";

    public string StepName => "EpicReview";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("EpicReview");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);

        context.Callbacks.TransitionTo(PipelineStep.ReviewingEpic);
        context.Callbacks.EmitOutputLine("🔎 Comparing the epic with the code...");

        // The epic is the subject of the review: without it there is nothing to do
        var hasUnverifiedComments = false;
        var written = await context.TryCriticalAsync(
            async () => hasUnverifiedComments = await DecompositionAnalysisStep.WriteEpicContextAsync(context, ct),
            "Write the epic", ct);
        if (written == StepResult.Stop || await RunReviewAsync(context, hasUnverifiedComments, ct) == StepResult.Stop)
            return StepResult.Stop;

        if (await ReadResultAsync(context, ct) is not { } result)
            return StepResult.Stop;
        context.Callbacks.EmitOutputLine($"✅ {result.Goals.Count} goals, {result.MissingParts.Count} missing parts");

        return await CheckAsync(context, ct);
    }

    private static async Task<StepResult> RunReviewAsync(PipelineStepContext context, bool hasUnverifiedComments, CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        AgentResult? agentResult = null;
        var executed = await context.TryCriticalAsync(async () =>
        {
            // A result file the cloned repository tracks must not be posted as this review's
            File.Delete(Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.EpicReviewResultFilePath));
            agentResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
                new AgentMonitorContext(context.AgentProvider, run, config, "Epic review agent", context.Callbacks.NotifyChange, context.Logger),
                new AgentRequest
                {
                    Prompt = EpicReviewPromptBuilder.BuildReviewPrompt(
                        config.MaxDecompositionSubIssues, config.MaxDecompositionSubIssueFiles, context.ProjectContext, hasUnverifiedComments),
                    WorkspacePath = run.WorkspacePath!,
                    Timeout = config.AgentTimeout,
                    UseResume = false
                },
                context.Callbacks.EmitOutputLine,
                reportStallEvent: AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent),
                phase: ReviewPhase,
                ct: ct);
        }, "Agent execution", ct);
        if (executed == StepResult.Stop)
            return StepResult.Stop;

        run.AccumulateTokenUsage(agentResult!, phase: ReviewPhase);
        if (agentResult!.Success)
            return StepResult.Continue;

        await context.FailRunAsync($"Agent exited with non-zero exit code: {agentResult.ExitCode}", FailureReason.ExitCodeFailure, ct);
        return StepResult.Stop;
    }

    /// <summary>A second agent checks the result; the first one corrects it when that finds problems.</summary>
    private static async Task<StepResult> CheckAsync(PipelineStepContext context, CancellationToken ct)
    {
        var run = context.Run;
        context.Callbacks.TransitionTo(PipelineStep.CheckingEpicReview);

        var agents = new AdversarialReviewAgentOptions(
            "Epic review check agent", "Epic review refinement agent", "epic_review_check", "epic_review_refinement");
        var check = await AdversarialReviewHelper.ExecuteReviewAsync(new AdversarialReviewRequest(
            context.AgentProvider,
            run.WorkspacePath!,
            new AdversarialReviewPrompts(
                EpicReviewPromptBuilder.BuildCheckPrompt(),
                EpicReviewPromptBuilder.BuildRefinementPrompt(),
                AgentWorkspacePaths.EpicReviewFindingsFilePath),
            new AdversarialReviewConfig { Enabled = true, AgentTimeout = context.Config.AgentTimeout },
            context.Callbacks.EmitOutputLine,
            context.Logger,
            AgentPhaseExecutor.BuildReviewExecuteAgent(context.AgentProvider, run, context.Config, context.Callbacks,
                context.ReportPipelineRunEvent, context.Logger, agents)), ct);
        AgentPhaseExecutor.AccumulateReviewTokenUsage(run, check, agents);

        // The result may be posted on a public epic, so a check that did not complete stops the run. Severities are
        // there only when the check agent succeeded and wrote its findings
        var failure = check.Severities switch
        {
            null => "The check of the epic review failed to execute",
            { Critical: > 0 } when !check.RefinementTriggered => "The critical findings of the epic review check were not fixed",
            _ => null
        };
        if (failure is null)
            return StepResult.Continue;

        await context.FailRunAsync(failure, ct);
        return StepResult.Stop;
    }

    /// <summary>Reads the result file. Fails the run and returns null when it is missing or cannot be read.</summary>
    internal static async Task<EpicReviewResult?> ReadResultAsync(PipelineStepContext context, CancellationToken ct)
    {
        var path = Path.Combine(context.Run.WorkspacePath!, AgentWorkspacePaths.EpicReviewResultFilePath);
        if (!File.Exists(path))
        {
            await context.FailRunAsync($"Agent did not write {AgentWorkspacePaths.EpicReviewResultFilePath}", ct);
            return null;
        }

        var (result, error) = EpicReviewResultParser.Parse(await File.ReadAllTextAsync(path, ct));
        if (result is null)
            await context.FailRunAsync($"The result of the epic review cannot be read: {error}", ct);
        return result;
    }
}
