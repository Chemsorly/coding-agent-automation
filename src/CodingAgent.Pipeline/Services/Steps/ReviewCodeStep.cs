using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Resolves reviewer configurations and delegates to
/// <see cref="AgentPhaseExecutor.ExecuteCodeReviewAsync"/>.
/// </summary>
public sealed class ReviewCodeStep : IPipelineStep
{
    public string StepName => "ReviewCode";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("ReviewCode");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);

        if (context.Run.CodegenSessionId is not null)
            activity?.SetTag("pipeline.codegen_session_id", context.Run.CodegenSessionId);

        // The API resolves the reviewers from the template's stack labels and the job assignment carries them.
        // The project's reviewers join the others, so they run concurrently with them
        var resolvedReviewers = ProjectReview.AddReviewers(
            context.PreResolvedReviewerConfigs ?? [], context.ProjectReviewers, context.ProjectReviewRepositories);

        // Store resolved reviewers so PostReviewFindingsStep can access them for per-agent retry
        context.ResolvedReviewerConfigs = resolvedReviewers;

        var phaseContext = context.BuildAgentPhaseContext();

        await context.AgentExecution.ExecuteCodeReviewAsync(
            phaseContext, ct, resolvedReviewers);

        if (context.Run.ProviderAbortResult is { } abort)
        {
            var detail = RunFailure.ProviderAbortDetail(abort);
            context.Logger.Warning("Pipeline {RunId}: agent provider unavailable ({ErrorCategory}) during code review; ending the run",
                context.Run.RunId, abort.ErrorCategory);
            await RunFailure.FailForProviderAbortAsync(context.Run, context.Callbacks, abort.ErrorCategory, detail);
            return StepResult.Stop;
        }

        // An implementation run goes on to its quality gates. A review run has no other check, and posting
        // "no issues found" for a review that never happened would read as a clean review.
        if (context.Run.RunType == PipelineRunType.Review && context.Run.CodeReviewAllAgentsFailed)
        {
            await context.FailRunAsync("All review agents failed; no review was posted.", ct);
            return StepResult.Stop;
        }

        return StepResult.Continue;
    }
}
