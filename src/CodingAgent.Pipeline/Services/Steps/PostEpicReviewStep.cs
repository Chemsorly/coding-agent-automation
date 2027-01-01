using System.Diagnostics;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Posts the result of an epic review as a new comment on the epic and sets its label: <c>agent:state:done</c> when
/// every goal is met, otherwise <c>agent:state:review</c>. It never closes the epic.
/// </summary>
public sealed class PostEpicReviewStep : IPipelineStep
{
    /// <param name="extraSecrets">
    /// Secret values besides the injected project and repository secrets, such as the MCP servers' credentials.
    /// </param>
    public PostEpicReviewStep(IReadOnlyDictionary<string, string>? extraSecrets = null)
    {
        ExtraSecrets = extraSecrets ?? new Dictionary<string, string>();
    }

    internal IReadOnlyDictionary<string, string> ExtraSecrets { get; }

    public string StepName => "PostEpicReview";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("PostEpicReview");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);

        var run = context.Run;
        context.Callbacks.TransitionTo(PipelineStep.PostingEpicReview);

        // Read again: the check may have made the agent rewrite the file
        if (await EpicReviewStep.ReadResultAsync(context, ct) is not { } result)
            return StepResult.Stop;

        activity?.SetTag("pipeline.epic_review.outcome", result.Outcome.ToString());
        activity?.SetTag("pipeline.epic_review.goals", result.Goals.Count);
        activity?.SetTag("pipeline.epic_review.goals_met", result.Goals.Count(g => g.State == EpicReviewGoalState.Met));

        var comment = EpicReviewCommentRenderer.Render(
            PrepareForPosting(result, TriageSecretMasking.RunSecrets(ExtraSecrets, context.InjectedSecrets)),
            context.Config.MaxDecompositionSubIssues, context.ProjectContext is not null,
            AgentPostFooter.Format(run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedEpicReviewSuffix));
        var posted = await context.TryCriticalAsync(
            () => context.IssueOps.PostCommentAsync(run.IssueIdentifier, comment, ct), "Post the epic review", ct);
        if (posted == StepResult.Stop)
            return StepResult.Stop;

        run.FinalLabel = result.Outcome == EpicReviewOutcome.GoalsMet ? AgentLabels.Done : AgentLabels.Review;
        try
        {
            await context.IssueOps.SwapLabelAsync(run.IssueIdentifier, run.FinalLabel, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not fatal: the run's completion sets the final label as well
            Activity.Current?.RecordError(ex, ct);
            context.Logger.Error(ex, "Failed to set label {Label} on epic {IssueId}", run.FinalLabel, run.IssueIdentifier);
        }

        context.Logger.Information("Epic {IssueId} reviewed: {Outcome}, {MetGoalCount} of {GoalCount} goals met, {MissingPartCount} missing parts",
            run.IssueIdentifier, result.Outcome, result.Goals.Count(g => g.State == EpicReviewGoalState.Met), result.Goals.Count, result.MissingParts.Count);
        return StepResult.Continue;
    }

    /// <summary>
    /// The result as the comment may show it: every text of the agent without secrets and without what a person who
    /// approves the parts cannot see.
    /// </summary>
    private static EpicReviewResult PrepareForPosting(EpicReviewResult result, IReadOnlyDictionary<string, string> secrets)
    {
        // Masking matches exact values, so it runs on the raw text, before anything rewrites it: the renderer changes
        // characters such as @ and |. It runs again for a value that invisible characters had split
        // The parser trims each text, so a value that ends in a line break has to be found without it as well
        var values = secrets.Concat(secrets.Select(s => KeyValuePair.Create(s.Key, s.Value.Trim()))).ToList();
        string Mask(string text) => SecretMasker.Mask(text, values);
        // The summary is Markdown of its own. The other texts are table cells, where a person sees comment markers and
        // text such as "[Bug]: Crash", so only invisible characters and line breaks go
        string Cell(string text) => Mask(AgentTextNormalizer.NormalizeTitle(Mask(text)));

        return result with
        {
            Summary = Mask(AgentTextNormalizer.Normalize(Mask(result.Summary))),
            Goals = result.Goals
                .Select(g => g with { Goal = Cell(g.Goal), Explanation = Cell(g.Explanation), Evidence = Cell(g.Evidence) })
                .ToList(),
            MissingParts = result.MissingParts
                .Select(p => new EpicReviewPart(
                    Cell(p.Title), Cell(p.Scope), Cell(p.Dependencies), Cell(p.Verification), Cell(p.Repository)))
                .ToList()
        };
    }
}
