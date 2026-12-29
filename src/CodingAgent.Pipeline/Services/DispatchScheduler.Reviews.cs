using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

internal sealed partial class DispatchScheduler
{
    /// <summary>
    /// Dispatches one round of pull request work (one run per template): the template's next rework, or else its
    /// next review.
    /// </summary>
    private async Task<(bool madeProgress, int consumed, int processed, int failed)> DispatchPrRoundAsync(
        RoundDispatchContext ctx,
        Dictionary<string, List<PullRequestSummary>> prQueues,
        Dictionary<string, List<PullRequestSummary>> reworkQueues,
        CancellationToken stoppingToken,
        CancellationToken ct)
    {
        return await DispatchRoundAsync(ctx.PollableTemplates, async (template, stopToken) =>
        {
            var (pr, isRework) = DequeuePullRequest(template, prQueues, reworkQueues, ctx);
            if (pr is null) return DispatchAttemptResult.Skip;

            ctx.TrackingReportIssue(pr.Identifier);
            ctx.ReportStatus($"🔄 Dispatching PR #{pr.Identifier} {(isRework ? "rework" : "review")} from '{template.Name}'");
            ctx.NotifyChange();

            var reviewProject = ctx.TemplateProjectLookup.GetValueOrDefault(template.Id);
            var dispatchOutcome = await DispatchViaOrchestrationAsync(
                async ct =>
                {
                    var reviewDispatchReq = CreatePrDispatchRequest(template, pr, isRework);
                    // TODO: Add a test where templateProjectLookup is missing an entry for a pollable template
                    // to guard against regression (KeyNotFoundException) and validate the fallback behavior.
                    return await _dispatchOrchestration.PrepareReviewDistributionRequestAsync(
                        reviewDispatchReq,
                        reviewProject ?? new PipelineProject { Id = "", Name = UnknownProjectName },
                        ct);
                },
                stopToken);

            if (dispatchOutcome == DispatchAttemptOutcome.Dispatched)
                LogPrDispatched(pr.Identifier, template.Name, isRework);

            return FinalizeDispatchOutcome(dispatchOutcome, pr.Identifier, template.RepoProviderId, ctx);
        }, ctx.RemainingBudget, ctx.GetCurrentIssueIdentifier, stoppingToken, ct);
    }

    /// <summary>
    /// The dispatch request of a pull request. A rework changes the branch, so it gets the template's CI provider.
    /// </summary>
    private static ReviewDispatchRequest CreatePrDispatchRequest(
        PipelineJobTemplate template, PullRequestSummary pr, bool isRework) => new()
        {
            PrIdentifier = pr.Identifier,
            PrNumber = pr.Number,
            PrBranchName = pr.BranchName,
            PrTitle = pr.Title,
            PrDescription = pr.Description,
            PrAuthor = pr.Author,
            PrAuthorVerified = pr.IsAuthorVerified,
            PrUrl = pr.Url,
            PrTargetBranch = pr.TargetBranch,
            IssueProviderId = template.IssueProviderId,
            RepoProviderId = template.RepoProviderId,
            BrainProviderId = template.BrainProviderId,
            RunType = isRework ? PipelineRunType.Rework : PipelineRunType.Review,
            PipelineProviderId = isRework ? template.PipelineProviderId : null,
            InitiatedBy = isRework ? InitiatedByConstants.LoopRework : InitiatedByConstants.LoopReview
        };

    private void LogPrDispatched(string prIdentifier, string templateName, bool isRework)
    {
        if (isRework)
            _logger.Information("Dispatched PR #{PrIdentifier} rework from template '{Template}'", prIdentifier, templateName);
        else
            _logger.Information("Dispatched PR #{PrIdentifier} review from template '{Template}'", prIdentifier, templateName);
    }

    /// <summary>
    /// Takes the template's next pull request: a rework when ImplementationEnabled, or else a review when
    /// ReviewEnabled. Returns no PR when neither queue holds an eligible one.
    /// </summary>
    private (PullRequestSummary? Pr, bool IsRework) DequeuePullRequest(
        PipelineJobTemplate template,
        Dictionary<string, List<PullRequestSummary>> prQueues,
        Dictionary<string, List<PullRequestSummary>> reworkQueues,
        RoundDispatchContext ctx)
    {
        if (template.ImplementationEnabled && reworkQueues.TryGetValue(template.Id, out var reworks))
        {
            var rework = TryDequeueRework(reworks, template, ctx);
            if (rework is not null) return (rework, true);
        }

        if (template.ReviewEnabled && prQueues.TryGetValue(template.Id, out var reviews))
            return (TryDequeueValidPr(reviews, template, ctx), false);

        return (null, false);
    }

    /// <summary>
    /// Dequeues the next rework that no run works on. Unlike a review, a rework is not blocked by the result
    /// labels of earlier runs.
    /// </summary>
    private PullRequestSummary? TryDequeueRework(
        List<PullRequestSummary> queue,
        PipelineJobTemplate template,
        RoundDispatchContext ctx)
    {
        while (queue.Count > 0)
        {
            var candidate = queue[0];
            queue.RemoveAt(0);

            if (candidate.Labels.Contains(AgentLabels.InProgress, StringComparer.OrdinalIgnoreCase))
            {
                PipelineTelemetry.LoopDispatchDecisions.Add(1, new KeyValuePair<string, object?>(ActivityTags.Decision, PipelineTelemetry.LoopDecisions.SkippedFilteredByLabel));
                continue;
            }
            if (IsIssueAlreadyActive(candidate.Identifier, template.RepoProviderId, ctx))
            {
                PipelineTelemetry.LoopDispatchDecisions.Add(1, new KeyValuePair<string, object?>(ActivityTags.Decision, PipelineTelemetry.LoopDecisions.SkippedAlreadyProcessing));
                continue;
            }

            return candidate;
        }
        return null;
    }

    /// <summary>
    /// Dequeues the next valid PR candidate from <paramref name="queue"/>, skipping items
    /// filtered by label or already-processing deduplication.
    /// Returns null if no valid candidate remains.
    /// </summary>
    private PullRequestSummary? TryDequeueValidPr(
        List<PullRequestSummary> queue,
        PipelineJobTemplate template,
        RoundDispatchContext ctx)
    {
        while (queue.Count > 0)
        {
            var candidate = queue[0];
            queue.RemoveAt(0);

            if (candidate.Labels.Contains(AgentLabels.Error) ||
                candidate.Labels.Contains(AgentLabels.InProgress) ||
                candidate.Labels.Contains(AgentLabels.Done) ||
                candidate.Labels.Contains(AgentLabels.Cancelled))
            {
                PipelineTelemetry.LoopDispatchDecisions.Add(1, new KeyValuePair<string, object?>(ActivityTags.Decision, PipelineTelemetry.LoopDecisions.SkippedFilteredByLabel));
                continue;
            }
            // A pull request is identified by its repository and number: its review work item is keyed by
            // the repository, so issue #N in the tracker does not block pull request !N.
            if (IsIssueAlreadyActive(candidate.Identifier, template.RepoProviderId, ctx))
            {
                PipelineTelemetry.LoopDispatchDecisions.Add(1, new KeyValuePair<string, object?>(ActivityTags.Decision, PipelineTelemetry.LoopDecisions.SkippedAlreadyProcessing));
                continue;
            }

            return candidate;
        }
        return null;
    }
}
