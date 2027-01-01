using CodingAgent.Api.Client;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.LeaderElection;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.Services;

/// <summary>
/// Background service that periodically detects and repairs two categories of label problems:
/// <list type="bullet">
///   <item><b>Orphaned issues</b> — issues still labelled <c>agent:state:in-progress</c> with no
///   active WorkItem. These are relabelled to <c>agent:state:error</c>, unless the latest work item
///   is <c>Succeeded</c> (hub completion report was lost), in which case they receive the
///   run's final label or <c>agent:state:done</c>; a Cancelled one receives <c>agent:state:cancelled</c>
///   (or its final label).</item>
///   <item><b>Dual-label issues</b> — issues carrying more than one <c>agent:*</c> status label
///   simultaneously (e.g. <c>agent:state:in-progress</c> + <c>agent:state:done</c>), caused by
///   <c>AgentLabelOperations.SwapAsync</c> exhausting retries on the remove step. These are
///   resolved to a single label according to <see cref="AgentLabels.DualLabelResolutionPrecedence"/>.</item>
/// </list>
/// Each sweep runs four passes:
/// <list type="number">
///   <item>Pass 1 — queries <c>agent:state:in-progress</c> issues (orphan recovery + dual-label detection).</item>
///   <item>Pass 2 — queries <c>agent:state:done</c> issues (dual-label detection for terminal combos).</item>
///   <item>Pass 3 — queries <c>agent:state:error</c> issues (dual-label detection, e.g. <c>{agent:state:error, agent:next}</c>).</item>
///   <item>Pass 4 — queries <c>agent:state:needs-refinement</c> issues (dual-label detection, e.g. <c>{agent:state:needs-refinement, agent:next}</c>).</item>
/// </list>
/// Runs an initial sweep after a 60-second grace period, then sweeps at a configurable
/// interval (default 30 minutes).
/// Updated in Spec 045 to use <see cref="IPipelineApiConfigClient"/> instead of direct
/// store interfaces (Req 1.2 F5).
/// After the passes, the open pull requests with <c>agent:state:in-progress</c> in the templates' repositories are
/// repaired after their review and rework runs. With two or more status labels they keep <c>agent:rework</c>, else
/// the final label (<see cref="AgentLabels.TerminalLabels"/>) that comes first by precedence; in every other case they
/// get the label of the latest work item's outcome. Pull requests without <c>agent:state:in-progress</c> are not checked.
/// Leader-gated (Spec 047 gap fix): only the leader Scheduler replica runs sweeps so that
/// multiple replicas do not redundantly hammer the issue provider API.
/// </summary>
public sealed class OrphanedLabelRecoveryService : PeriodicSweepService
{
    private const int MinimumSweepIntervalMinutes = 5;
    private static readonly DispatchEligibilityEvaluator _eligibilityEvaluator = new();

    private readonly IRunActivityQuery _runService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IProviderFactory _providerFactory;
    private readonly ILabelService _labelService;
    private readonly ILeaderGate? _leaderGate;
    private readonly ILogger _logger;

    public OrphanedLabelRecoveryService(
        IRunActivityQuery runService,
        IServiceScopeFactory scopeFactory,
        IProviderFactory providerFactory,
        ILabelService labelService,
        ILeaderGate? leaderGate,
        ILogger logger)
        : this(runService, scopeFactory, providerFactory, labelService, leaderGate, logger, gracePeriod: default)
    {
    }

    /// <summary>
    /// Internal constructor for testing — allows overriding the grace period to avoid 60s real-time waits.
    /// </summary>
    internal OrphanedLabelRecoveryService(
        IRunActivityQuery runService,
        IServiceScopeFactory scopeFactory,
        IProviderFactory providerFactory,
        ILabelService labelService,
        ILeaderGate? leaderGate,
        ILogger logger,
        TimeSpan gracePeriod,
        TimeProvider? timeProvider = null)
        : base(
            "Orphaned label recovery",
            logger.ForContext<OrphanedLabelRecoveryService>(),
            gracePeriod,
            TimeSpan.FromMinutes(PipelineConstants.DefaultOrphanedLabelSweepIntervalMinutes),
            timeProvider)
    {
        _runService = runService;
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        _providerFactory = providerFactory;
        _labelService = labelService;
        _leaderGate = leaderGate;
        _logger = Logger;
    }

    /// <summary>
    /// Loads the sweep interval from the pipeline config, clamping to the minimum.
    /// Falls back to 30 minutes when the read fails or times out.
    /// Creates its own short-lived scope so the HttpClient is released after the read.
    /// </summary>
    protected override async Task<TimeSpan> LoadSweepIntervalAsync(CancellationToken ct)
    {
        var intervalMinutes = PipelineConstants.DefaultOrphanedLabelSweepIntervalMinutes;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var configClient = scope.ServiceProvider.GetRequiredService<IPipelineApiConfigClient>();
            var config = await configClient.GetPipelineConfigAsync(ct);
            intervalMinutes = Math.Max(config.OrphanedLabelSweepIntervalMinutes, MinimumSweepIntervalMinutes);
            if (intervalMinutes != config.OrphanedLabelSweepIntervalMinutes)
            {
                _logger.Warning("OrphanedLabelSweepIntervalMinutes ({Configured}) is below minimum, clamping to {Min} min",
                    config.OrphanedLabelSweepIntervalMinutes, MinimumSweepIntervalMinutes);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Warning(ex, "Orphaned label recovery: failed to load config — using default interval");
        }

        _logger.Information("Orphaned label recovery: sweep interval set to {Interval} min", intervalMinutes);
        return TimeSpan.FromMinutes(intervalMinutes);
    }

    protected override Task SweepAsync(CancellationToken ct) => RecoverOrphanedLabelsAsync(ct);

    /// <summary>
    /// Exposed for testing: runs a single recovery sweep synchronously without
    /// going through the BackgroundService timer. In production, sweeps are
    /// triggered by <see cref="PeriodicSweepService"/>.
    /// </summary>
    internal Task SweepOnceForTestAsync(CancellationToken ct) => RecoverOrphanedLabelsAsync(ct);

    private async Task RecoverOrphanedLabelsAsync(CancellationToken ct)
    {
        // Gate check: skip when not the leader so multiple replicas don't redundantly
        // hammer the issue provider API. Null gate = unconditional (dev / single-replica).
        // Placing the check here (rather than at each call site) ensures both the initial
        // sweep and every periodic tick are gated consistently.
        if (_leaderGate is { IsLeader: false })
        {
            _logger.Debug("OrphanedLabelRecovery: skipping sweep — not the leader");
            return;
        }

        // Link LeaderToken so that in-flight label writes are cancelled immediately on
        // leadership loss, preventing the former leader from racing the new leader.
        // ILeaderGate.LeaderToken is documented as: "cancelled when leadership is lost —
        // pass this token linked with the host stop token to in-flight work."
        using var linked = _leaderGate is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, _leaderGate.LeaderToken)
            : null;
        var sweepCt = linked?.Token ?? ct;

        // Resolve both API clients from a single short-lived scope for this sweep so each
        // sweep gets fresh HttpClient instances. The scope is disposed after the sweep
        // completes, returning the clients to the IHttpClientFactory pool for connection
        // recycling (90s PooledConnectionLifetime).
        await using var scope = _scopeFactory.CreateAsyncScope();
        var configClient = scope.ServiceProvider.GetRequiredService<IPipelineApiConfigClient>();
        var workItemClient = scope.ServiceProvider.GetRequiredService<IPipelineApiWorkItemClient>();

        var templates = await configClient.GetAllTemplatesAsync(sweepCt);
        var projects = await configClient.GetProjectsAsync(sweepCt);

        // The templates' trackers plus every enabled project's epic tracker, where project epics
        // carry their labels. Deduplicated: an epic tracker may also be a template's tracker.
        var issueProviderIds = templates
            .Select(t => t.IssueProviderId)
            .Concat(projects.Where(p => p.Enabled).Select(p => p.EpicIssueProviderId))
            .OfType<string>()
            .Where(id => id.Length > 0)
            .Distinct()
            .ToList();

        if (issueProviderIds.Count == 0)
        {
            _logger.Information("Orphaned label recovery: no trackers configured, skipping");
            return;
        }

        _logger.Information("Orphaned label recovery: scanning {Count} issue provider(s)", issueProviderIds.Count);

        var recoveredCount = 0;

        foreach (var providerConfigId in issueProviderIds)
        {
            // Shared deduplication set for all four passes within this provider's sweep.
            // An issue carrying two agent:* status labels may be returned by multiple pass queries
            // (e.g. {agent:state:in-progress, agent:state:done} surfaces in both Pass 1 and Pass 2;
            // {agent:state:done, agent:state:error} surfaces in both Pass 2 and Pass 3). Each pass records the
            // identifier of every issue it successfully resolves so subsequent passes can skip it
            // and avoid a double-swap (duplicate-add + not-found-remove on the second call).
            // The identifier is added only on success — a failed swap must not block a later pass
            // from retrying the same issue.
            var resolvedIdentifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                recoveredCount += await ScanProviderAsync(providerConfigId, resolvedIdentifiers, configClient, workItemClient, sweepCt);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Orphaned label recovery: failed to scan provider {ProviderId}", providerConfigId);
            }

            try
            {
                recoveredCount += await ScanProviderForDualLabelIssuesAsync(providerConfigId, resolvedIdentifiers, AgentLabels.Done, configClient, workItemClient, sweepCt);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Dual-label recovery (pass 2/done): failed to scan provider {ProviderId}", providerConfigId);
            }

            try
            {
                recoveredCount += await ScanProviderForDualLabelIssuesAsync(providerConfigId, resolvedIdentifiers, AgentLabels.Error, configClient, workItemClient, sweepCt);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Dual-label recovery (pass 3/error): failed to scan provider {ProviderId}", providerConfigId);
            }

            try
            {
                recoveredCount += await ScanProviderForDualLabelIssuesAsync(providerConfigId, resolvedIdentifiers, AgentLabels.NeedsRefinement, configClient, workItemClient, sweepCt);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Dual-label recovery (pass 4/needs-refinement): failed to scan provider {ProviderId}", providerConfigId);
            }
        }

        recoveredCount += await RecoverOrphanedReviewLabelsAsync(templates, configClient, workItemClient, sweepCt);

        // TODO: recoveredCount conflates orphan recovery and dual-label resolution into a single counter.
        // Operational logs cannot distinguish between the two recovery types without additional instrumentation.
        // Consider splitting into separate counters (orphanRecoveredCount / dualLabelResolvedCount) and
        // logging them individually for better observability.
        _logger.Information("Orphaned label recovery complete: {Count} issue(s) recovered", recoveredCount);
    }

    private async Task<int> RecoverOrphanedReviewLabelsAsync(
        IReadOnlyList<PipelineJobTemplate> templates,
        IPipelineApiConfigClient configClient,
        IPipelineApiWorkItemClient workItemClient,
        CancellationToken ct)
    {
        // Review runs label the pull request, not an issue. Their work items are keyed by the repository.
        var repoProviderIds = templates
            .Select(t => t.RepoProviderId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (repoProviderIds.Count > 0)
        {
            var repoConfigs = await configClient.GetProviderConfigsWithSecretsAsync(ProviderKind.Repository, ct) ?? [];
            var recovered = 0;
            foreach (var repoProviderId in repoProviderIds)
            {
                try
                {
                    recovered += await ScanRepositoryForOrphanedReviewsAsync(repoProviderId, repoConfigs, workItemClient, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warning(ex, "Orphaned label recovery: failed to scan pull requests of repository provider {ProviderId}", repoProviderId);
                }
            }

            return recovered;
        }

        return 0;
    }

    /// <summary>
    /// Pull requests of one repository that still carry agent:state:in-progress without an active review or rework work item
    /// get one status label: agent:rework when they have it, else a final label they carry, else the label of the latest
    /// work item's outcome: its final label, else agent:state:done when it Succeeded or agent:state:cancelled when it was
    /// Cancelled; otherwise agent:state:error.
    /// </summary>
    private async Task<int> ScanRepositoryForOrphanedReviewsAsync(
        string repoProviderId, IReadOnlyList<ProviderConfig> repoConfigs, IPipelineApiWorkItemClient workItemClient, CancellationToken ct)
    {
        var config = repoConfigs.FirstOrDefault(p => p.Id == repoProviderId);
        if (config is null)
        {
            _logger.Debug("Orphaned label recovery: repository provider config {ProviderId} not found", repoProviderId);
            return 0;
        }

        await using var repository = _providerFactory.CreateRepositoryProvider(config);

        var recovered = 0;
        var page = 1;
        const int pageSize = 100;
        var labels = new[] { AgentLabels.InProgress };

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var result = await repository.ListOpenPullRequestsAsync(page, pageSize, labels, ct);

            foreach (var pr in result.Items)
            {
                if (await TryRecoverSingleReviewAsync(pr, repository, repoProviderId, workItemClient, ct))
                    recovered++;
            }

            if (!result.HasMore)
                break;

            page++;
        }

        return recovered;
    }

    private async Task<bool> TryRecoverSingleReviewAsync(
        PullRequestSummary pr, IRepositoryProvider repository, string repoProviderId,
        IPipelineApiWorkItemClient workItemClient, CancellationToken ct)
    {
        if (_runService.IsIssueBeingProcessed(pr.Identifier, repoProviderId)
            || _runService.WasRecentlyCompleted(pr.Identifier, repoProviderId))
        {
            _logger.Debug("Orphaned label recovery: pull request {Identifier} is active or completed recently, skipping", pr.Identifier);
            return false;
        }

        // Before the labels are looked at: a run that is starting shows two of them for a moment.
        try
        {
            if (await workItemClient.IsIssueDistributedAsync(pr.Identifier, repoProviderId, ct))
            {
                _logger.Debug("Orphaned label recovery: pull request {Identifier} has an active review, skipping", pr.Identifier);
                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex,
                "Orphaned label recovery: IsIssueDistributed check failed for pull request {Identifier}, skipping to avoid false-positive",
                pr.Identifier);
            return false;
        }

        var currentPr = await ReadInProgressPullRequestAsync(pr, repository, ct);
        if (currentPr is null)
            return false;

        var statusLabels = StatusLabels(currentPr.Labels);
        var label = LabelToKeepOnPullRequest(statusLabels);
        if (label is not null)
        {
            _logger.Information(
                "Dual-label recovery: pull request {Identifier} on repository provider {ProviderId} has labels [{Labels}] — keeping {Keep}",
                pr.Identifier, repoProviderId, string.Join(", ", statusLabels), label);
        }
        else
        {
            WorkItemLatestOutcome? latest;
            try
            {
                latest = await workItemClient.GetLatestOutcomeAsync(pr.Identifier, repoProviderId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex,
                    "Orphaned label recovery: latest-outcome check failed for pull request {Identifier}, skipping to avoid false-positive",
                    pr.Identifier);
                return false;
            }

            // A cancelled review is not an error: same label as the normal path, as for issues.
            label = LabelForLatestOutcome(latest);
            _logger.Information(
                "Orphaned label recovery: pull request {Identifier} on repository provider {ProviderId} has agent:state:in-progress and no active review — swapping to {Label}",
                pr.Identifier, repoProviderId, label);
        }

        return await _labelService.TrySwapLabelAsync(
            repoProviderId, pr.Identifier, label, LabelTargetKind.PullRequest,
            _logger, "OrphanedLabelRecovery.ScanRepositoryForOrphanedReviewsAsync", ct);
    }

    /// <summary>
    /// Reads the pull request again, because the list may be stale. Null when it is to be left alone: the read failed, it
    /// is no longer open, or it no longer carries agent:state:in-progress.
    /// </summary>
    private async Task<PullRequestSummary?> ReadInProgressPullRequestAsync(
        PullRequestSummary pr, IRepositoryProvider repository, CancellationToken ct)
    {
        PullRequestSummary? currentPr;
        try
        {
            currentPr = await repository.GetOpenPullRequestAsync(pr.Number, ct);
        }
        // A timeout of the provider is an OperationCanceledException too: only the sweep's own cancellation ends the sweep.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.Warning(ex, "Orphaned label recovery: failed to fetch current labels for pull request {Identifier}, skipping", pr.Identifier);
            return null;
        }

        if (currentPr is null || !currentPr.Labels.Contains(AgentLabels.InProgress, StringComparer.OrdinalIgnoreCase))
        {
            _logger.Debug("Orphaned label recovery: pull request {Identifier} is no longer open or in progress, skipping", pr.Identifier);
            return null;
        }

        return currentPr;
    }

    /// <summary>
    /// The label an in-progress pull request keeps among its status labels, or null when the latest work item's outcome
    /// decides. A swap removes all other status labels, so agent:rework wins: it is a person's request. It can also be left
    /// over from a run that picked the rework up and then died; that rework starts again, which costs less than a lost request.
    /// </summary>
    private static string? LabelToKeepOnPullRequest(List<string> statusLabels)
    {
        if (statusLabels.Contains(AgentLabels.Rework, StringComparer.OrdinalIgnoreCase))
            return AgentLabels.Rework;

        return FirstByPrecedence(statusLabels) is { } first && AgentLabels.TerminalLabels.Contains(first) ? first : null;
    }

    private async Task<int> ScanProviderAsync(
        string providerConfigId,
        HashSet<string> resolvedIdentifiers,
        IPipelineApiConfigClient configClient,
        IPipelineApiWorkItemClient workItemClient,
        CancellationToken ct)
    {
        var allProviders = await configClient.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, ct);
        var providerConfig = allProviders.FirstOrDefault(p => p.Id == providerConfigId);
        if (providerConfig is null)
        {
            _logger.Warning("Orphaned label recovery: provider config {ProviderId} not found", providerConfigId);
            return 0;
        }

        await using var issueProvider = _providerFactory.CreateIssueProvider(providerConfig);

        var recovered = 0;
        var page = 1;
        const int pageSize = 100;
        var labels = new[] { AgentLabels.InProgress };

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var result = await issueProvider.ListOpenIssuesAsync(page, pageSize, labels, ct);

            foreach (var issue in result.Items)
            {
                var activeResult = _eligibilityEvaluator.EvaluateActiveElsewhere(
                    isBeingProcessed: _runService.IsIssueBeingProcessed(issue.Identifier, providerConfigId),
                    isInActiveSet: false); // OrphanedLabelRecoveryService has no in-cycle snapshot
                if (!activeResult.IsEligible)
                    continue;

                if (await TryRecoverSingleIssueAsync(issue, issueProvider, providerConfigId, workItemClient, ct))
                {
                    recovered++;
                    // Record every issue resolved (either as orphan or dual-label) so that
                    // Pass 2 can skip it and avoid a double-swap within the same sweep.
                    resolvedIdentifiers.Add(issue.Identifier);
                }
            }

            if (!result.HasMore)
                break;

            page++;
        }

        return recovered;
    }

    private async Task<bool> TryRecoverSingleIssueAsync(
        IssueSummary issue,
        IIssueProvider issueProvider,
        string providerConfigId,
        IPipelineApiWorkItemClient workItemClient,
        CancellationToken ct)
    {
        // Defense 2: cheap in-memory grace-period check before any API calls.
        if (_runService.WasRecentlyCompleted(issue.Identifier, providerConfigId))
        {
            _logger.Debug("Orphaned label recovery: issue {Identifier} completed recently, skipping", issue.Identifier);
            return false;
        }

        // Defense 3: authoritative WorkItem check — skip if a live agent is running.
        try
        {
            if (await workItemClient.IsIssueDistributedAsync(issue.Identifier, providerConfigId, ct))
            {
                _logger.Debug("Orphaned label recovery: issue {Identifier} has an active WorkItem, skipping", issue.Identifier);
                return false;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Orphaned label recovery: IsIssueDistributed check failed for issue {Identifier}, skipping to avoid false-positive",
                issue.Identifier);
            return false;
        }

        // Defense 1: re-fetch current labels — ListOpenIssuesAsync result may be stale.
        IssueDetail currentIssue;
        try
        {
            currentIssue = await issueProvider.GetIssueAsync(issue.Identifier, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Orphaned label recovery: failed to fetch current labels for issue {Identifier}, skipping", issue.Identifier);
            return false;
        }

        // Pass 1 — dual-label check: if the issue has multiple non-generated agent:* labels,
        // route to the dual-label resolver instead of the orphan resolver.
        var agentLabels = StatusLabels(currentIssue.Labels);
        if (agentLabels.Count >= 2)
        {
            _logger.Information(
                "Dual-label recovery (pass 1): issue {Identifier} on provider {ProviderId} has {Count} agent labels [{Labels}] — resolving",
                issue.Identifier, providerConfigId, agentLabels.Count, string.Join(", ", agentLabels));
            return await TryResolveDualLabelIssueAsync(currentIssue, issue, providerConfigId, ct);
        }

        // Standard orphan check: issue should still have agent:state:in-progress and no terminal label.
        if (AgentLabels.TerminalLabels.Any(tl => currentIssue.Labels.Contains(tl, StringComparer.OrdinalIgnoreCase)))
        {
            _logger.Debug("Orphaned label recovery: issue {Identifier} already has terminal label, skipping", issue.Identifier);
            return false;
        }

        // Before assuming genuinely orphaned, check the latest work item's outcome.
        // If the run actually Succeeded but the hub completion report was lost, applying
        // agent:state:error would be a false positive. Use the final label from the result payload
        // when present (e.g. agent:next for ConflictRestart), falling back to agent:state:done.
        WorkItemLatestOutcome? latest;
        try
        {
            latest = await workItemClient.GetLatestOutcomeAsync(issue.Identifier, providerConfigId, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Orphaned label recovery: latest-outcome check failed for issue {Identifier}, skipping to avoid false-positive",
                issue.Identifier);
            return false;
        }

        var label = LabelForLatestOutcome(latest);
        // A succeeded or cancelled work item here means that its completion got lost.
        var level = latest?.Status is WorkItemStatus.Succeeded or WorkItemStatus.Cancelled
            ? LogEventLevel.Warning
            : LogEventLevel.Information;
        _logger.Write(level,
            "Orphaned label recovery: issue {Identifier} on provider {ProviderId} has no active run and no terminal label (latest work item: {Status}) — swapping to {Label}",
            issue.Identifier, providerConfigId, latest?.Status, label);
        return await _labelService.TrySwapLabelAsync(
            providerConfigId, issue.Identifier, label, LabelTargetKind.Issue,
            _logger, "OrphanedLabelRecovery.TryRecoverSingleIssueAsync", ct);
    }

    /// <summary>
    /// The label for work that carries agent:state:in-progress but has no active run: the one the normal completion path sets
    /// for a succeeded or cancelled work item, agent:state:error for everything else.
    /// </summary>
    private static string LabelForLatestOutcome(WorkItemLatestOutcome? latest) =>
        latest?.Status is WorkItemStatus.Succeeded or WorkItemStatus.Cancelled
            ? CompletionOutcomeResolver.ResolveAgentLabel(latest.Status, latest.FinalLabel) ?? AgentLabels.Error
            : AgentLabels.Error;

    // ── Dual-label sweep (Passes 2, 3, 4) ────────────────────────────────

    /// <summary>
    /// Queries open issues bearing <paramref name="primaryLabel"/> and resolves any that carry an
    /// additional <c>agent:*</c> status label alongside it, according to
    /// <see cref="AgentLabels.DualLabelResolutionPrecedence"/>.
    /// <para>
    /// Used by:
    /// <list type="bullet">
    ///   <item>Pass 2 — <c>agent:state:done</c> (terminal issues that won't surface in the orphan pass).</item>
    ///   <item>Pass 3 — <c>agent:state:error</c> (e.g. <c>{agent:state:error, agent:next}</c>).</item>
    ///   <item>Pass 4 — <c>agent:state:needs-refinement</c> (e.g. <c>{agent:state:needs-refinement, agent:next}</c>).</item>
    /// </list>
    /// </para>
    /// Issues already resolved in the same sweep are skipped via
    /// <paramref name="resolvedIdentifiers"/> to prevent double-swapping.
    /// </summary>
    private async Task<int> ScanProviderForDualLabelIssuesAsync(
        string providerConfigId,
        HashSet<string> resolvedIdentifiers,
        string primaryLabel,
        IPipelineApiConfigClient configClient,
        IPipelineApiWorkItemClient workItemClient,
        CancellationToken ct)
    {
        var allProviders = await configClient.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, ct);
        var providerConfig = allProviders.FirstOrDefault(p => p.Id == providerConfigId);
        if (providerConfig is null)
        {
            _logger.Warning("Dual-label recovery: provider config {ProviderId} not found", providerConfigId);
            return 0;
        }

        await using var issueProvider = _providerFactory.CreateIssueProvider(providerConfig);

        var resolved = 0;
        var page = 1;
        const int pageSize = 100;
        var labels = new[] { primaryLabel };

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var result = await issueProvider.ListOpenIssuesAsync(page, pageSize, labels, ct);

            foreach (var issue in result.Items)
            {
                // Skip issues already resolved in this sweep (by any earlier pass).
                // An issue carrying two agent:* labels may be returned by multiple pass queries —
                // e.g. {agent:state:done, agent:state:error} appears in both the Pass 2 agent:state:done query and
                // the Pass 3 agent:state:error query. The first pass to resolve it records the identifier
                // here; subsequent passes skip it to prevent a double-swap (duplicate-add +
                // not-found-remove on the second SwapLabelAsync call) within a single sweep.
                if (resolvedIdentifiers.Contains(issue.Identifier))
                {
                    _logger.Debug(
                        "Dual-label recovery: issue {Identifier} already resolved in this sweep, skipping",
                        issue.Identifier);
                    continue;
                }

                if (await TryResolveSingleDualLabelIssueAsync(issue, issueProvider, providerConfigId, workItemClient, ct))
                {
                    resolved++;
                    // Record the resolved identifier so later passes (e.g. Pass 3 after Pass 2,
                    // or Pass 4 after Pass 3) skip this issue and avoid a double-swap.
                    // Only added on success — a failed swap must not block a later pass from retrying.
                    resolvedIdentifiers.Add(issue.Identifier);
                }
            }

            if (!result.HasMore)
                break;

            page++;
        }

        return resolved;
    }

    private async Task<bool> TryResolveSingleDualLabelIssueAsync(
        IssueSummary issue,
        IIssueProvider issueProvider,
        string providerConfigId,
        IPipelineApiWorkItemClient workItemClient,
        CancellationToken ct)
    {
        // The list already carries the labels, and most of these issues have only one status label: they need no further
        // read. An issue whose second label is newer than the list is found by the next sweep.
        if (StatusLabels(issue.Labels).Count < 2)
            return false;

        // Skip if a live agent is actively processing this issue (Defense 3).
        // Fail-safe: skip on API error to avoid interfering with a legitimate run.
        bool isDistributed;
        try
        {
            isDistributed = await workItemClient.IsIssueDistributedAsync(issue.Identifier, providerConfigId, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Dual-label recovery: IsIssueDistributed check failed for issue {Identifier}, skipping",
                issue.Identifier);
            return false;
        }

        if (isDistributed)
        {
            _logger.Debug("Dual-label recovery: issue {Identifier} has an active WorkItem, skipping", issue.Identifier);
            return false;
        }

        // Defense 1: re-fetch to avoid acting on stale list data.
        IssueDetail currentIssue;
        try
        {
            currentIssue = await issueProvider.GetIssueAsync(issue.Identifier, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Dual-label recovery: failed to fetch current labels for issue {Identifier}, skipping", issue.Identifier);
            return false;
        }

        return await TryResolveDualLabelIssueAsync(currentIssue, issue, providerConfigId, ct);
    }

    /// <summary>The <c>agent:*</c> status labels among <paramref name="labels"/>, without the independent <c>agent:generated</c>.</summary>
    private static List<string> StatusLabels(IReadOnlyList<string> labels) =>
        labels.Where(l => AgentLabels.DualLabelResolutionPrecedence.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();

    /// <summary>The first of <paramref name="statusLabels"/> in <see cref="AgentLabels.DualLabelResolutionPrecedence"/>.</summary>
    private static string? FirstByPrecedence(List<string> statusLabels) =>
        AgentLabels.DualLabelResolutionPrecedence.FirstOrDefault(p => statusLabels.Contains(p, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves a dual-label issue by determining which label to keep (via
    /// <see cref="AgentLabels.DualLabelResolutionPrecedence"/>) and swapping to it.
    /// Returns <c>false</c> if the issue has fewer than 2 qualifying labels (idempotent).
    /// </summary>
    /// <param name="currentIssue">Re-fetched issue detail (not the stale list result).</param>
    /// <param name="issueSummary">Original summary used for the swap call identifier.</param>
    /// <param name="providerConfigId">Provider the issue belongs to.</param>
    /// <param name="ct">Cancellation token.</param>
    // TODO: This method uses issueSummary.Identifier for the SwapLabelAsync call rather than
    // currentIssue.Identifier. Both should be identical in practice, but if a provider ever returns
    // a different identifier between list and detail endpoints (e.g. due to a mapping quirk), the swap
    // would target the stale list identifier rather than the authoritative detail identifier. Consider
    // using currentIssue.Identifier in the TrySwapToDualLabelResolutionAsync call to make the re-fetch
    // authoritative end-to-end. Pass 2 (ScanProviderForDualLabelIssuesAsync) is more at risk than
    // Pass 1 because Pass 2's issue variable comes from a separate list query with no shared ancestry
    // with currentIssue.
    private async Task<bool> TryResolveDualLabelIssueAsync(
        IssueDetail currentIssue, IssueSummary issueSummary, string providerConfigId, CancellationToken ct)
    {
        // Collect agent:* labels present on this issue, excluding agent:generated (orthogonal).
        var agentLabels = StatusLabels(currentIssue.Labels);

        if (agentLabels.Count < 2)
            return false; // Already a single label — idempotent.

        // Find the label with the highest precedence (lowest index in DualLabelResolutionPrecedence).
        var labelToKeep = FirstByPrecedence(agentLabels);

        if (labelToKeep is null)
            return false; // Defensive: no matching precedence entry.

        _logger.Information(
            "Dual-label recovery: issue {Identifier} on provider {ProviderId} has labels [{Labels}] — keeping {Keep}",
            currentIssue.Identifier, providerConfigId,
            string.Join(", ", agentLabels), labelToKeep);

        // TODO: TrySwapToDualLabelResolutionAsync calls SwapLabelAsync (add-before-remove). When the
        // winning label (labelToKeep) is already present on the issue (e.g. agent:state:done in the common
        // [agent:state:in-progress, agent:state:done] case), the add step may be a no-op or may throw a 422 from the
        // provider API depending on how SwapLabelAsync handles duplicate-add. If the provider throws on
        // duplicate-add, the catch block in TrySwapToDualLabelResolutionAsync logs a warning and returns
        // false, leaving the issue unresolved until the next sweep. Verify that the IIssueProvider
        // implementation (e.g. GitHub) treats adding an already-present label as a no-op rather than an error.
        return await TrySwapToDualLabelResolutionAsync(issueSummary, providerConfigId, labelToKeep, ct);
    }

    /// <summary>
    /// Swaps the issue's label to <paramref name="labelToKeep"/>, removing all other agent labels.
    /// Uses <see cref="LabelServiceExtensions.TrySwapLabelAsync"/> so that non-OCE exceptions are
    /// swallowed (logged as Warning) rather than propagated.
    /// Returns <c>true</c> if the swap was applied, <c>false</c> if a non-fatal exception was swallowed.
    /// </summary>
    // TODO: This method calls SwapLabelAsync (add-before-remove), the same operation that caused the
    // original dual-label state. If the GitHub API is transiently unavailable during the remove step,
    // SwapAsync will exhaust retries and silently swallow the error (throwOnRemoveExhaustion: false),
    // leaving the issue in a dual-label state again (potentially with a different pair of labels).
    // The sweep will retry on the next tick, but a prolonged API outage causes indefinite oscillation.
    // This is a known failure mode that cannot be avoided without a different removal API. The sweep's
    // retry-on-next-tick behaviour is the intended recovery path.
    private async Task<bool> TrySwapToDualLabelResolutionAsync(
        IssueSummary issue, string providerConfigId, string labelToKeep, CancellationToken ct)
    {
        return await _labelService.TrySwapLabelAsync(
            providerConfigId, issue.Identifier, labelToKeep, LabelTargetKind.Issue,
            _logger, "OrphanedLabelRecovery.TrySwapToDualLabelResolutionAsync", ct);
    }
}
