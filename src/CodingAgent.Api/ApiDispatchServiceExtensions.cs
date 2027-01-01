using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace CodingAgent.Api;

/// <summary>
/// DI extension methods for the dispatch subsystem.
/// </summary>
public static class ApiDispatchServiceExtensions
{
    private sealed class ApiDispatchRegisteredMarker { } // NOSONAR S2094 — DI idempotence marker; empty by design

    /// <summary>
    /// Registers the dispatch subsystem: resolvers, infrastructure, enricher, the queue,
    /// manual dispatch, and the services POST /api/work-items/{id}/dispatch uses to start
    /// a Pending item. Also registers <see cref="DispatchServiceOptions"/>.
    /// Structurally calls <see cref="ApiKubernetesServiceExtensions.AddApiKubernetes"/> to
    /// enforce the ordering dependency: <see cref="IKubernetesJobClient"/> must be present
    /// before <see cref="CodingAgent.Api.Dispatch.DispatchLifecycleService"/> is registered.
    /// Idempotent — safe to call multiple times; subsequent calls are no-ops.
    /// </summary>
    public static IServiceCollection AddApiDispatch(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Structural enforcement: ensure IKubernetesJobClient and JobTemplateStore are registered
        // before the DispatchLifecycleService factory below attempts to resolve them.
        services.AddApiKubernetes();

        if (services.Any(sd => sd.ServiceType == typeof(ApiDispatchRegisteredMarker)))
            return services;
        services.AddSingleton(new ApiDispatchRegisteredMarker());

        // ── Shared DispatchServiceOptions singleton ────────────────────────────
        // All API consumers resolve this one instance, which is already clamped by
        // DispatchServiceOptionsFactory.Create. Registered here (after AddApiKubernetes
        // which satisfies IConfiguration availability) and before AddApiChatDispatch
        // so their lambdas can resolve it via GetRequiredService<DispatchServiceOptions>().
        // The marker guard above ensures this is registered exactly once even when
        // AddApiChatDispatch calls AddApiDispatch structurally.
        //
        // NOTE [WARNING]: This registration originally lived inline in AddApiOrchestration (the
        // coordinator), between the AddApiKubernetes and AddApiDispatch calls. Moving it here
        // is a minor deviation from AC3 ("each extracted class contains only the registrations
        // previously in that sub-method"). It was moved to maintain the structural guarantee
        // for AddApiChatDispatch: moving it back to the coordinator would mean a caller invoking
        // AddApiChatDispatch() directly (without the coordinator) would not have DispatchServiceOptions
        // registered — ValidateOnBuild=true catches this at startup, but it would be a silent failure
        // in production builds. If AC3 strict compliance is required, move this registration back
        // to AddApiOrchestration and rely on ValidateOnBuild for the ordering enforcement.
        services.AddSingleton(sp =>
            DispatchServiceOptionsFactory.Create(sp.GetRequiredService<IConfiguration>(), Log.Logger));

        // ── DispatchInfrastructure + AssignmentEnricher (issue #2171) ────────
        // DispatchInfrastructure aggregates ITokenVendingService, IProviderFactory,
        // ILabelService, and DispatchResolutionService. Used by AssignmentEnricher to
        // fetch fresh provider configs, steering, QGs, and issue context at assignment time.
        // IConfigurationStore (registered above) reads the database on every load, so every
        // GetAssignment call sees the latest steering and QG config.
        // The API host does not have a IPipelineApiWorkItemClient in this host,
        // so includeWorkItemClient is false (workItemClient = null).
        services.AddDispatchResolutionServices(includeWorkItemClient: false);

        // ── Queue (spec 051 2.3a) ──────────────────────────────────────────────
        // WorkItemStore backs the /api/work-items enqueue, status and dedup handlers. ApiWorkDistributor
        // is IWorkDistributor in this process, over the same store, for the dispatch logic that moves
        // into the API; nothing here resolved an IWorkDistributor before.
        // Spec 053: the routing table. Spec 056: the router resolves it when an item is dispatched.
        services.AddSingleton<AgentRoutingStore>();
        // Spec 057: the UI agent capacity limits, read at every agent start.
        services.AddSingleton<AgentCapacityStore>();
        // Spec 058: the model list of each agent tool, written by the model list update.
        services.AddSingleton(sp => new AgentModelListStore(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            Log.Logger));
        services.AddSingleton(sp => new Ui.UnlistedModelLog(sp.GetRequiredService<AgentModelListStore>(), Log.Logger));
        services.AddSingleton<TemplateSaveServices>();
        // Spec 062: the connections a project owns, on the pages of its admins.
        services.AddTransient<Connections.ConnectionProof>();
        services.AddTransient<Connections.ProjectConnectionService>();
        services.AddTransient<Connections.ProjectRepositoryService>();
        services.AddTransient<Connections.ProjectBindingService>();
        // Spec 056: the pause of each agent credential, written under its own advisory lock.
        services.AddSingleton(sp => new CredentialPauseStore(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger,
            sp.GetService<INotificationPublisher>()));
        // The usage thresholds of the Claude subscription and its last readings; a reading over a threshold pauses it.
        services.AddSingleton(sp => new CredentialUsageStore(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new CodingAgent.Api.Dispatch.CredentialUsageMonitor(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            sp.GetRequiredService<CredentialUsageStore>(),
            sp.GetRequiredService<CredentialPauseStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger));
        // The hub hands readings to a background queue, so the agent's connection never waits on the database.
        services.AddSingleton(sp => new CodingAgent.Api.Dispatch.CredentialUsageQueue(
            sp.GetRequiredService<CodingAgent.Api.Dispatch.CredentialUsageMonitor>(), Log.Logger));
        services.AddSingleton<ICredentialUsageObserver>(sp => sp.GetRequiredService<CodingAgent.Api.Dispatch.CredentialUsageQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<CodingAgent.Api.Dispatch.CredentialUsageQueue>());
        services.AddSingleton(sp => new CodingAgent.Api.Dispatch.DispatchRouter(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            sp.GetRequiredService<IAgentProfileStore>(),
            sp.GetRequiredService<AgentRoutingStore>(),
            sp.GetRequiredService<IProjectStore>(),
            sp.GetRequiredService<JobTemplateStore>(),
            sp.GetRequiredService<CredentialPauseStore>(),
            sp.GetRequiredService<IOrchestratorRunService>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger));
        services.AddSingleton(_ => new ConnectionLog(Log.Logger));
        services.AddSingleton<CodingAgent.Api.Dispatch.JobConnectionCheck>();
        services.AddSingleton<CodingAgent.Api.Dispatch.WorkItemStore>();
        services.AddSingleton<IWorkDistributor, CodingAgent.Api.Dispatch.ApiWorkDistributor>();
        // Spec 056 DD11: a run that hits its credential's quota is ended, the credential paused, the work queued again.
        services.AddSingleton<IProviderFailureHandler>(sp => new CodingAgent.Api.Dispatch.ProviderFailureHandler(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            sp.GetRequiredService<WorkItemTransitionService>(),
            sp.GetRequiredService<CredentialPauseStore>(),
            sp.GetRequiredService<IRunLifecycleManager>(),
            sp.GetRequiredService<CodingAgent.Api.Dispatch.WorkItemStore>(),
            sp.GetRequiredService<IAgentProfileStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger));
        // Spec 061 DD12: an agent that switched a running item to its same-image fallback reports it through the hub.
        services.AddSingleton<IInRunFallbackHandler>(sp => new CodingAgent.Api.Dispatch.InRunFallbackHandler(
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<PipelineDbContext>>(),
            sp.GetRequiredService<CredentialPauseStore>(),
            sp.GetRequiredService<IAgentProfileStore>(),
            sp.GetRequiredService<IOrchestratorRunService>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger));

        // ── Browse (spec 051 2.3b) ─────────────────────────────────────────────
        // The pages' provider browsing runs here with the stored credentials.
        services.AddSingleton<CodingAgent.Api.Browse.BacklogService>();
        services.AddSingleton<CodingAgent.Api.Browse.ClosedIssueService>();
        services.AddSingleton<CodingAgent.Api.Browse.TemplateBrowseService>();

        // ── Manual dispatch (spec 051 2.3c) ────────────────────────────────────
        // The drawers' dispatch, moved from the web host: the orchestration enqueues through
        // ApiWorkDistributor, so a dispatched item waits in the Pending queue for the Scheduler.
        services.AddSingleton<CodingAgent.Api.Dispatch.ManualDispatchService>();

        // ── Consolidation page (spec 051 2.4b) ───────────────────────────────
        // Reads the cards and triggers through IConsolidationService (AddLifecycleAndConsolidation).
        // ConsolidationStalenessService powers the auto-start counters shown on the page (issue #3592).
        // (IDependencyChecker, IDispatchOrchestrationService, and ConsolidationStalenessService are
        // registered by AddSharedOrchestrationServices in AddOrchestrationCore.)
        services.AddSingleton<CodingAgent.Api.Consolidation.ConsolidationPageService>();

        // ── ConsolidationTemplateResolver ──────────────────────────────────────
        // Registered as a standalone singleton so AssignmentEnricher.InjectProjectSecretsAsync
        // can delegate template-ownership resolution to it (issue #2914), eliminating the
        // reimplemented loop that previously mirrored its behaviour inline.
        // Takes only IProjectStore — already registered above as a singleton.
        services.AddSingleton(sp => new ConsolidationTemplateResolver(
            sp.GetRequiredService<IProjectStore>()));
        services.AddSingleton(sp => new AssignmentEnricher(
            sp.GetRequiredService<DispatchInfrastructure>(),
            sp.GetRequiredService<IAgentProfileStore>(),
            sp.GetRequiredService<IConsolidationJobPreparationService>(),
            sp.GetRequiredService<IProjectStore>(),
            sp.GetRequiredService<ConsolidationTemplateResolver>(),
            sp.GetRequiredService<JobTemplateStore>(),
            Log.Logger,
            new ConsolidationRunContextSources(
                sp.GetRequiredService<IPipelineRunHistoryService>()),
            sp.GetRequiredService<ITriageStore>()));

        // ── Pending dispatch services (POST /api/work-items/{id}/dispatch) ───────────────────
        // DispatchLifecycleService — shared PVC-selection lock + K8s Job creation lifecycle.
        // Used by WorkItemDispatchLoop (Scheduler) via POST /api/work-items/{id}/dispatch.
        services.AddSingleton<CodingAgent.Api.Dispatch.DispatchLifecycleService>(sp =>
        {
            var jobClient = sp.GetService<IKubernetesJobClient>();
            var options = sp.GetRequiredService<DispatchServiceOptions>();
            if (jobClient is null)
                throw new InvalidOperationException(
                    "API: IKubernetesJobClient is not registered. " +
                    "POST /api/work-items/{id}/dispatch requires a Kubernetes client. " +
                    "Register IKubernetesJobClient in DI.");
            return new CodingAgent.Api.Dispatch.DispatchLifecycleService(
                jobClient,
                sp.GetRequiredService<WorkItemTransitionService>(),
                options);
        });

        // ── Agent start gate (spec 057) ──────────────────────────────────────────────────────
        // One lock for every agent start (work-item dispatch and chat launch), the running-agent count from the
        // Kubernetes Jobs, and the four optional limits (Helm and UI, per job template and for all agents).
        services.AddSingleton<IAgentStartGate>(sp => new CodingAgent.Api.Dispatch.AgentStartGate(
            sp.GetRequiredService<IDistributedLockProvider>(),
            sp.GetRequiredService<IKubernetesJobClient>(),
            sp.GetRequiredService<JobTemplateStore>(),
            sp.GetRequiredService<DispatchServiceOptions>(),
            sp.GetRequiredService<AgentCapacityStore>(),
            Log.Logger));
        // The read-only view of running agents and limits for the Capacity page and the Scheduler's gauges.
        services.AddSingleton(sp => new CodingAgent.Api.Dispatch.AgentCapacityReader(
            sp.GetRequiredService<IKubernetesJobClient>(),
            sp.GetRequiredService<JobTemplateStore>(),
            sp.GetRequiredService<DispatchServiceOptions>(),
            sp.GetRequiredService<AgentCapacityStore>(),
            Log.Logger,
            new CodingAgent.Api.Dispatch.CredentialPageSources(
                sp.GetRequiredService<CredentialPauseStore>(),
                sp.GetRequiredService<IAgentProfileStore>(),
                sp.GetRequiredService<AgentRoutingStore>(),
                sp.GetRequiredService<IProjectStore>(),
                sp.GetRequiredService<JobTemplateStore>())));

        // ── DispatchWorkItemService (issue #2743) ─────────────────────────────────────────────
        // The dispatch of a Pending item (DispatchPendingWorkItem): the agent start gate and the lifecycle.
        // The Kiro PVC check (the pvc_unavailable hold) lives in DispatchPendingWorkItemAsync itself.
        // Singleton — stateless. The queue label guard remembers which trackers could not be read.
        services.AddSingleton(sp => new CodingAgent.Api.Dispatch.QueueLabelGuard(
            sp.GetRequiredService<IProviderConfigStore>(),
            sp.GetRequiredService<IProviderFactory>(),
            sp.GetRequiredService<WorkItemStatusTransitionService>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger));
        services.AddSingleton<CodingAgent.Api.Dispatch.DispatchWorkItemService>(sp =>
            new CodingAgent.Api.Dispatch.DispatchWorkItemService(
                sp.GetRequiredService<IAgentStartGate>(),
                sp.GetRequiredService<CodingAgent.Api.Dispatch.QueueLabelGuard>()));

        return services;
    }
}
