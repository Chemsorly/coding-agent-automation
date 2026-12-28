using CodingAgent.Api.Browse;
using CodingAgent.Contracts.Auth;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Api.Dispatch;

/// <summary>A dispatch the API refused. The message is shown to the user as it is.</summary>
public sealed class DispatchRefusedException(string message) : Exception(message);

/// <summary>
/// Manual dispatch (spec 051 2.3c): from the AgentCoding drawers, moved from the web host's drawer
/// services, and the RunPage's re-dispatch. A drawer request names only the template and the issue or
/// pull request. The API reads the item from the template's providers with the stored credentials, so
/// its labels and description come from the tracker, not the browser. Every dispatch is enqueued through
/// <see cref="IDispatchOrchestrationService"/> and the in-process distributor, and waits as Pending for
/// the Scheduler's dispatch loop. Each call returns the message the page shows. A refusal throws
/// <see cref="DispatchRefusedException"/>; a provider that fails throws <see cref="TemplateBrowseException"/>.
/// </summary>
internal sealed class ManualDispatchService(
    IProjectStore projects,
    IProviderConfigStore providerConfigs,
    IProviderFactory providerFactory,
    IDependencyChecker dependencyChecker,
    IDispatchOrchestrationService orchestration,
    DispatchRouter router,
    JobConnectionCheck connectionCheck)
{
    private const string ProvidersGone = "Template references providers that no longer exist.";

    /// <summary>
    /// Dispatches an issue of the template's tracker for implementation. An issue with open dependencies,
    /// or one awaiting epic review, is refused.
    /// </summary>
    public async Task<string> DispatchIssueAsync(BrowseTemplate target, string issueIdentifier, CancellationToken ct)
    {
        var template = target.Template;
        var trackerConfig = await providerConfigs.GetProviderConfigByIdAsync(template.IssueProviderId, ProviderKind.Issue, ct);
        if (trackerConfig is null || !await ExistsAsync(template.RepoProviderId, ProviderKind.Repository, ct))
            throw new DispatchRefusedException(ProvidersGone);
        // Before the tracker is asked or a blocking label is changed: both may be another project's by now (spec 062).
        await RefuseOldConnectionsAsync(JobScope.For(
            issueIdentifier, target.Project?.Id, template.RepoProviderId,
            template.IssueProviderId, template.BrainProviderId, template.PipelineProviderId), mustBeInProject: false, ct);

        await using var tracker = providerFactory.CreateIssueProvider(trackerConfig);
        var issue = await LoadIssueAsync(tracker, issueIdentifier, ct);

        await using var routing = IssueDependencyRouting.Create(
            await providerConfigs.LoadProviderConfigsAsync(ProviderKind.Issue, ct), providerFactory);
        var dependencies = await dependencyChecker.CheckAsync(issue.Identifier, issue.Description, routing.For(tracker, template.IssueProviderId), ct);
        if (!dependencies.IsReady)
        {
            var blockedBy = dependencies.BlockedBy.Select(n => $"#{n}").Concat(dependencies.BlockedByUrls ?? []);
            throw new DispatchRefusedException($"Cannot dispatch — issue is blocked by open dependencies: {string.Join(", ", blockedBy)}");
        }

        // EpicReview is a terminal state in the epic decomposition workflow. Unlike other terminal
        // labels (agent:done, agent:cancelled, etc.) which represent completed or aborted
        // implementation runs and can be force-requeued via manual dispatch, agent:epic-review marks
        // an issue that is awaiting human approval of the epic plan. Re-dispatching it as an
        // implementation job would bypass the approval gate entirely. Reject early so the UI shows
        // a clean error rather than a confusing 409 from the database unique-index constraint.
        if (issue.Labels.Any(l => StringComparer.OrdinalIgnoreCase.Equals(l, AgentLabels.EpicReview)))
            throw new DispatchRefusedException($"Cannot dispatch — issue is in state '{AgentLabels.EpicReview}' which requires human approval before it can proceed. Use the epic approval workflow instead.");

        await ClearBlockingLabelAsync(tracker, issue, ct);

        var request = await orchestration.PrepareDistributionRequestAsync(new ImplementationDispatchOrchestrationRequest
        {
            IssueIdentifier = issue.Identifier,
            IssueProviderId = template.IssueProviderId,
            RepoProviderId = template.RepoProviderId,
            BrainProviderId = template.BrainProviderId,
            PipelineProviderId = template.PipelineProviderId,
            InitiatedBy = InitiatedByConstants.Manual,
            Project = ProjectOf(target)
        }, ct);
        await DistributeAsync(request, "Could not dispatch — distribution failed.", ct);
        return await QueuedAsync($"⏳ Queued #{issue.Identifier}", request!, ct);
    }

    /// <summary>Dispatches an open pull request of the template's repository for review.</summary>
    public Task<string> DispatchPullRequestAsync(BrowseTemplate target, int number, CancellationToken ct) =>
        DispatchOpenPullRequestAsync(target, number, PipelineRunType.Review, ct);

    /// <summary>
    /// Dispatches an open pull request of the template's repository for rework: an agent makes the changes that its
    /// comments ask for and pushes them. A pull request from a fork, or one with queued or running work, is refused.
    /// </summary>
    public Task<string> DispatchPullRequestReworkAsync(BrowseTemplate target, int number, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        return DispatchOpenPullRequestAsync(target, number, PipelineRunType.Rework, ct);
    }

    private async Task<string> DispatchOpenPullRequestAsync(BrowseTemplate target, int number, PipelineRunType runType, CancellationToken ct)
    {
        var rework = runType == PipelineRunType.Rework;
        var template = target.Template;
        var repositoryConfig = await providerConfigs.GetProviderConfigByIdAsync(template.RepoProviderId, ProviderKind.Repository, ct)
            ?? throw new DispatchRefusedException(ProvidersGone);

        await using var repository = providerFactory.CreateRepositoryProvider(repositoryConfig);
        var pr = await TemplateBrowseService.CallAsync(() => repository.GetOpenPullRequestAsync(number, ct), $"Failed to load PR #{number}")
            ?? throw new DispatchRefusedException($"PR #{number} is not open.");
        if (rework && pr.IsFromFork)
            throw new DispatchRefusedException($"PR #{number} comes from a fork; the pipeline cannot push to it.");

        var request = await orchestration.PrepareReviewDistributionRequestAsync(new ReviewDispatchRequest
        {
            RunType = runType,
            // A rework waits for CI; a review leaves the CI provider unset.
            PipelineProviderId = rework ? template.PipelineProviderId : null,
            PrIdentifier = pr.Identifier,
            PrNumber = pr.Number,
            PrBranchName = pr.BranchName,
            PrTitle = pr.Title ?? "",
            PrUrl = pr.Url,
            PrTargetBranch = pr.TargetBranch,
            PrDescription = pr.Description,
            PrAuthor = pr.Author,
            PrAuthorVerified = pr.IsAuthorVerified,
            IssueProviderId = template.IssueProviderId,
            RepoProviderId = template.RepoProviderId,
            BrainProviderId = template.BrainProviderId,
            InitiatedBy = InitiatedByConstants.Manual
        }, ProjectOf(target), ct);
        var outcome = await DistributeAsync(request, $"PR #{pr.Identifier} is already being processed or queued.", ct);
        // A review and a rework of one pull request share a unique index, so nothing was queued.
        if (rework && outcome.AlreadyExists)
            throw new DispatchRefusedException($"PR #{number} already has queued or running work.");
        return await QueuedAsync($"⏳ Queued PR #{pr.Identifier} for {(rework ? "rework" : "review")}", request!, ct);
    }

    /// <summary>
    /// Dispatches an epic of the epic tracker (the project's, otherwise the template's own) for analysis,
    /// or for decomposition once it is approved. The run is bound to that tracker; the template executes it.
    /// </summary>
    public async Task<string> DispatchEpicAsync(BrowseTemplate target, string issueIdentifier, CancellationToken ct)
    {
        var template = target.Template;
        if (!await ExistsAsync(template.IssueProviderId, ProviderKind.Issue, ct) || !await ExistsAsync(template.RepoProviderId, ProviderKind.Repository, ct))
            throw new DispatchRefusedException(ProvidersGone);

        var epicTrackerId = TemplateBrowseService.EpicTrackerOf(target);
        var trackerConfig = await providerConfigs.GetProviderConfigByIdAsync(epicTrackerId, ProviderKind.Issue, ct)
            ?? throw new DispatchRefusedException("The project's epic issue provider no longer exists.");

        await using var tracker = providerFactory.CreateIssueProvider(trackerConfig);
        var epic = await LoadIssueAsync(tracker, issueIdentifier, ct);

        var phase = epic.Labels.Contains(AgentLabels.EpicApproved, StringComparer.OrdinalIgnoreCase)
            ? PipelineRunType.Decomposition : PipelineRunType.DecompositionAnalysis;
        var phaseLabel = phase == PipelineRunType.DecompositionAnalysis ? "analysis" : "decomposition";

        var request = await orchestration.PrepareDecompositionDistributionRequestAsync(new DecompositionDispatchOrchestrationRequest
        {
            EpicIdentifier = epic.Identifier,
            EpicTitle = epic.Title ?? "",
            PhaseType = phase,
            IssueProviderId = epicTrackerId,
            RepoProviderId = template.RepoProviderId,
            BrainProviderId = template.BrainProviderId,
            InitiatedBy = InitiatedByConstants.Manual,
            Project = ProjectOf(target)
        }, ct);
        await DistributeAsync(request, "Could not dispatch — epic is already being processed or queued, or no agents are available.", ct);
        return await QueuedAsync($"⏳ Queued epic #{epic.Identifier} for {phaseLabel}", request!, ct);
    }

    /// <summary>
    /// Queues a new implementation run for the issue of a failed, cancelled or conflicted implementation
    /// run (the RunPage's re-dispatch, D5). It uses the run's providers and project. Unlike the drawers,
    /// it does not clear a blocking label first, as before. Redispatch used to create the work item
    /// directly as Dispatched through <c>POST /api/work-items/dispatch</c>; it now waits in the queue
    /// like every other dispatch.
    /// </summary>
    public async Task<string> RedispatchRunAsync(PipelineRunSummary run, CancellationToken ct)
    {
        if (!CanRedispatch(run))
            throw new DispatchRefusedException("Only a failed, cancelled or conflicted implementation run can be re-dispatched.");
        // Before the preparation, which reads the issue with the tracker's key. The project stored on the run counts, also
        // when it is deleted.
        await RefuseOldConnectionsAsync(JobScope.For(
            run.IssueIdentifier, run.ProjectId, run.RepoProviderConfigId,
            run.IssueProviderConfigId, run.BrainProviderConfigId, run.PipelineProviderConfigId), mustBeInProject: true, ct);

        var projectId = ProjectIds.Normalize(run.ProjectId);
        var project = projectId is null
            ? null
            : (await projects.LoadProjectsAsync(ct)).FirstOrDefault(p => ProjectIds.Normalize(p.Id) == projectId);

        var request = await orchestration.PrepareDistributionRequestAsync(new ImplementationDispatchOrchestrationRequest
        {
            IssueIdentifier = run.IssueIdentifier,
            IssueProviderId = run.IssueProviderConfigId!,
            RepoProviderId = run.RepoProviderConfigId!,
            BrainProviderId = run.BrainProviderConfigId,
            PipelineProviderId = run.PipelineProviderConfigId,
            InitiatedBy = InitiatedByConstants.Manual,
            Project = OrUnnamed(project)
        }, ct);
        // Unlike the drawers, a re-dispatch of an issue that already has live work is refused: the
        // operator asked for a new run, and none was created.
        var outcome = await DistributeAsync(request, "Could not dispatch — distribution failed.", ct);
        if (outcome.AlreadyExists)
            throw new DispatchRefusedException($"Issue #{run.IssueIdentifier} already has queued or running work.");
        return await QueuedAsync($"⏳ Queued #{run.IssueIdentifier}", request!, ct);
    }

    /// <summary>Whether a run can be re-dispatched: a failed, cancelled or conflicted implementation run whose providers are known.</summary>
    internal static bool CanRedispatch(PipelineRunSummary run) =>
        run.RunType == PipelineRunType.Implementation
        && run.FinalStep is PipelineStep.Failed or PipelineStep.Cancelled or PipelineStep.ConflictRestart
        && !string.IsNullOrEmpty(run.IssueProviderConfigId)
        && !string.IsNullOrEmpty(run.RepoProviderConfigId);

    /// <summary>
    /// Manual dispatch is an explicit force-requeue: clear any blocking labels and set agent:next
    /// before creating the WorkItem. Without this, DispatchLoop would see the blocking label,
    /// cancel the WorkItem, and re-stamp the same label — a self-reinforcing cancellation loop.
    /// Only fires when the issue actually carries a blocking label (no-op for clean issues).
    /// </summary>
    /// <remarks>
    /// Note on multiple blocking labels: FirstOrDefault picks the first one as expectedCurrentLabel
    /// for LabelStateMachine logging. AgentLabelOperations.SwapAsync iterates AgentLabels.All and
    /// removes every agent label except agent:next, so ALL blocking labels are cleared regardless
    /// of which one is passed as expectedCurrentLabel.
    /// </remarks>
    private static async Task ClearBlockingLabelAsync(IIssueProvider tracker, IssueDetail issue, CancellationToken ct)
    {
        var blockingLabel = issue.Labels.FirstOrDefault(l => AgentLabels.DispatchIneligibleLabels.Contains(l));
        if (blockingLabel is null)
            return;

        try
        {
            Log.Information(
                "ManualDispatchService: manual dispatch — clearing blocking label {BlockingLabel} and setting agent:next on issue {IssueIdentifier}",
                blockingLabel, issue.Identifier);
            await AgentLabelOperations.SwapAsync(
                removeLabel: (label, c) => tracker.RemoveLabelAsync(issue.Identifier, label, c),
                addLabel: (label, c) => tracker.AddLabelAsync(issue.Identifier, label, c),
                newLabel: AgentLabels.Next,
                ct: ct,
                options: new LabelSwapOptions
                {
                    ExpectedCurrentLabel = blockingLabel,
                    Identifier = issue.Identifier
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex,
                "ManualDispatchService: failed to clear blocking label {BlockingLabel} on issue {IssueIdentifier} before dispatch",
                blockingLabel, issue.Identifier);
            throw new DispatchRefusedException($"Could not clear blocking label '{blockingLabel}' before dispatch — {ex.Message}");
        }
    }

    private async Task<DispatchOutcome> DistributeAsync(JobDistributionRequest? request, string distributionFailed, CancellationToken ct)
    {
        if (request is null)
            throw new DispatchRefusedException("Could not dispatch — orchestration preparation failed (check logs for details).");

        // The in-process distributor only enqueues, so a successful dispatch is always "queued".
        var outcome = await orchestration.DistributeAndFinalizeAsync(request, ct);
        if (!outcome.Success)
            // The text of other failures can carry database details, so those keep the fixed one.
            throw new DispatchRefusedException(outcome.Refused ? outcome.ErrorMessage! : distributionFailed);
        return outcome;
    }

    private async Task RefuseOldConnectionsAsync(JobScope job, bool mustBeInProject, CancellationToken ct)
    {
        if (await connectionCheck.IsRefusedAsync(job, mustBeInProject, ct))
            throw new DispatchRefusedException(JobConnectionCheck.RefusalText);
    }

    /// <summary>
    /// Spec 056 DD12 (req 4.4): the queued message, and why the work waits when dispatch would hold it now, for example
    /// "⏳ Queued #42. It waits: Kiro paused — quota used up, since …". The preview writes nothing; when it fails the
    /// message says only that the work was queued.
    /// </summary>
    private async Task<string> QueuedAsync(string queued, JobDistributionRequest request, CancellationToken ct)
    {
        string? waits = null;
        try
        {
            waits = await router.PreviewAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "ManualDispatchService: could not preview the route of issue {IssueIdentifier}", request.IssueIdentifier);
        }
        return waits is null
            ? $"{queued} — the job controller will start an agent pod for it"
            : $"{queued}. It waits: {waits}";
    }

    /// <summary>The orchestration needs a project; a template of no project dispatches under an unnamed one.</summary>
    private static PipelineProject ProjectOf(BrowseTemplate target) => OrUnnamed(target.Project);

    private static PipelineProject OrUnnamed(PipelineProject? project) => project ?? new PipelineProject { Id = "", Name = "Unknown" };

    private async Task<bool> ExistsAsync(string providerId, ProviderKind kind, CancellationToken ct) =>
        await providerConfigs.GetProviderConfigByIdAsync(providerId, kind, ct) is not null;

    private static Task<IssueDetail> LoadIssueAsync(IIssueProvider tracker, string identifier, CancellationToken ct) =>
        TemplateBrowseService.CallAsync(() => tracker.GetIssueAsync(identifier, ct), $"Failed to load issue #{identifier}");
}
