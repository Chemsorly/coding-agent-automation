using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Lets the agent make the changes the comments of the pull request ask for. A run whose agent changed nothing
/// ends here: there are no quality gates, no CI and no push. When the agent call failed, such a run ends as failed
/// with the agent's error.
/// </summary>
public sealed class GenerateReworkStep : IPipelineStep
{
    public string StepName => "GenerateRework";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var run = context.Run;

        using var activity = PipelineTelemetry.ActivitySource.StartActivity("GenerateRework");
        activity?.SetTag("pipeline.run_id", run.RunId);
        activity?.SetTag("pipeline.issue", run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, run.ProjectId, run.ProjectName);

        var workspace = run.WorkspacePath!;
        Directory.CreateDirectory(Path.Combine(workspace, AgentWorkspacePaths.MetadataDirectory));
        // The summary of an earlier run must not be posted as this one's.
        File.Delete(Path.Combine(workspace, AgentWorkspacePaths.ReworkSummaryFilePath));

        IReadOnlyList<string> excluded =
            [AgentWorkspacePaths.MetadataDirectory, AgentWorkspacePaths.BrainDirectory, .. context.Config.BlacklistedPaths];
        run.ReworkStartSha = await context.RepoProvider.GetHeadCommitShaAsync(workspace, ct);
        var before = await context.RepoProvider.GetWorkingTreeFingerprintAsync(workspace, excluded, ct);

        var targetBranch = string.IsNullOrEmpty(run.ReviewPrTargetBranch)
            ? context.RepoProvider.BaseBranch
            : run.ReviewPrTargetBranch;
        context.Callbacks.EmitOutputLine("⚙️ Making the changes the pull request's comments ask for...");
        // Kept here until the tree and HEAD are compared: on the run it would hide the reason of a later failure.
        (string Reason, FailureReason Category)? agentFailure = null;
        var phaseContext = context.BuildAgentPhaseContext() with
        {
            ReportAgentFailure = (reason, category) => agentFailure = (reason, category)
        };
        var shouldContinue = await context.AgentExecution.ExecuteCodeGenerationAsync(
            phaseContext, ct,
            promptOverride: PromptBuilder.BuildPullRequestReworkPrompt(targetBranch));
        if (!shouldContinue)
            return StepResult.Stop;

        var after = await context.RepoProvider.GetWorkingTreeFingerprintAsync(workspace, excluded, ct);
        var head = await context.RepoProvider.GetHeadCommitShaAsync(workspace, ct);
        var changed = before is null || after is null
            || !QualityGateExecutor.HasSameFiles(before, after)
            || head != run.ReworkStartSha;
        activity?.SetTag("pipeline.rework.changed", changed);
        if (changed)
            return StepResult.Continue;

        if (agentFailure is { } failure)
        {
            run.FailureReason = failure.Reason;
            run.FailureCategory = failure.Category;
        }

        context.Callbacks.EmitOutputLine(agentFailure is null
            ? "ℹ️ The agent changed nothing — no quality gates and no push"
            : "❌ The agent call failed — no quality gates and no push");
        // For a rework run the flag only says that the run failed.
        await context.Callbacks.FinalizePullRequest(run, agentFailure is not null, ct);
        return StepResult.Stop;
    }
}
