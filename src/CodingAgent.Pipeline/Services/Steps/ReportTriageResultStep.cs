using System.Diagnostics;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Reports a triage run's validated result to the API, which records it on the run's triage. For a tracker
/// issue it then posts (or updates, by marker) the comment with the root cause analysis or the epic check, and sets
/// <c>agent:state:review</c>, or <c>agent:state:done</c> when an epic check found every goal met. Reporting and
/// posting are critical: a person must never be asked to review a result that was not recorded or not shown. The
/// label swap is not: the run's final label is set again on completion.
/// </summary>
public sealed class ReportTriageResultStep : IPipelineStep
{
    private readonly bool _reportToTracker;
    private readonly IReadOnlyDictionary<string, string> _extraSecrets;

    /// <param name="reportToTracker">True when the result is posted on a tracker issue.</param>
    /// <param name="extraSecrets">
    /// Secret values besides the injected project and repository secrets, such as the MCP servers' credentials.
    /// </param>
    /// <param name="isEpicCheck">True for an epic check, which has its own comment.</param>
    public ReportTriageResultStep(
        bool reportToTracker, IReadOnlyDictionary<string, string>? extraSecrets = null, bool isEpicCheck = false)
    {
        _reportToTracker = reportToTracker;
        _extraSecrets = extraSecrets ?? new Dictionary<string, string>();
        IsEpicCheck = isEpicCheck;
    }

    /// <summary>Whether the step reports an epic check instead of a root cause analysis.</summary>
    internal bool IsEpicCheck { get; }

    public string StepName => "ReportTriageResult";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("ReportTriageResult");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);

        context.Callbacks.TransitionTo(PipelineStep.ReportingRca);

        var resultPath = Path.Combine(context.Run.WorkspacePath!, AgentWorkspacePaths.TriageResultFilePath);
        var parsed = await TriageInvestigationStep.ReadResultAsync(resultPath, ct);
        if (parsed.Result is null)
        {
            await context.FailRunAsync(parsed.Error!, ct);
            return StepResult.Stop;
        }

        // Mask the raw values first: sanitizing and cutting change the text, so a secret would no longer match
        var secrets = TriageSecretMasking.RunSecrets(_extraSecrets, context.InjectedSecrets);
        var result = TriageSecretMasking.Mask(parsed.Result, secrets);

        var json = System.Text.Json.JsonSerializer.Serialize(result, TriageResultParser.WriteOptions);
        var reported = await context.TryCriticalAsync(
            () => context.IssueOps.ReportTriageResultAsync(json, ct), "Report the triage result", ct);
        if (reported == StepResult.Stop)
            return StepResult.Stop;
        context.Callbacks.EmitOutputLine("📤 Reported the triage result");

        if (!_reportToTracker)
            return StepResult.Continue;

        var comment = TriageCommentRenderer.Render(result,
            AgentPostFooter.Format(context.Run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedTriageSuffix),
            isEpicCheck: IsEpicCheck);
        if (secrets.Count > 0)
            comment = SecretMasker.Mask(comment, secrets);

        var posted = await context.TryCriticalAsync(async () =>
        {
            var comments = await context.IssueOps.ListCommentsAsync(context.Run.IssueIdentifier, ct);
            // Its own marker: the epic may also have a root cause analysis from an ordinary triage
            var marker = IsEpicCheck ? TriageConstants.EpicCheckMarker : TriageConstants.CommentMarker;
            var existing = comments.LastOrDefault(c => c.HasVerifiedMarker(marker));
            if (existing is not null && long.TryParse(existing.Id, out var commentId))
                await context.IssueOps.UpdateCommentAsync(context.Run.IssueIdentifier, commentId, comment, ct);
            else
                await context.IssueOps.PostCommentAsync(context.Run.IssueIdentifier, comment, ct);
        }, "Post the root cause analysis comment", ct);
        if (posted == StepResult.Stop)
            return StepResult.Stop;
        context.Callbacks.EmitOutputLine(IsEpicCheck
            ? "💬 Posted the result of the check on the epic"
            : "💬 Posted the root cause analysis on the issue");

        var label = result.Verdict == TriageVerdict.GoalsMet ? AgentLabels.Done : AgentLabels.Review;
        context.Run.FinalLabel = label;
        try
        {
            await context.IssueOps.SwapLabelAsync(context.Run.IssueIdentifier, label, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Activity.Current?.RecordError(ex, ct);
            context.Logger.Error(ex,
                "Failed to swap label to {Label} on issue {IssueId}; the completion sets it again",
                label, context.Run.IssueIdentifier);
        }

        return StepResult.Continue;
    }
}
