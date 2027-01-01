using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Serilog;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Implements <see cref="IIssueReworkService"/>: for each conflicted PR whose branch has no
/// active run, extracts linked issues and swaps eligible issue labels to <c>agent:next</c>
/// to trigger a rework dispatch run.
/// </summary>
public sealed class IssueReworkService : IIssueReworkService
{
    /// <summary>
    /// The labels a finished implementation run leaves on its issue. Only an issue that carries one of them is
    /// re-queued: an issue the pipeline never finished a run on (no agent label, or one in triage) is not the
    /// pipeline's to start, whatever links it to the PR — the PR's text, or a mention of the PR in that issue.
    /// </summary>
    private static readonly HashSet<string> ReworkTargetLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        AgentLabels.Done,
        AgentLabels.Error,
        AgentLabels.NeedsRefinement,
    };

    private readonly ILogger _logger;

    public IssueReworkService(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task TriggerConflictReworkAsync(ConflictReworkRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mergeabilityMap = request.MergeabilityMap;
        var activeRunBranches = request.ActiveRunBranches;
        var activeRunBranchesUnavailable = request.ActiveRunBranchesUnavailable;

        foreach (var pr in request.Sorted)
        {
            if (mergeabilityMap[pr.Number] != PrMergeabilityStatus.Conflicted)
                continue;

            // Skip if the branch still has an active run — the pod is live and the issue
            // will be re-queued naturally when the run completes. Swapping the label now
            // would leave the issue stuck at agent:next with no new dispatch possible.
            // Also skip conservatively when active-run data was unavailable (Step 4 threw) —
            // we cannot confirm whether the branch is safe to rework.
            if (activeRunBranchesUnavailable || activeRunBranches.Contains(pr.BranchName))
            {
                _logger.Debug(
                    "IssueReworkService: PR #{PrNumber} is conflicted but branch '{Branch}' has an active run — skipping rework swap",
                    pr.Number, pr.BranchName);
                continue;
            }

            await TriggerReworkAsync(request.RepoProvider, request.IssueProvider, request.IssueProviderId, pr, request.RepoTag, ct);
        }
    }

    /// <summary>
    /// Handles a conflicted PR: extracts linked issues and swaps eligible issue labels
    /// to <c>agent:next</c> so the pipeline dispatches a rework run. The description can also name the issue's
    /// repository (<c>owner/repo#N</c> or an issue URL), as the pipeline writes it when the tracker is not the
    /// code repository; such a reference counts only when it points to the tracker's issue.
    /// </summary>
    private async Task TriggerReworkAsync(
        IRepositoryProvider repoProvider,
        IIssueProvider issueProvider,
        string issueProviderId,
        PullRequestSummary pr,
        KeyValuePair<string, object?> repoTag,
        CancellationToken ct)
    {
        IReadOnlyList<string> linkedIssues;
        try
        {
            linkedIssues = await repoProvider.ExtractLinkedIssuesAsync(pr.Number, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "IssueReworkService: failed to extract linked issues for PR #{PrNumber}: {Error}",
                pr.Number, ex.Message);
            return;
        }

        var qualifiedOnly = IssueReferenceParser.ParseQualifiedClosingReferences(pr.Description)
            .ToLookup(reference => reference.Number, StringComparer.Ordinal)
            .Where(references => !linkedIssues.Contains(references.Key))
            .ToList();

        if (linkedIssues.Count == 0 && qualifiedOnly.Count == 0)
        {
            _logger.Information(
                "IssueReworkService: PR #{PrNumber} is conflicted but has no linked issues — skipping rework",
                pr.Number);
            return;
        }

        foreach (var issueIdString in linkedIssues)
        {
            await TrySwapIssueToNextAsync(issueProvider, issueProviderId, pr.Number, issueIdString, null, repoTag, ct);
        }

        foreach (var references in qualifiedOnly)
        {
            await TrySwapIssueToNextAsync(issueProvider, issueProviderId, pr.Number, references.Key, references, repoTag, ct);
        }
    }

    /// <summary>
    /// Fetches the issue linked to a conflicted PR and swaps its label to <c>agent:next</c>
    /// so it is re-queued for rework — unless the issue already carries an active label
    /// (see <see cref="AgentLabels.HousekeepingActiveLabels"/>) or an abandonment label
    /// (see <see cref="AgentLabels.HousekeepingTerminalReworkBlockers"/>), or carries none of
    /// <see cref="ReworkTargetLabels"/>, in which case it returns early without modifying any labels.
    /// <c>agent:state:error</c>, <c>agent:state:needs-refinement</c>, and <c>agent:state:done</c> are the rework
    /// targets — an open conflicted PR needs another agent run whichever of them the issue carries.
    /// <c>agent:state:wont-do</c> and <c>agent:state:cancelled</c> block re-queue, as these represent explicit
    /// human decisions to abandon the work.
    /// With <paramref name="requiredReferences"/>, one of them must point to the fetched issue: a reference that
    /// names its repository may mean the same number of another repository.
    /// </summary>
    private async Task TrySwapIssueToNextAsync(
        IIssueProvider issueProvider,
        string issueProviderId,
        int prNumber,
        string issueIdString,
        IEnumerable<QualifiedIssueReference>? requiredReferences,
        KeyValuePair<string, object?> repoTag,
        CancellationToken ct)
    {
        IssueIdentifier issueId = issueIdString;
        IssueDetail issue;
        try
        {
            issue = await issueProvider.GetIssueAsync(issueId, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "IssueReworkService: failed to fetch issue {IssueId} linked to PR #{PrNumber}: {Error}",
                issueIdString, prNumber, ex.Message);
            return;
        }

        if (requiredReferences is not null && !requiredReferences.Any(reference => reference.PointsTo(issue.Url)))
        {
            _logger.Debug(
                "IssueReworkService: PR #{PrNumber} names issue {IssueId} of another repository than the tracker — skipping rework swap",
                prNumber, issueIdString);
            return;
        }

        if (issue.Labels.Any(l => AgentLabels.HousekeepingActiveLabels.Contains(l)))
        {
            _logger.Debug(
                "IssueReworkService: issue {IssueId} linked to conflicted PR #{PrNumber} already has an active label — skipping rework swap",
                issueIdString, prNumber);
            return;
        }

        if (issue.Labels.Any(l => AgentLabels.HousekeepingTerminalReworkBlockers.Contains(l)))
        {
            _logger.Debug(
                "IssueReworkService: issue {IssueId} linked to conflicted PR #{PrNumber} has an abandonment label (agent:state:wont-do or agent:state:cancelled) — skipping rework swap",
                issueIdString, prNumber);
            return;
        }

        if (!issue.Labels.Any(l => ReworkTargetLabels.Contains(l)))
        {
            _logger.Debug(
                "IssueReworkService: issue {IssueId} linked to conflicted PR #{PrNumber} has none of agent:state:done, agent:state:error or agent:state:needs-refinement — skipping rework swap",
                issueIdString, prNumber);
            return;
        }

        if (!await IsAcceptedAsync(issueProvider, issue, ct))
        {
            _logger.Information(
                "IssueReworkService: issue {IssueId} linked to conflicted PR #{PrNumber} waits for a person to approve it again — skipping rework swap",
                issueIdString, prNumber);
            return;
        }

        try
        {
            await AgentLabelOperations.SwapAsync(
                removeLabel: (label, c) => issueProvider.RemoveLabelAsync(issueId, label, c),
                addLabel: (label, c) => issueProvider.AddLabelAsync(issueId, label, c),
                newLabel: AgentLabels.Next,
                ct: ct,
                options: new LabelSwapOptions
                {
                    ExpectedCurrentLabel = issue.Labels.FirstOrDefault(l => l.StartsWith("agent:", StringComparison.Ordinal)),
                    Identifier = issueIdString,
                    CurrentLabels = issue.Labels
                });

            PipelineTelemetry.HousekeepingConflictReworkTriggered.Add(1, repoTag);
            // Emit Housekeeping.ConflictRework span for each issue successfully re-queued for rework.
            using (var reworkActivity = PipelineTelemetry.ActivitySource.StartActivity("Housekeeping.ConflictRework"))
            {
                reworkActivity?.SetTag("issue_id", issueIdString);
                reworkActivity?.SetTag("pr_number", prNumber);
            }
            _logger.Information(
                "IssueReworkService: re-queued issue {IssueId} for rework due to merge conflict on PR #{PrNumber} (issueProvider: {IssueProviderId})",
                issueIdString, prNumber, issueProviderId);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "IssueReworkService: failed to swap label on issue {IssueId} linked to PR #{PrNumber}: {Error}",
                issueIdString, prNumber, ex.Message);
        }
    }

    /// <summary>
    /// Whether the label this service sets may start a run: it is not a person's, so an issue by an author outside the
    /// repository must still be as a person accepted it. A failed lookup counts as no.
    /// </summary>
    private async Task<bool> IsAcceptedAsync(IIssueProvider issueProvider, IssueDetail issue, CancellationToken ct)
    {
        if (issue.IsAuthorVerified)
            return true;
        try
        {
            return await issueProvider.GetAcceptanceAsync(issue.Identifier, ct) is not { } acceptance || acceptance.Refusal() is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "IssueReworkService: the approval of issue {IssueId} could not be read: {Error}", issue.Identifier, ex.Message);
            return false;
        }
    }
}
