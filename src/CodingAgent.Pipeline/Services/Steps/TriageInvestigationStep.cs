using System.Text.Json;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// The triage investigation: the agent investigates and writes <see cref="AgentWorkspacePaths.TriageResultFilePath"/>;
/// when <see cref="PipelineConfiguration.TriageReviewEnabled"/>, an isolated reviewer checks it and the agent
/// refines it; then known secrets are masked and deterministic validation trims it. The validated result replaces
/// the file, for <see cref="ReportTriageResultStep"/>.
/// </summary>
public sealed class TriageInvestigationStep : IPipelineStep
{
    private readonly bool _reportToTracker;
    private readonly IReadOnlyList<string>? _mcpServers;
    private readonly IReadOnlyDictionary<string, string> _extraSecrets;

    /// <param name="reportToTracker">True when the result is posted on a tracker issue.</param>
    /// <param name="mcpServers">The names of the MCP servers configured for the run, named in the prompt.</param>
    /// <param name="extraSecrets">
    /// Secret values besides the injected project and repository secrets, such as the MCP servers' credentials.
    /// </param>
    /// <param name="isEpicCheck">True for an epic check, which has its own prompts and derives its verdict from goals.</param>
    public TriageInvestigationStep(
        bool reportToTracker,
        IReadOnlyList<string>? mcpServers = null,
        IReadOnlyDictionary<string, string>? extraSecrets = null,
        bool isEpicCheck = false)
    {
        _reportToTracker = reportToTracker;
        _mcpServers = mcpServers;
        _extraSecrets = extraSecrets ?? new Dictionary<string, string>();
        IsEpicCheck = isEpicCheck;
    }

    /// <summary>Whether the step checks an epic instead of investigating a reported problem.</summary>
    internal bool IsEpicCheck { get; }

    public string StepName => "TriageInvestigation";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("TriageInvestigation");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());

        var run = context.Run;
        var config = context.Config;
        var resultPath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.TriageResultFilePath);

        context.Callbacks.TransitionTo(PipelineStep.Investigating);
        context.Callbacks.EmitOutputLine(IsEpicCheck
            ? "🔎 Checking the epic against the code..."
            : "🔎 Investigating the reported problem...");

        // 1. The investigation
        var (agentResult, execResult) = await RunInvestigationAgentAsync(context, ct);
        if (execResult == StepResult.Stop)
            return StepResult.Stop;

        run.AccumulateTokenUsage(agentResult!, phase: "triage");

        if (!agentResult!.Success)
        {
            context.Callbacks.EmitOutputLine($"❌ Agent exited with code {agentResult.ExitCode}");
            await context.FailRunAsync($"Agent exited with non-zero exit code: {agentResult.ExitCode}", FailureReason.ExitCodeFailure, ct);
            return StepResult.Stop;
        }

        var parsed = await ReadResultAsync(resultPath, ct);
        if (parsed.Result is null)
        {
            context.Callbacks.EmitOutputLine($"❌ {parsed.Error}");
            await context.FailRunAsync(parsed.Error!, ct);
            return StepResult.Stop;
        }
        LogWarnings(context, parsed.Warnings);
        // The verdict of an epic check follows from its goals, so the agent's own verdict is not shown
        var outcome = IsEpicCheck
            ? $"{parsed.Result.Goals.Count} goals"
            : TriageCommentRenderer.VerdictText(parsed.Result.Verdict);
        context.Callbacks.EmitOutputLine(
            $"✅ Result: {outcome}, {parsed.Result.Investigated.Count} checks, {parsed.Result.Drafts.Count} drafts");

        // 2. The adversarial review
        var result = parsed.Result;
        if (config.TriageReviewEnabled)
        {
            var (reviewStop, reviewed) = await RunReviewAsync(context, result, resultPath, ct);
            if (reviewStop)
                return StepResult.Stop;
            result = reviewed;
        }

        // 3. Deterministic validation
        // Mask before the size limits cut the text: a cut secret would no longer match
        result = TriageSecretMasking.Mask(result, TriageSecretMasking.RunSecrets(_extraSecrets, context.InjectedSecrets));
        // An ordinary triage has no goals. Every verdict of an epic check except "inconclusive" follows from its goals: the validator derives it
        if (!IsEpicCheck)
            result = result with { Goals = [] };
        else if (result.Verdict != TriageVerdict.Inconclusive)
            result = result with { Verdict = TriageVerdict.GapsFound };
        var repositories = context.ProjectContext?.Repositories ?? [];
        var executorRepository = repositories.FirstOrDefault(r => r.RepoProviderId == run.RepoProviderConfigId)?.TemplateName;
        var validated = TriageResultValidator.Validate(result, repositories.Select(r => r.TemplateName).ToList(), executorRepository);
        if (validated.Result is null)
        {
            context.Callbacks.EmitOutputLine($"❌ {validated.Error}");
            await context.FailRunAsync(validated.Error!, ct);
            return StepResult.Stop;
        }
        LogWarnings(context, validated.Warnings);

        await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(validated.Result, TriageResultParser.WriteOptions), ct);
        context.Callbacks.EmitOutputLine("✅ Triage investigation complete");
        return StepResult.Continue;
    }

    private async Task<(AgentResult? agentResult, StepResult stepResult)> RunInvestigationAgentAsync(
        PipelineStepContext context, CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        var logger = context.Logger;

        AgentResult? agentResult = null;
        var execResult = await context.TryCriticalAsync(async () =>
        {
            agentResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
                new AgentMonitorContext(context.AgentProvider, run, config, "Triage agent", context.Callbacks.NotifyChange, logger),
                new AgentRequest
                {
                    Prompt = IsEpicCheck
                        ? EpicCheckPromptBuilder.BuildCheckPrompt(context.ProjectContext, _mcpServers)
                        : TriagePromptBuilder.BuildInvestigationPrompt(_reportToTracker, context.ProjectContext, _mcpServers),
                    WorkspacePath = run.WorkspacePath!,
                    Timeout = config.AgentTimeout,
                    UseResume = false
                },
                line => context.Callbacks.EmitOutputLine(line),
                reportStallEvent: AgentPhaseExecutor.BuildStallEventReporter(context.ReportPipelineRunEvent),
                phase: "triage",
                ct: ct);
        }, "Agent execution", ct);

        return (agentResult, execResult);
    }

    private async Task<(bool stop, TriageResult result)> RunReviewAsync(
        PipelineStepContext context, TriageResult result, string resultPath, CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        var logger = context.Logger;

        context.Callbacks.TransitionTo(PipelineStep.ReviewingRca);

        var reviewAgents = new AdversarialReviewAgentOptions(
            "Triage review agent", "Triage refinement agent", "triage_review", "triage_refinement");
        var review = await AdversarialReviewHelper.ExecuteReviewAsync(new AdversarialReviewRequest(
            context.AgentProvider,
            run.WorkspacePath!,
            new AdversarialReviewPrompts(
                IsEpicCheck ? EpicCheckPromptBuilder.BuildReviewPrompt() : TriagePromptBuilder.BuildReviewPrompt(_reportToTracker),
                IsEpicCheck ? EpicCheckPromptBuilder.BuildRefinementPrompt() : TriagePromptBuilder.BuildRefinementPrompt(),
                AgentWorkspacePaths.TriageReviewFilePath),
            new AdversarialReviewConfig { Enabled = true, AgentTimeout = config.AgentTimeout },
            line => context.Callbacks.EmitOutputLine(line),
            logger,
            AgentPhaseExecutor.BuildReviewExecuteAgent(context.AgentProvider, run, config, context.Callbacks,
                context.ReportPipelineRunEvent, logger, reviewAgents)), ct);

        AgentPhaseExecutor.AccumulateReviewTokenUsage(run, review, reviewAgents);

        if (!review.ReviewExecuted)
        {
            context.Callbacks.EmitOutputLine(IsEpicCheck
                ? "❌ The review of the epic check failed to execute"
                : "❌ The review of the root cause analysis failed to execute");
            await context.FailRunAsync("Adversarial review failed to execute", ct);
            return (true, result);
        }

        if (!review.RefinementTriggered)
            return (false, result);

        var refined = await ReadResultAsync(resultPath, ct);
        if (refined.Result is not null)
        {
            LogWarnings(context, refined.Warnings);
            return (false, refined.Result);
        }

        // Keep the reviewed result rather than lose the investigation over a broken rewrite
        logger.Warning("Pipeline {RunId}: the refined triage result could not be read ({Error}); keeping the first result",
            run.RunId, refined.Error);
        context.Callbacks.EmitOutputLine($"⚠️ The refined result could not be read ({refined.Error}); keeping the first result");
        return (false, result);
    }

    /// <summary>Reads and parses the result file, refusing one over <see cref="TriageConstants.MaxResultBytes"/>.</summary>
    internal static async Task<TriageResultParser.ParseOutcome> ReadResultAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return new TriageResultParser.ParseOutcome(null, $"Agent did not produce a triage result at {AgentWorkspacePaths.TriageResultFilePath}", []);

        var size = new FileInfo(path).Length;
        if (size > TriageConstants.MaxResultBytes)
            return new TriageResultParser.ParseOutcome(null,
                $"The triage result is too large ({size} bytes, at most {TriageConstants.MaxResultBytes})", []);

        return TriageResultParser.Parse(await File.ReadAllTextAsync(path, ct));
    }

    private static void LogWarnings(PipelineStepContext context, IReadOnlyList<string> warnings)
    {
        foreach (var warning in warnings)
        {
            context.Logger.Warning("Pipeline {RunId} triage result: {Warning}", context.Run.RunId, warning);
            context.Callbacks.EmitOutputLine($"⚠️ {warning}");
        }
    }
}
