using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Lets the agent make the changes the comments of the pull request ask for. A run whose agent changed nothing
/// ends here: there are no quality gates, no CI and no push.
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
        // NOTE [WARNING]: A failed agent call can be reported as "The agent changed nothing and did not say why":
        // ExecuteCodeGenerationAsync fails fast on a thrown agent error only when FilesChangedCount == 0
        // (AgentPhaseExecutor.CodeGeneration.cs), and that count compares HEAD with origin/<base>, so the pull
        // request's own commits keep it above zero. For example, the agent provider throws HttpRequestException
        // before any edit, the call returns true, the tree is unchanged, and the PR comment and FailureReason lose
        // the real error (FailureCategory stays unset).
        var shouldContinue = await context.AgentExecution.ExecuteCodeGenerationAsync(
            context.BuildAgentPhaseContext(), ct,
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

        context.Callbacks.EmitOutputLine("ℹ️ The agent changed nothing — no quality gates and no push");
        await context.Callbacks.FinalizePullRequest(run, false, ct);
        return StepResult.Stop;
    }
}
