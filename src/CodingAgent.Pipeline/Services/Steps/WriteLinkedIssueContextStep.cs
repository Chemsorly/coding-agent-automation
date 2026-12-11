using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Writes the issues linked to an implementation run's issue (its native parent and the issues its description
/// mentions, fetched at dispatch) to the workspace as optional context: <c>.agent/linked-issue-{id}.md</c>.
/// Does nothing when there are none. Non-fatal: a write failure is logged and the run continues without the files.
/// </summary>
public sealed class WriteLinkedIssueContextStep : IPipelineStep
{
    public string StepName => "WriteLinkedIssueContext";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        var linkedIssues = context.Run.LinkedIssueContexts;
        if (linkedIssues is not { Count: > 0 })
            return StepResult.Continue;

        using var activity = PipelineTelemetry.ActivitySource.StartActivity("WriteLinkedIssueContext");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);
        activity?.SetTag("pipeline.linked_issues.count", linkedIssues.Count);

        try
        {
            var written = await LinkedIssueFileWriter.WriteAsync(context.Run.WorkspacePath!, linkedIssues, context.Logger, ct);
            context.Logger.Information("Wrote {Count} linked issue file(s) to workspace as optional context", written);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning(ex, "Could not write linked issue files; continuing without them");
        }

        return StepResult.Continue;
    }
}
