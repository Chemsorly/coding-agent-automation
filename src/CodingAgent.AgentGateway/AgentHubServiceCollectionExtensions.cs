using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Health;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace CodingAgent.AgentGateway;

public static class AgentHubServiceCollectionExtensions
{
    public static IServiceCollection AddAgentHubServices(this IServiceCollection services)
    {
        services.AddSingleton<AgentHubFacadeDependencies>(sp => new AgentHubFacadeDependencies(
            sp.GetRequiredService<IAgentRegistryService>(),
            sp.GetRequiredService<IOrchestratorRunService>(),
            sp.GetRequiredService<IPipelineRunHistoryService>(),
            sp.GetRequiredService<IProviderConfigStore>(),
            sp.GetRequiredService<IProviderFactory>(),
            sp.GetRequiredService<ILogger<AgentHubFacadeDependencies>>(),
            sp.GetService<IWorkItemTransitionStore>(),
            sp.GetService<IProjectStore>(),
            sp.GetService<IWorkItemFallbackTransitionService>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<IPipelineConfigStore>()));

        services.AddSingleton<IAgentHubFacade>(sp => new AgentHubFacade(
            sp.GetRequiredService<AgentHubFacadeDependencies>()));

        services.AddSingleton<IHubIssueOperations>(sp => new HubIssueOperations(
            sp.GetRequiredService<IAgentHubFacade>(),
            sp.GetRequiredService<ILabelService>(),
            Log.Logger));

        services.AddSingleton<IAgentOrphanRecoveryService>(sp => new AgentOrphanRecoveryService(
            sp.GetRequiredService<IAgentHubFacade>(),
            sp.GetRequiredService<IChangeNotifier>(),
            Log.Logger));

        services.AddSingleton<IAgentJobLifecycleService>(sp => new AgentJobLifecycleService(
            new AgentJobLifecycleServiceDependencies(
                sp.GetRequiredService<IAgentHubFacade>(),
                sp.GetRequiredService<IRunLifecycleManager>(),
                sp.GetRequiredService<ILabelService>(),
                sp.GetRequiredService<IHubIssueOperations>(),
                sp.GetRequiredService<IChangeNotifier>(),
                sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                sp.GetRequiredService<IFeedbackCommentOutbox>(),
                Log.Logger,
                sp.GetService<IProviderFailureHandler>(),
                sp.GetService<INotificationPublisher>())));

        services.AddSingleton<IAgentTokenRefreshService>(sp => new AgentTokenRefreshService(
            sp.GetRequiredService<IAgentHubFacade>(),
            sp.GetRequiredService<ITokenVendingService>(),
            Log.Logger));

        // ── IHubConsolidationOperations (T10: extracted from AgentHub) ──────────────
        services.AddSingleton<IHubConsolidationOperations>(sp => new HubConsolidationOperations(
            sp.GetRequiredService<ModelFetchService>(),
            sp.GetRequiredService<ConsolidationBadgeService>(),
            sp.GetRequiredService<IChangeNotifier>(),
            sp.GetRequiredService<IRunLifecycleManager>(),
            sp.GetRequiredService<IOrchestratorRunService>(),
            Log.Logger,
            sp.GetService<IProviderFailureHandler>()));

        // IHubTriageOperations is registered by the host that stores triages (the API); without it the hub
        // refuses triage results.

        // AgentHubDependencies is scoped to match the Hub's per-connection lifetime.
        // All wrapped dependencies are singletons, so this is a safe downgrade.
        // T10: 13 → 11 members — consolidation cluster extracted into IHubConsolidationOperations.
        services.AddScoped(sp => new AgentHubDependencies(
            sp.GetRequiredService<IAgentHubFacade>(),
            sp.GetRequiredService<IChatNotifier>(),
            sp.GetRequiredService<IChangeNotifier>(),
            sp.GetRequiredService<IHubConsolidationOperations>(),
            sp.GetRequiredService<IHubIssueOperations>(),
            sp.GetRequiredService<IAgentJobLifecycleService>(),
            sp.GetRequiredService<IAgentTokenRefreshService>(),
            Log.Logger,
            sp.GetRequiredService<IAgentOrphanRecoveryService>(),
            sp.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<UiHub>>(),
            sp.GetService<IHubTriageOperations>(),
            sp.GetService<ICredentialUsageObserver>(),
            sp.GetService<IInRunFallbackHandler>()));

        return services;
    }
}
