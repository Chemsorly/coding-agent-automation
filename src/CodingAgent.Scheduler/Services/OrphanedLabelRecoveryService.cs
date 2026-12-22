using CodingAgent.Api.Client;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.LeaderElection;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.Services;

/// <summary>
/// Background service that periodically detects and repairs two categories of label problems:
/// <list type="bullet">
///   <item><b>Orphaned issues</b> — issues still labelled <c>agent:in-progress</c> with no
///   active WorkItem. These are relabelled to <c>agent:error</c>, unless the latest work item
///   is <c>Succeeded</c> (hub completion report was lost), in which case they receive the
///   run's final label or <c>agent:done</c>; a Cancelled one receives <c>agent:cancelled</c>
///   (or its final label).</item>
///   <item><b>Dual-label issues</b> — issues carrying more than one <c>agent:*</c> status label
///   simultaneously (e.g. <c>agent:in-progress</c> + <c>agent:done</c>), caused by
///   <c>AgentLabelOperations.SwapAsync</c> exhausting retries on the remove step. These are
///   resolved to a single label according to <see cref="AgentLabels.DualLabelResolutionPrecedence"/>.</item>
/// </list>
/// Each sweep runs four passes:
/// <list type="number">
///   <item>Pass 1 — queries <c>agent:in-progress</c> issues (orphan recovery + dual-label detection).</item>
///   <item>Pass 2 — queries <c>agent:done</c> issues (dual-label detection for terminal combos).</item>
///   <item>Pass 3 — queries <c>agent:error</c> issues (dual-label detection, e.g. <c>{agent:error, agent:next}</c>).</item>
///   <item>Pass 4 — queries <c>agent:needs-refinement</c> issues (dual-label detection, e.g. <c>{agent:needs-refinement, agent:next}</c>).</item>
/// </list>
/// Runs an initial sweep after a 60-second grace period, then sweeps at a configurable
/// interval (default 30 minutes).
/// Updated in Spec 045 to use <see cref="IPipelineApiConfigClient"/> instead of direct
/// store interfaces (Req 1.2 F5).
/// Pull requests of the templates' repositories are swept the same way for review runs.
/// Leader-gated (Spec 047 gap fix): only the leader Scheduler replica runs sweeps so that
/// multiple replicas do not redundantly hammer the issue provider API.
/// </summary>
public sealed class OrphanedLabelRecoveryService : BackgroundService
{
    private static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromSeconds(60);
    private const int MinimumSweepIntervalMinutes = 5;
    private static readonly DispatchEligibilityEvaluator _eligibilityEvaluator = new();

    private readonly IRunActivityQuery _runService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IProviderFactory _providerFactory;
    private readonly ILabelService _labelService;
    private readonly ILeaderGate? _leaderGate;
    private readonly ILogger _logger;
    private readonly TimeSpan _gracePeriod;

    public OrphanedLabelRecoveryService(
        IRunActivityQuery runService,
        IServiceScopeFactory scopeFactory,
        IProviderFactory providerFactory,
        ILabelService labelService,
        ILeaderGate? leaderGate,
        ILogger logger)
        : this(runService, scopeFactory, providerFactory, labelService, leaderGate, logger, DefaultGracePeriod)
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
        TimeSpan gracePeriod)
    {
        _runService = runService;
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        _providerFactory = providerFactory;
        _labelService = labelService;
        _leaderGate = leaderGate;
        _logger = logger.ForContext<OrphanedLabelRecoveryService>();
        _gracePeriod = gracePeriod == default ? DefaultGracePeriod : gracePeriod;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _logger.Information("Orphaned label recovery: waiting {GracePeriod} for agents to reconnect", _gracePeriod);
            await Task.Delay(_gracePeriod, stoppingToken);

            await RunInitialSweepAsync(stoppingToken);

            var intervalMinutes = await LoadSweepIntervalAsync(stoppingToken);
            _logger.Information("Orphaned label recovery: sweep interval set to {Interval} min", intervalMinutes);

            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RecoverOrphanedLabelsAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warning(ex, "Orphaned label recovery sweep failed — will retry next interval");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.Information("Orphaned label recovery service stopping"); // NOSONAR S6667 — expected shutdown cancellation; the message says so
        }
    }

    /// <summary>
    /// Runs the first sweep immediately after the grace period.
    /// Wrapped in try-catch so transient failures do not kill the service permanently.
    /// </summary>
    private async Task RunInitialSweepAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RecoverOrphanedLabelsAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Orphaned label recovery: initial sweep failed — will continue to periodic loop");
        }
    }

    /// <summary>
    /// Loads the sweep interval from the pipeline config, clamping to the minimum.
    /// Falls back to 30 minutes on transient config load failure.
    /// Creates its own short-lived scope so the HttpClient is released after the read.
    /// </summary>
    private async Task<int> LoadSweepIntervalAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var configClient = scope.ServiceProvider.GetRequiredService<IPipelineApiConfigClient>();
            var config = await configClient.GetPipelineConfigAsync(stoppingToken);
            var intervalMinutes = Math.Max(config.OrphanedLabelSweepIntervalMinutes, MinimumSweepIntervalMinutes);
            if (intervalMinutes != config.OrphanedLabelSweepIntervalMinutes)
            {
                _logger.Warning("OrphanedLabelSweepIntervalMinutes ({Configured}) is below minimum, clamping to {Min} min",
                    config.OrphanedLabelSweepIntervalMinutes, MinimumSweepIntervalMinutes);
            }
            return intervalMinutes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Orphaned label recovery: failed to load config — using default interval");
            return 30; // DefaultOrphanedLabelSweepIntervalMinutes
        }
    }

    /// <summary>
    /// Exposed for testing: runs a single recovery sweep synchronously without
    /// going through the BackgroundService timer. In production, sweeps are
    /// triggered by <see cref="ExecuteAsync"/>.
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
            // (e.g. {agent:in-progress, agent:done} surfaces in both Pass 1 and Pass 2;
            // {agent:done, agent:error} surfaces in both Pass 2 and Pass 3). Each pass records the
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
    /// Pull requests of one repository that still carry agent:in-progress without an active review work item get the
    /// label of the latest work item's outcome: its final label, else agent:done when it Succeeded or agent:cancelled
    /// when it was Cancelled; otherwise agent:error.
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
                if (_runService.IsIssueBeingProcessed(pr.Identifier, repoProviderId)
                    || _runService.WasRecentlyCompleted(pr.Identifier, repoProviderId))
                {
                    _logger.Debug("Orphaned label recovery: pull request {Identifier} is active or completed recently, skipping", pr.Identifier);
                    continue;
                }

                if (pr.Labels.Any(l => AgentLabels.TerminalLabels.Contains(l)))
                {
                    _logger.Debug("Orphaned label recovery: pull request {Identifier} already has terminal label, skipping", pr.Identifier);
                    continue;
                }

                try
                {
                    if (await workItemClient.IsIssueDistributedAsync(pr.Identifier, repoProviderId, ct))
                    {
                        _logger.Debug("Orphaned label recovery: pull request {Identifier} has an active review, skipping", pr.Identifier);
                        continue;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.Warning(ex,
                        "Orphaned label recovery: IsIssueDistributed check failed for pull request {Identifier}, skipping to avoid false-positive",
                        pr.Identifier);
                    continue;
                }

                WorkItemLatestOutcome? latest;
                try
                {
                    latest = await workItemClient.GetLatestOutcomeAsync(pr.Identifier, repoProviderId, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.Warning(ex,
                        "Orphaned label recovery: latest-outcome check failed for pull request {Identifier}, skipping to avoid false-positive",
                        pr.Identifier);
                    continue;
                }

                // A cancelled review is not an error: same label as the normal path, as for issues.
                var label = latest?.Status is WorkItemStatus.Succeeded or WorkItemStatus.Cancelled
                    ? CompletionOutcomeResolver.ResolveAgentLabel(latest.Status, latest.FinalLabel) ?? AgentLabels.Error
                    : AgentLabels.Error;
                _logger.Information(
                    "Orphaned label recovery: pull request {Identifier} on repository provider {ProviderId} has agent:in-progress and no active review — swapping to {Label}",
                    pr.Identifier, repoProviderId, label);
                if (await _labelService.TrySwapLabelAsync(
                        repoProviderId, pr.Identifier, label, LabelTargetKind.PullRequest,
                        _logger, "OrphanedLabelRecovery.ScanRepositoryForOrphanedReviewsAsync", ct))
                {
                    recovered++;
                }
            }

            if (!result.HasMore)
                break;

            page++;
        }

        return recovered;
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
        var agentLabels = currentIssue.Labels
            .Where(l => AgentLabels.DualLabelResolutionPrecedence.Contains(l, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (agentLabels.Count >= 2)
        {
            _logger.Information(
                "Dual-label recovery (pass 1): issue {Identifier} on provider {ProviderId} has {Count} agent labels [{Labels}] — resolving",
                issue.Identifier, providerConfigId, agentLabels.Count, string.Join(", ", agentLabels));
            return await TryResolveDualLabelIssueAsync(currentIssue, issue, providerConfigId, ct);
        }

        // Standard orphan check: issue should still have agent:in-progress and no terminal label.
        if (AgentLabels.TerminalLabels.Any(tl => currentIssue.Labels.Contains(tl, StringComparer.OrdinalIgnoreCase)))
        {
            _logger.Debug("Orphaned label recovery: issue {Identifier} already has terminal label, skipping", issue.Identifier);
            return false;
        }

        // Before assuming genuinely orphaned, check the latest work item's outcome.
        // If the run actually Succeeded but the hub completion report was lost, applying
        // agent:error would be a false positive. Use the final label from the result payload
        // when present (e.g. agent:next for ConflictRestart), falling back to agent:done.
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

        if (latest?.Status == WorkItemStatus.Succeeded)
        {
            // ResolveAgentLabel uses the same swap-target allow-list as every other completion
            // path (agent:generated is rejected) and falls back to agent:done for Succeeded.
            var label = CompletionOutcomeResolver.ResolveAgentLabel(
                WorkItemStatus.Succeeded, latest.FinalLabel) ?? AgentLabels.Done;
            _logger.Warning(
                "Orphaned label recovery: issue {Identifier} on provider {ProviderId} has a Succeeded work item but no terminal label — swapping to {Label}",
                issue.Identifier, providerConfigId, label);
            return await _labelService.TrySwapLabelAsync(
                providerConfigId, issue.Identifier, label, LabelTargetKind.Issue,
                _logger, "OrphanedLabelRecovery.TryRecoverSingleIssueAsync", ct);
        }

        if (latest?.Status == WorkItemStatus.Cancelled)
            return await TrySwapCancelledLabelAsync(issue, providerConfigId, latest, ct);

        // Genuinely orphaned — swap to agent:error.
        _logger.Information(
            "Orphaned label recovery: issue {Identifier} on provider {ProviderId} is orphaned — swapping to agent:error",
            issue.Identifier, providerConfigId);
        return await TrySwapToErrorAsync(issue, providerConfigId, ct);
    }

    private async Task<bool> TrySwapToErrorAsync(
        IssueSummary issue, string providerConfigId, CancellationToken ct)
    {
        return await _labelService.TrySwapLabelAsync(
            providerConfigId, issue.Identifier, AgentLabels.Error, LabelTargetKind.Issue,
            _logger, "OrphanedLabelRecovery.TrySwapToErrorAsync", ct);
    }

    private async Task<bool> TrySwapCancelledLabelAsync(
        IssueSummary issue, string providerConfigId, WorkItemLatestOutcome latest, CancellationToken ct)
    {
        // A cancelled run (Work page cancel, PR closed without merge) is not an error: same label as the normal path.
        var cancelledLabel = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Cancelled, latest.FinalLabel) ?? AgentLabels.Cancelled;
        _logger.Warning(
            "Orphaned label recovery: issue {Identifier} on provider {ProviderId} has a Cancelled work item but no terminal label — swapping to {Label}",
            issue.Identifier, providerConfigId, cancelledLabel);
        return await _labelService.TrySwapLabelAsync(
            providerConfigId, issue.Identifier, cancelledLabel, LabelTargetKind.Issue,
            _logger, "OrphanedLabelRecovery.TrySwapCancelledLabelAsync", ct);
    }

    // ── Dual-label sweep (Passes 2, 3, 4) ────────────────────────────────

    /// <summary>
    /// Queries open issues bearing <paramref name="primaryLabel"/> and resolves any that carry an
    /// additional <c>agent:*</c> status label alongside it, according to
    /// <see cref="AgentLabels.DualLabelResolutionPrecedence"/>.
    /// <para>
    /// Used by:
    /// <list type="bullet">
    ///   <item>Pass 2 — <c>agent:done</c> (terminal issues that won't surface in the orphan pass).</item>
    ///   <item>Pass 3 — <c>agent:error</c> (e.g. <c>{agent:error, agent:next}</c>).</item>
    ///   <item>Pass 4 — <c>agent:needs-refinement</c> (e.g. <c>{agent:needs-refinement, agent:next}</c>).</item>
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
                // e.g. {agent:done, agent:error} appears in both the Pass 2 agent:done query and
                // the Pass 3 agent:error query. The first pass to resolve it records the identifier
                // here; subsequent passes skip it to prevent a double-swap (duplicate-add +
                // not-found-remove on the second SwapLabelAsync call) within a single sweep.
                if (resolvedIdentifiers.Contains(issue.Identifier))
                {
                    _logger.Debug(
                        "Dual-label recovery: issue {Identifier} already resolved in this sweep, skipping",
                        issue.Identifier);
                    continue;
                }

                // TODO: Defense 2 (WasRecentlyCompleted) is intentionally omitted here — Pass 2 queries
                // agent:done issues, which are already terminal and will not be in the recent-completion
                // grace window in normal operation. However, for consistency with the defense-in-depth
                // pattern applied in Pass 1, consider adding the cheap in-memory WasRecentlyCompleted check
                // here to avoid the GetIssueAsync round-trip for issues in the grace period.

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
        // TODO: Every agent:done issue returned by ListOpenIssuesAsync incurs a GetIssueAsync
        // call even if it only has a single label (the common steady-state for completed work).
        // TryResolveDualLabelIssueAsync does guard with agentLabels.Count < 2, but the API
        // round-trip happens unconditionally. Under load (many agent:done issues), this generates
        // avoidable API traffic. Consider pre-filtering in the list result using the summary labels
        // before calling GetIssueAsync: skip if the summary shows only one agent:* label
        // (accepting that this is a best-effort optimisation subject to stale list data).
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
        var agentLabels = currentIssue.Labels
            .Where(l => AgentLabels.DualLabelResolutionPrecedence.Contains(l, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (agentLabels.Count < 2)
            return false; // Already a single label — idempotent.

        // Find the label with the highest precedence (lowest index in DualLabelResolutionPrecedence).
        var labelToKeep = AgentLabels.DualLabelResolutionPrecedence
            .FirstOrDefault(p => agentLabels.Contains(p, StringComparer.OrdinalIgnoreCase));

        if (labelToKeep is null)
            return false; // Defensive: no matching precedence entry.

        _logger.Information(
            "Dual-label recovery: issue {Identifier} on provider {ProviderId} has labels [{Labels}] — keeping {Keep}",
            currentIssue.Identifier, providerConfigId,
            string.Join(", ", agentLabels), labelToKeep);

        // TODO: TrySwapToDualLabelResolutionAsync calls SwapLabelAsync (add-before-remove). When the
        // winning label (labelToKeep) is already present on the issue (e.g. agent:done in the common
        // [agent:in-progress, agent:done] case), the add step may be a no-op or may throw a 422 from the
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
