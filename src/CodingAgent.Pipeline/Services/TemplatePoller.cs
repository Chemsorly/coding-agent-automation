using System.Collections.Concurrent;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Polls issues, PRs, and decomposition items from providers for each template.
/// Reports status changes via callbacks; mutates the shared <see cref="ConfigStatusSnapshot"/>
/// dictionary directly (single-threaded access from the loop).
/// </summary>
// TODO: Add direct unit tests for TemplatePoller. Currently tested only indirectly through
// integration-level PipelineLoopServiceTests. Direct tests should cover: auth error eviction,
// rate-limit detection, queue clearing on failure, and page fetching logic.
internal sealed class TemplatePoller
{
    private readonly ProviderCacheManager _cacheManager;
    private readonly Serilog.ILogger _logger;

    internal TemplatePoller(ProviderCacheManager cacheManager, Serilog.ILogger logger)
    {
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <summary>
    /// Polls once per pollable template for issues, PRs, decomposition and triage candidates, and agent:state:done PRs.
    /// </summary>
    internal async Task<(Dictionary<string, List<IssueSummary>> IssueQueues,
                          Dictionary<string, List<PullRequestSummary>> PrQueues,
                          Dictionary<string, List<EpicCandidate>> DecompositionQueues,
                          Dictionary<string, List<PullRequestSummary>> AgentDonePrQueues,
                          Dictionary<string, bool> AgentDonePrTruncated,
                          Dictionary<string, List<TriageCandidate>> TriageQueues)>
        PollTemplateQueuesAsync(
            IReadOnlyList<PipelineJobTemplate> pollableTemplates,
            int maxPagesToFetch,
            ConcurrentDictionary<string, ConfigStatusSnapshot> templateStatuses,
            Action<int> reportTemplateIndex,
            Action<string> reportStatus,
            Action notifyChange,
            CancellationToken ct)
    {
        // Per repository, not per template: a review by any template of the repository would take the rework label off.
        var queues = new PollQueues
        {
            ReworkRepoProviderIds = pollableTemplates.Where(t => t.ImplementationEnabled)
                .Select(t => t.RepoProviderId)
                .ToHashSet(StringComparer.Ordinal)
        };

        for (int i = 0; i < pollableTemplates.Count; i++)
        {
            if (ct.IsCancellationRequested) break;

            var template = pollableTemplates[i];
            reportTemplateIndex(i);
            reportStatus($"🔄 Polling template '{template.Name}' ({i + 1} of {pollableTemplates.Count})");

            // Mark as currently polling
            templateStatuses[template.Id] = (templateStatuses.TryGetValue(template.Id, out var prev) ? prev : ConfigStatusSnapshot.Empty)
                with
            { IsCurrentlyPolling = true };
            notifyChange();

            try
            {
                await PollSingleTemplateAsync(template, maxPagesToFetch, templateStatuses, queues, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (RateLimitExceededException ex)
            {
                HandleRateLimitException(template, ex, templateStatuses, queues);
            }
            catch (Exception ex) when (IsAuthError(ex))
            {
                await HandleAuthErrorExceptionAsync(template, ex, templateStatuses, queues);
            }
            catch (Exception ex)
            {
                HandleGenericPollException(template, ex, templateStatuses, queues);
            }
        }

        return (queues.IssueQueues, queues.PrQueues, queues.DecompositionQueues, queues.AgentDonePrQueues, queues.AgentDonePrTruncated,
            queues.TriageQueues);
    }

    /// <summary>
    /// The per-template queues filled by one <see cref="PollTemplateQueuesAsync"/> pass, keyed by template ID.
    /// </summary>
    private sealed class PollQueues
    {
        /// <summary>Repositories where a polled template implements, so it takes their reworks.</summary>
        public required HashSet<string> ReworkRepoProviderIds { get; init; }

        public Dictionary<string, List<IssueSummary>> IssueQueues { get; } = new();
        public Dictionary<string, List<PullRequestSummary>> PrQueues { get; } = new();
        public Dictionary<string, List<EpicCandidate>> DecompositionQueues { get; } = new();
        public Dictionary<string, List<PullRequestSummary>> AgentDonePrQueues { get; } = new();
        public Dictionary<string, bool> AgentDonePrTruncated { get; } = new();
        public Dictionary<string, List<TriageCandidate>> TriageQueues { get; } = new();

        /// <summary>Clears every queue entry for <paramref name="templateId"/>.</summary>
        public void ClearForTemplate(string templateId)
        {
            ClearQueuesForTemplate(templateId, IssueQueues, PrQueues, DecompositionQueues, AgentDonePrQueues, AgentDonePrTruncated);
            TriageQueues[templateId] = new List<TriageCandidate>();
        }
    }

    /// <summary>
    /// Polls issues, PRs, decomposition candidates, and agent:state:done PRs for a single template,
    /// then updates the success status.
    /// </summary>
    private async Task PollSingleTemplateAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        ConcurrentDictionary<string, ConfigStatusSnapshot> templateStatuses,
        PollQueues queues,
        CancellationToken ct)
    {
        await PollIssueQueueAsync(template, maxPagesToFetch, templateStatuses, queues.IssueQueues, ct);
        await PollPrQueueAsync(template, maxPagesToFetch, queues.PrQueues,
            skipRework: queues.ReworkRepoProviderIds.Contains(template.RepoProviderId), ct);
        await PollDecompositionQueueAsync(template, maxPagesToFetch, queues.DecompositionQueues, ct);
        await PollTriageQueueAsync(template, maxPagesToFetch, queues.TriageQueues, ct);
        await PollAgentDonePrQueueAsync(template, maxPagesToFetch, queues.AgentDonePrQueues, queues.AgentDonePrTruncated, ct);

        // Success — update status (agentDonePrQueues not counted as dispatchable work)
        var issueCount = queues.IssueQueues[template.Id].Count;
        // prQueues[template.Id] may be absent when ReviewEnabled=false or when PR polling failed
        // and intentionally omitted the key (fail-open for BuildPrEligibilityMap). Use 0 in those cases.
        var prCount = queues.PrQueues.TryGetValue(template.Id, out var prList) ? prList.Count : 0;
        var decompCount = queues.DecompositionQueues[template.Id].Count;
        var triageCount = queues.TriageQueues[template.Id].Count;
        templateStatuses[template.Id] = new ConfigStatusSnapshot
        {
            LastPollTime = DateTimeOffset.UtcNow,
            LastPollIssueCount = issueCount + prCount + decompCount + triageCount,
            LastError = null,
            ConsecutiveFailures = 0,
            RateLimitResetAt = null,
            IsCurrentlyPolling = false
        };
    }

    /// <summary>
    /// Polls the issue queue for a template (only when ImplementationEnabled).
    /// </summary>
    private async Task PollIssueQueueAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        ConcurrentDictionary<string, ConfigStatusSnapshot> templateStatuses,
        Dictionary<string, List<IssueSummary>> issueQueues,
        CancellationToken ct)
    {
        if (!template.ImplementationEnabled)
        {
            issueQueues[template.Id] = new List<IssueSummary>();
            return;
        }

        if (!_cacheManager.IssueProviders.TryGetValue(template.IssueProviderId, out var provider))
        {
            // Provider not in cache (config issue) — skip issues
            templateStatuses[template.Id] = new ConfigStatusSnapshot
            {
                LastPollTime = DateTimeOffset.UtcNow,
                LastError = $"Issue provider '{template.IssueProviderId}' not found in cache.",
                IsCurrentlyPolling = false
            };
            issueQueues[template.Id] = new List<IssueSummary>();
            return;
        }

        var issues = await FetchAgentNextIssuesForProviderAsync(provider, maxPagesToFetch, ct);
        issueQueues[template.Id] = issues;
    }

    /// <summary>
    /// Polls the PR queue for a template (only when ReviewEnabled).
    /// Wrapped in its own try-catch so that a PR polling failure does not discard the issue queue.
    /// On success, writes the fetched PRs to <paramref name="prQueues"/> (may be an empty list if
    /// no eligible PRs were found).
    /// On failure, the entry is intentionally NOT written to <paramref name="prQueues"/>, so
    /// <c>BuildPrEligibilityMap</c> sees an absent key and fails open (does not cancel Review
    /// WorkItems for this template's provider), rather than treating an empty result from a failed
    /// poll as "zero eligible PRs".
    /// With <paramref name="skipRework"/> (a template of the repository implements), PRs labelled
    /// <c>agent:rework</c> are left to <see cref="PollReworkQueuesAsync"/>.
    /// </summary>
    private async Task PollPrQueueAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        Dictionary<string, List<PullRequestSummary>> prQueues,
        bool skipRework,
        CancellationToken ct)
    {
        if (!template.ReviewEnabled) return;

        try
        {
            if (!_cacheManager.RepoProviders.TryGetValue(template.RepoProviderId, out var repoProvider))
            {
                _logger.Warning("Template '{TemplateName}': repo provider '{RepoProviderId}' not found in cache, skipping PR polling",
                    template.Name, template.RepoProviderId);
                return;
            }

            var prs = await FetchAgentNextPullRequestsAsync(repoProvider, maxPagesToFetch, skipRework, ct);
            // Write result only on success so BuildPrEligibilityMap can distinguish a genuine
            // empty queue (present key, empty list) from a failed poll (absent key → fail open).
            prQueues[template.Id] = prs;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Template '{TemplateName}' PR polling failed, issue polling unaffected: {Error}",
                template.Name, ex.Message);
            // Intentionally omit prQueues[template.Id] on failure so BuildPrEligibilityMap
            // fails open for this template's provider rather than cancelling all Review WorkItems.
        }
    }

    /// <summary>
    /// Polls the open pull requests labelled <c>agent:rework</c> of every template with ImplementationEnabled,
    /// keyed by template ID, oldest first. A template whose poll failed, or whose repository provider is not
    /// cached, gets no entry, so the queue sweep cancels no waiting rework of its repository.
    /// </summary>
    internal async Task<Dictionary<string, List<PullRequestSummary>>> PollReworkQueuesAsync(
        IReadOnlyList<PipelineJobTemplate> pollableTemplates,
        int maxPagesToFetch,
        CancellationToken ct)
    {
        var reworkQueues = new Dictionary<string, List<PullRequestSummary>>();
        foreach (var template in pollableTemplates.Where(t => t.ImplementationEnabled))
            await PollReworkQueueAsync(template, maxPagesToFetch, reworkQueues, ct);
        return reworkQueues;
    }

    private async Task PollReworkQueueAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        Dictionary<string, List<PullRequestSummary>> reworkQueues,
        CancellationToken ct)
    {
        try
        {
            if (!_cacheManager.RepoProviders.TryGetValue(template.RepoProviderId, out var repoProvider))
            {
                _logger.Warning("Template '{TemplateName}': repo provider '{RepoProviderId}' not found in cache, skipping PR rework polling",
                    template.Name, template.RepoProviderId);
                return;
            }

            reworkQueues[template.Id] = await FetchReworkPullRequestsAsync(repoProvider, maxPagesToFetch, ct);
        }
        // A provider timeout is an OperationCanceledException too: only the loop's own cancellation goes on.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Template '{TemplateName}' PR rework polling failed: {Error}",
                template.Name, ex.Message);
        }
    }

    /// <summary>
    /// Polls the PR queue for agent:state:done PRs (only when HousekeepingEnabled).
    /// Used by the housekeeping service (spec 040). Gated on HousekeepingEnabled only —
    /// NOT on ReviewEnabled, as housekeeping is an independent capability.
    /// Wrapped in its own try-catch to not affect issue/PR/decomposition queues on failure.
    /// </summary>
    private async Task PollAgentDonePrQueueAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        Dictionary<string, List<PullRequestSummary>> agentDonePrQueues,
        Dictionary<string, bool> agentDonePrTruncated,
        CancellationToken ct)
    {
        agentDonePrQueues[template.Id] = new List<PullRequestSummary>();
        agentDonePrTruncated[template.Id] = false;
        if (!template.HousekeepingEnabled) return;

        try
        {
            if (!_cacheManager.RepoProviders.TryGetValue(template.RepoProviderId, out var repoProvider))
            {
                _logger.Warning("Template '{TemplateName}': repo provider not found, skipping agent:state:done PR polling",
                    template.Name);
                return;
            }

            if (!repoProvider.SupportsServerSideBranchUpdate) return;

            var (prs, wasTruncated) = await FetchAgentDonePullRequestsAsync(repoProvider, maxPagesToFetch, ct);
            agentDonePrQueues[template.Id] = prs;
            agentDonePrTruncated[template.Id] = wasTruncated;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // A polling failure means we have an empty PR list but cannot know whether it is
            // complete. Treat it the same as a truncated result: set wasInputTruncated=true so
            // that StaleBranchCleaner skips the cleanup cycle rather than deleting every agent
            // branch whose issue has a terminal label. This matches the safety behaviour of the
            // old FetchAllOpenAgentPrBranchesAsync throw path, which skipped cleanup on failure.
            agentDonePrTruncated[template.Id] = true;
            _logger.Warning(ex, "Template '{TemplateName}' agent:state:done PR polling failed: {Error}",
                template.Name, ex.Message);
        }
    }

    /// <summary>
    /// Fetches open agent-created PRs from a repository provider by matching the agent branch prefix.
    /// Uses branch name prefix (<c>feature/auto-</c>) rather than label filtering because the agent
    /// applies <c>agent:state:done</c> to the <em>issue</em>, not the PR — PRs have no agent status labels.
    /// A PR from a fork is never an agent PR: its author chose the branch name. One that carries the
    /// prefix is dropped altogether, because the housekeeping loop splits the list by the prefix alone.
    /// On providers where <see cref="IPullRequestHousekeepingProvider.BranchUpdatePreservesHistory"/> is true,
    /// the list also contains human PRs with auto-merge enabled (non-draft, non-pipeline-branch).
    /// IsDraft and active-run exclusion are applied in HousekeepingService.ExecuteAsync.
    /// Returns the fetched list and a flag indicating whether the result was truncated by
    /// <paramref name="maxPages"/> before all pages were consumed.
    /// </summary>
    private static async Task<(List<PullRequestSummary> Prs, bool WasTruncated)> FetchAgentDonePullRequestsAsync(
        IRepositoryProvider repoProvider, int maxPages, CancellationToken ct)
    {
        // Fetch all open PRs (no label filter — agent:state:done is on the issue, not the PR).
        var (all, wasTruncated) = await FetchAllPagesWithTruncationAsync<PullRequestSummary>(
            (page, pageSize, token) =>
                repoProvider.ListOpenPullRequestsAsync(page, pageSize, null, token),
            maxPages, ct);

        // Keep agent-created PRs (by branch prefix, in the repository itself), plus human PRs that are
        // ready to merge, when updating them cannot rewrite the author's history.
        var keepHumanPrs = repoProvider.BranchUpdatePreservesHistory;
        all.RemoveAll(pr => pr.BranchName.StartsWith(PipelineConstants.BranchPrefix, StringComparison.Ordinal)
            ? pr.IsFromFork
            : !(keepHumanPrs && pr.HasAutoMerge && !pr.IsDraft));
        return (all, wasTruncated);
    }

    /// <summary>
    /// Polls the decomposition queue for a template (only when DecompositionEnabled).
    /// Wrapped in its own try-catch so that a decomposition failure does not discard issue/PR queues.
    /// </summary>
    private async Task PollDecompositionQueueAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        Dictionary<string, List<EpicCandidate>> decompositionQueues,
        CancellationToken ct)
    {
        decompositionQueues[template.Id] = new List<EpicCandidate>();
        if (!template.DecompositionEnabled) return;

        try
        {
            if (!_cacheManager.IssueProviders.TryGetValue(template.IssueProviderId, out var decompProvider))
            {
                _logger.Warning("Template '{TemplateName}': issue provider '{IssueProviderId}' not found in cache, skipping decomposition polling",
                    template.Name, template.IssueProviderId);
                return;
            }

            // Validate that RepoProviderId references an existing provider config (Req 1.3)
            // IssueProviderId is already validated by the provider cache lookup above.
            if (!_cacheManager.RepoProviders.ContainsKey(template.RepoProviderId))
            {
                _logger.Warning("Template '{TemplateName}': decomposition skipped — RepoProviderId '{RepoProviderId}' references non-existent provider config",
                    template.Name, template.RepoProviderId);
                return;
            }

            decompositionQueues[template.Id].AddRange(await FetchEpicCandidatesAsync(decompProvider, template.IssueProviderId, maxPagesToFetch, ct));

            // Every decomposition queue is oldest first, across all phases
            decompositionQueues[template.Id].SortByCreatedAtFifo();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Template '{TemplateName}' decomposition polling failed, issue/PR polling unaffected: {Error}",
                template.Name, ex.Message);
        }
    }

    /// <summary>
    /// Polls the template's tracker for <c>agent:triage</c> issues (only when <see cref="PipelineJobTemplate.TriageEnabled"/>).
    /// Wrapped in its own try-catch so that a triage polling failure does not discard the other queues.
    /// </summary>
    private async Task PollTriageQueueAsync(
        PipelineJobTemplate template,
        int maxPagesToFetch,
        Dictionary<string, List<TriageCandidate>> triageQueues,
        CancellationToken ct)
    {
        triageQueues[template.Id] = new List<TriageCandidate>();
        if (!template.TriageEnabled) return;

        try
        {
            if (!_cacheManager.IssueProviders.TryGetValue(template.IssueProviderId, out var provider))
            {
                _logger.Warning("Template '{TemplateName}': issue provider '{IssueProviderId}' not found in cache, skipping triage polling",
                    template.Name, template.IssueProviderId);
                return;
            }

            foreach (var issue in await FetchTriageIssuesAsync(provider, maxPagesToFetch, ct))
                triageQueues[template.Id].Add(new TriageCandidate(issue, template.IssueProviderId));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Template '{TemplateName}' triage polling failed, other polling unaffected: {Error}",
                template.Name, ex.Message);
        }
    }

    /// <summary>
    /// Adds the <c>agent:triage</c> issues of every enabled project's epic tracker to the triage queue of the project's
    /// first enabled <see cref="PipelineJobTemplate.TriageEnabled"/> template (by name), which runs them. A tracker
    /// that is both a template's tracker and the epic tracker is handled here only. Must run after
    /// <see cref="PollTemplateQueuesAsync"/>, which creates the queues. When two projects share an epic tracker, the
    /// first by name owns it.
    /// </summary>
    internal async Task AddProjectTriagesAsync(
        IReadOnlyList<PipelineProject> projects,
        IReadOnlyDictionary<string, PipelineJobTemplate> templateLookup,
        int maxPagesToFetch,
        Dictionary<string, List<TriageCandidate>> triageQueues,
        CancellationToken ct)
    {
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in projects
                     .Where(p => p.Enabled && !string.IsNullOrEmpty(p.EpicIssueProviderId))
                     .OrderBy(p => p.Name, StringComparer.Ordinal)
                     .ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            if (ct.IsCancellationRequested) break;

            await TryAddProjectTriagesAsync(project, templateLookup, maxPagesToFetch, triageQueues, claimed, ct);
        }
    }

    private async Task TryAddProjectTriagesAsync(
        PipelineProject project,
        IReadOnlyDictionary<string, PipelineJobTemplate> templateLookup,
        int maxPagesToFetch,
        Dictionary<string, List<TriageCandidate>> triageQueues,
        HashSet<string> claimed,
        CancellationToken ct)
    {
        var tracker = project.EpicIssueProviderId!;
        if (!claimed.Add(tracker))
            return;

        var executor = SelectTriageTemplate(project, templateLookup);
        if (executor is null)
            return; // no template of the project triages: the epic tracker is not polled for triage

        if (!_cacheManager.IssueProviders.TryGetValue(tracker, out var provider))
        {
            _logger.Warning("Project '{ProjectName}': epic tracker '{EpicProviderId}' not found in provider cache, skipping triage polling",
                project.Name, tracker);
            return;
        }

        // The epic tracker may also be a template's own tracker: its issues are triaged once, by the executor
        foreach (var queue in triageQueues.Values)
            queue.RemoveAll(c => c.IssueProviderId == tracker);

        if (!triageQueues.TryGetValue(executor.Id, out var executorQueue))
        {
            _logger.Information("Project '{ProjectName}': triage executor '{TemplateName}' was not polled this cycle, project triages wait",
                project.Name, executor.Name);
            return;
        }

        try
        {
            foreach (var issue in await FetchTriageIssuesAsync(provider, maxPagesToFetch, ct))
                executorQueue.Add(new TriageCandidate(issue, tracker));
            executorQueue.SortByCreatedAtFifo();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Project '{ProjectName}' triage polling of the epic tracker failed: {Error}", project.Name, ex.Message);
        }
    }

    /// <summary>The project's first enabled template (in TemplateOrder, by name) with triage on, or null.</summary>
    internal static PipelineJobTemplate? SelectTriageTemplate(
        PipelineProject project,
        IReadOnlyDictionary<string, PipelineJobTemplate> templateLookup)
    {
        foreach (var templateId in project.TemplateIds)
        {
            if (templateLookup.TryGetValue(templateId, out var template) && template.Enabled && template.TriageEnabled)
                return template;
        }
        return null;
    }

    /// <summary>
    /// Fetches <c>agent:triage</c> issues, oldest first, skipping issues that also carry
    /// <c>agent:state:in-progress</c>, <c>agent:state:review</c>, <c>agent:state:error</c> or <c>agent:state:done</c>.
    /// </summary>
    private static async Task<List<IssueSummary>> FetchTriageIssuesAsync(IIssueProvider provider, int maxPages, CancellationToken ct)
    {
        var result = await FetchAllPagesAsync<IssueSummary>(
            (page, pageSize, token) => provider.ListOpenIssuesAsync(page, pageSize, new[] { AgentLabels.Triage }, token),
            maxPages, ct);

        result.RemoveAll(issue =>
            issue.Labels.Contains(AgentLabels.InProgress) ||
            issue.Labels.Contains(AgentLabels.Review) ||
            issue.Labels.Contains(AgentLabels.Error) ||
            issue.Labels.Contains(AgentLabels.Done));

        result.SortByCreatedAtFifo();
        return result;
    }

    /// <summary>Handles a rate-limit exception: updates status, clears queues.</summary>
    private void HandleRateLimitException(
        PipelineJobTemplate template,
        RateLimitExceededException ex,
        ConcurrentDictionary<string, ConfigStatusSnapshot> templateStatuses,
        PollQueues queues)
    {
        _logger.Warning(ex, "Template '{TemplateName}' rate limited until {ResetAt}", template.Name, ex.ResetAt);
        var prevStatus = templateStatuses.TryGetValue(template.Id, out var s) ? s : ConfigStatusSnapshot.Empty;
        templateStatuses[template.Id] = prevStatus with
        {
            LastPollTime = DateTimeOffset.UtcNow,
            RateLimitResetAt = ex.ResetAt,
            IsCurrentlyPolling = false
        };
        queues.ClearForTemplate(template.Id);
    }

    /// <summary>Handles an auth error exception: evicts cached provider, updates status, clears queues.</summary>
    private async Task HandleAuthErrorExceptionAsync(
        PipelineJobTemplate template,
        Exception ex,
        ConcurrentDictionary<string, ConfigStatusSnapshot> templateStatuses,
        PollQueues queues)
    {
        _logger.Warning(ex, "Template '{TemplateName}' auth error, evicting cached provider", template.Name);
        await _cacheManager.EvictOnAuthErrorAsync(template.IssueProviderId);
        var prevStatus = templateStatuses.TryGetValue(template.Id, out var s) ? s : ConfigStatusSnapshot.Empty;
        templateStatuses[template.Id] = prevStatus with
        {
            LastPollTime = DateTimeOffset.UtcNow,
            LastError = ex.Message,
            ConsecutiveFailures = prevStatus.ConsecutiveFailures + 1,
            IsCurrentlyPolling = false
        };
        PipelineTelemetry.LoopBackoffEvents.Add(1);
        queues.ClearForTemplate(template.Id);
    }

    /// <summary>Handles a generic poll exception: updates failure status, clears queues.</summary>
    private void HandleGenericPollException(
        PipelineJobTemplate template,
        Exception ex,
        ConcurrentDictionary<string, ConfigStatusSnapshot> templateStatuses,
        PollQueues queues)
    {
        _logger.Warning(ex, "Template '{TemplateName}' poll failed: {Error}", template.Name, ex.Message);
        var prevStatus = templateStatuses.TryGetValue(template.Id, out var s) ? s : ConfigStatusSnapshot.Empty;
        templateStatuses[template.Id] = prevStatus with
        {
            LastPollTime = DateTimeOffset.UtcNow,
            LastError = ex.Message,
            ConsecutiveFailures = prevStatus.ConsecutiveFailures + 1,
            IsCurrentlyPolling = false
        };
        PipelineTelemetry.LoopBackoffEvents.Add(1);
        queues.ClearForTemplate(template.Id);
    }

    /// <summary>
    /// Adds project epics to the decomposition queues. For each enabled project with an
    /// <see cref="PipelineProject.EpicIssueProviderId"/>, polls that tracker and appends its epics to the
    /// queue of the project's executor template (the first decomposition-enabled template), so project
    /// epics and repo epics share one round-robin. Each candidate carries the epic tracker, which the run
    /// is bound to. Must run after <see cref="PollTemplateQueuesAsync"/>, which creates the queues.
    /// Projects are visited in name order; when two projects share an epic tracker, the first one owns it.
    /// </summary>
    internal async Task AddProjectEpicsAsync(
        IReadOnlyList<PipelineProject> projects,
        IReadOnlyDictionary<string, PipelineJobTemplate> templateLookup,
        int maxPagesToFetch,
        Dictionary<string, List<EpicCandidate>> decompositionQueues,
        CancellationToken ct)
    {
        var claimedEpicTrackers = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in projects
                     .Where(p => p.Enabled && !string.IsNullOrEmpty(p.EpicIssueProviderId))
                     .OrderBy(p => p.Name, StringComparer.Ordinal)
                     .ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            if (ct.IsCancellationRequested) break;

            if (!claimedEpicTrackers.Add(project.EpicIssueProviderId!))
            {
                _logger.Warning("Project '{ProjectName}': epic tracker '{EpicProviderId}' is already the epic tracker of another project, skipping project epic polling",
                    project.Name, project.EpicIssueProviderId);
                continue;
            }

            await AddSingleProjectEpicsAsync(project, templateLookup, maxPagesToFetch, decompositionQueues, ct);
        }
    }

    /// <summary>Polls one project's epic tracker and appends its epics to the executor template's queue.</summary>
    private async Task AddSingleProjectEpicsAsync(
        PipelineProject project,
        IReadOnlyDictionary<string, PipelineJobTemplate> templateLookup,
        int maxPagesToFetch,
        Dictionary<string, List<EpicCandidate>> decompositionQueues,
        CancellationToken ct)
    {
        var epicProviderId = project.EpicIssueProviderId!;

        // Validate that EpicIssueProviderId references an existing provider config in the cache
        if (!_cacheManager.IssueProviders.TryGetValue(epicProviderId, out var epicProvider))
        {
            _logger.Warning("Project '{ProjectName}': EpicIssueProviderId '{EpicProviderId}' not found in provider cache, skipping project epic polling",
                project.Name, epicProviderId);
            return;
        }

        // The first decomposition-enabled template in the project executes the project's epics
        var executor = SelectDecompositionTemplate(project, templateLookup);
        if (executor is null)
        {
            _logger.Warning("Project '{ProjectName}': no decomposition-enabled template found, skipping project epic polling",
                project.Name);
            return;
        }

        // The epic tracker may also be a template's own tracker. Its epics are this project's epics, so
        // drop the copies that template's own poll queued before anything below can fail: if the poll
        // fails, or the executor is not polled, the epics wait a cycle instead of running under that template.
        foreach (var (templateId, queue) in decompositionQueues)
        {
            if (queue.RemoveAll(c => c.IssueProviderId == epicProviderId) > 0 && !project.TemplateIds.Contains(templateId))
            {
                _logger.Warning("Project '{ProjectName}': template '{TemplateId}' of another project uses the epic tracker '{EpicProviderId}' as its own tracker; its epics are handled as this project's epics",
                    project.Name, templateId, epicProviderId);
            }
        }

        // The scheduler only dispatches the queues of templates polled this cycle; while the executor is
        // not polled (for example rate-limited), the project's epics wait with it.
        if (!decompositionQueues.TryGetValue(executor.Id, out var executorQueue))
        {
            _logger.Information("Project '{ProjectName}': executor template '{TemplateName}' was not polled this cycle, project epics wait",
                project.Name, executor.Name);
            return;
        }

        try
        {
            executorQueue.AddRange(await FetchEpicCandidatesAsync(epicProvider, epicProviderId, maxPagesToFetch, ct));
            executorQueue.SortByCreatedAtFifo();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Project '{ProjectName}' project epic polling failed: {Error}",
                project.Name, ex.Message);
        }
    }

    /// <summary>Fetches agent:next issues from a specific provider (used in multi-template mode).</summary>
    private static async Task<List<IssueSummary>> FetchAgentNextIssuesForProviderAsync(
        IIssueProvider provider, int maxPages, CancellationToken ct)
    {
        var result = await FetchAllPagesAsync<IssueSummary>(
            (page, pageSize, token) => provider.ListOpenIssuesAsync(page, pageSize, new[] { AgentLabels.Next }, token),
            maxPages, ct);

        // FIFO: oldest first
        result.SortByCreatedAtFifo();
        return result;
    }

    /// <summary>
    /// Fetches agent:next pull requests from a repository provider, filters out ineligible PRs,
    /// and orders by CreatedAt ascending (FIFO). PRs without CreatedAt sort last.
    /// With <paramref name="skipRework"/>, a PR labelled agent:rework is left out too: the rework wins.
    /// </summary>
    private static async Task<List<PullRequestSummary>> FetchAgentNextPullRequestsAsync(
        IRepositoryProvider repoProvider, int maxPages, bool skipRework, CancellationToken ct)
    {
        var result = await FetchAllPagesAsync<PullRequestSummary>(
            (page, pageSize, token) => repoProvider.ListOpenPullRequestsAsync(page, pageSize, new[] { AgentLabels.Next }, token),
            maxPages, ct);

        // Filter: skip PRs with terminal/in-progress status labels
        result.RemoveAll(pr =>
            pr.Labels.Contains(AgentLabels.Error) ||
            pr.Labels.Contains(AgentLabels.InProgress) ||
            pr.Labels.Contains(AgentLabels.Done) ||
            pr.Labels.Contains(AgentLabels.Cancelled) ||
            (skipRework && HasLabel(pr, AgentLabels.Rework)));

        // FIFO: oldest first, PRs without CreatedAt go last
        result.SortByCreatedAtFifo();
        return result;
    }

    /// <summary>
    /// Fetches the pull requests labelled agent:rework that no run works on, oldest first. The result labels of
    /// earlier runs (done, error, cancelled) do not block a rework.
    /// </summary>
    private static async Task<List<PullRequestSummary>> FetchReworkPullRequestsAsync(
        IRepositoryProvider repoProvider, int maxPages, CancellationToken ct)
    {
        var result = await FetchAllPagesAsync<PullRequestSummary>(
            (page, pageSize, token) => repoProvider.ListOpenPullRequestsAsync(page, pageSize, new[] { AgentLabels.Rework }, token),
            maxPages, ct);

        // The label is checked here as well: a provider may return more than it was asked for.
        result.RemoveAll(pr => !HasLabel(pr, AgentLabels.Rework) || HasLabel(pr, AgentLabels.InProgress));

        result.SortByCreatedAtFifo();
        return result;
    }

    private static bool HasLabel(PullRequestSummary pr, string label) =>
        pr.Labels.Contains(label, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The tracker's epics that wait for a run: <c>agent:epic</c> for phase 1, <c>agent:epic-approved</c> for phase 2, and
    /// the <c>agent:state:epic</c> epics whose sub-issues are all closed for phase 3.
    /// </summary>
    private async Task<List<EpicCandidate>> FetchEpicCandidatesAsync(
        IIssueProvider provider, string trackerId, int maxPages, CancellationToken ct)
    {
        var candidates = (await FetchEpicIssuesAsync(provider, AgentLabels.Epic, maxPages, ct))
            .Select(epic => new EpicCandidate(epic, PipelineRunType.DecompositionAnalysis, trackerId)).ToList();
        candidates.AddRange((await FetchEpicIssuesAsync(provider, AgentLabels.EpicApproved, maxPages, ct))
            .Select(epic => new EpicCandidate(epic, PipelineRunType.Decomposition, trackerId)));

        try
        {
            foreach (var epic in await FetchEpicIssuesAsync(provider, AgentLabels.EpicInProgress, maxPages, ct))
            {
                if (await AreAllPartsClosedAsync(provider, epic, ct))
                    candidates.Add(new EpicCandidate(epic, PipelineRunType.EpicReview, trackerId));
            }
        }
        catch (RateLimitExceededException ex)
        {
            // The epics found so far are kept; the waiting ones are asked for again on the next poll
            _logger.Warning(ex, "Rate limited while looking for finished epics in tracker {IssueProviderId}", trackerId);
        }

        return candidates;
    }

    /// <summary>
    /// Whether the epic has sub-issues and all of them are closed. A failed read means "not yet": the next poll asks
    /// again, and the other candidates stay.
    /// </summary>
    private async Task<bool> AreAllPartsClosedAsync(IIssueProvider provider, IssueSummary epic, CancellationToken ct)
    {
        try
        {
            var parts = await provider.ListEpicPartsAsync(epic.Identifier, ct);
            if (parts.Count == 0)
            {
                _logger.Information("Epic #{EpicIdentifier} carries {Label} but has no linked sub-issues; it is not reviewed",
                    epic.Identifier, AgentLabels.EpicInProgress);
                return false;
            }

            var open = parts.Count(p => !p.IsClosed);
            if (open > 0)
                _logger.Debug("Epic #{EpicIdentifier} waits for {OpenPartCount} of {EpicPartCount} sub-issues",
                    epic.Identifier, open, parts.Count);
            return open == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not RateLimitExceededException)
        {
            _logger.Warning(ex, "Could not read the sub-issues of epic #{EpicIdentifier}; the next poll asks again", epic.Identifier);
            return false;
        }
    }

    /// <summary>
    /// Fetches epic issues with a specific label from a provider, applies eligibility filters,
    /// and orders by CreatedAt ascending (FIFO). Used for decomposition polling.
    /// </summary>
    private static async Task<List<IssueSummary>> FetchEpicIssuesAsync(
        IIssueProvider provider, string label, int maxPages, CancellationToken ct)
    {
        var result = await FetchAllPagesAsync<IssueSummary>(
            (page, pageSize, token) => provider.ListOpenIssuesAsync(page, pageSize, new[] { label }, token),
            maxPages, ct);

        // Apply eligibility filters based on the label type:
        if (label == AgentLabels.Epic || label == AgentLabels.EpicInProgress)
        {
            // Phase 1 and phase 3: skip if also has agent:state:review, agent:state:in-progress, agent:state:error, or agent:state:done
            result.RemoveAll(issue =>
                issue.Labels.Contains(AgentLabels.Review) ||
                issue.Labels.Contains(AgentLabels.InProgress) ||
                issue.Labels.Contains(AgentLabels.Error) ||
                issue.Labels.Contains(AgentLabels.Done));
        }
        else if (label == AgentLabels.EpicApproved)
        {
            // Phase 2: skip if also has agent:state:in-progress, agent:state:error, or agent:state:done
            result.RemoveAll(issue =>
                issue.Labels.Contains(AgentLabels.InProgress) ||
                issue.Labels.Contains(AgentLabels.Error) ||
                issue.Labels.Contains(AgentLabels.Done));
        }

        // FIFO: oldest first
        result.SortByCreatedAtFifo();
        return result;
    }

    /// <summary>Fetches all pages from a paginated API up to maxPages.</summary>
    internal static async Task<List<T>> FetchAllPagesAsync<T>(
        Func<int, int, CancellationToken, Task<PagedResult<T>>> fetchPage,
        int maxPages,
        CancellationToken ct)
    {
        var (result, _) = await FetchAllPagesWithTruncationAsync(fetchPage, maxPages, ct);
        return result;
    }

    /// <summary>
    /// Fetches all pages from a paginated API up to maxPages, and indicates whether the result
    /// was truncated (i.e., stopped due to the page cap while <c>HasMore</c> was still true).
    /// </summary>
    /// <remarks>
    /// Note: when the page cap is hit, items from all fetched pages — including the page that
    /// triggered the cap — are included in the returned list. The <c>WasTruncated=true</c> flag
    /// signals "at least one more page exists that was not fetched", not "the last page is absent".
    /// Callers that use WasTruncated as a safety gate (e.g. StaleBranchCleaner) will correctly
    /// skip processing even though partial data is present.
    /// NOTE [WARNING]: This semantic asymmetry (truncated ≠ all items absent) is noted here for
    /// clarity. No action required unless the contract is tightened in future.
    /// </remarks>
    internal static async Task<(List<T> Items, bool WasTruncated)> FetchAllPagesWithTruncationAsync<T>(
        Func<int, int, CancellationToken, Task<PagedResult<T>>> fetchPage,
        int maxPages,
        CancellationToken ct)
    {
        var result = new List<T>();
        int page = 1;
        const int pageSize = PipelineConstants.DefaultPageSize;

        while (true)
        {
            var pagedResult = await fetchPage(page, pageSize, ct);
            result.AddRange(pagedResult.Items);
            if (!pagedResult.HasMore) break;
            if (page >= maxPages) return (result, true); // truncated by cap
            page++;
        }

        return (result, false);
    }

    /// <summary>Determines if an exception is an auth-related error (401/403/credential).</summary>
    internal static bool IsAuthError(Exception ex)
    {
        if (ex is HttpRequestException httpEx)
        {
            var statusCode = httpEx.StatusCode;
            return statusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
        }
        // Check for common auth-related exception messages
        var msg = ex.Message.ToLowerInvariant();
        return msg.Contains("unauthorized") || msg.Contains("forbidden") || msg.Contains("credential");
    }

    /// <summary>
    /// Clears all four queue dictionaries for a given template and marks its pull request list as incomplete.
    /// Used in error catch blocks to ensure a failed template doesn't leave stale partial data in queues.
    /// </summary>
    internal static void ClearQueuesForTemplate(
        TemplateId templateId,
        Dictionary<string, List<IssueSummary>> issueQueues,
        Dictionary<string, List<PullRequestSummary>> prQueues,
        Dictionary<string, List<EpicCandidate>> decompositionQueues,
        Dictionary<string, List<PullRequestSummary>> agentDonePrQueues,
        Dictionary<string, bool> agentDonePrTruncated)
    {
        issueQueues[templateId.Value] = new List<IssueSummary>();
        prQueues[templateId.Value] = new List<PullRequestSummary>();
        decompositionQueues[templateId.Value] = new List<EpicCandidate>();
        agentDonePrQueues[templateId.Value] = new List<PullRequestSummary>();
        // The open pull requests are unknown after a failed poll. An empty list marked as complete would let
        // StaleBranchCleaner delete the branches of open pull requests.
        agentDonePrTruncated[templateId.Value] = true;
    }

    /// <summary>
    /// Selects the executor of a project's epics (the epics in its epic tracker).
    /// Returns the first decomposition-enabled template in the project (TemplateIds are in TemplateOrder, by name).
    /// Returns null if no decomposition-enabled template exists.
    /// </summary>
    internal static PipelineJobTemplate? SelectDecompositionTemplate(
        PipelineProject project,
        IReadOnlyDictionary<string, PipelineJobTemplate> templateLookup)
    {
        foreach (var templateId in project.TemplateIds)
        {
            if (templateLookup.TryGetValue(templateId, out var template)
                && template.Enabled
                && template.DecompositionEnabled)
            {
                return template;
            }
        }

        return null;
    }
}
