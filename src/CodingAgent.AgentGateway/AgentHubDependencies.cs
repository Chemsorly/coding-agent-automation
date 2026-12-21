using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.AspNetCore.SignalR;
using ILogger = Serilog.ILogger;

namespace CodingAgent.AgentGateway;

/// <summary>
/// Groups the core dependencies of <see cref="AgentHub"/> to reduce
/// constructor parameter count (S107). All members are required.
/// T10 (arch-audit 2026-08-22): Consolidation cluster extracted into
/// <see cref="IHubConsolidationOperations"/> — record reduced from 13 to 11 members.
/// </summary>
public sealed record AgentHubDependencies(
    IAgentHubFacade Facade,
    IChatNotifier ChatNotifier,
    IChangeNotifier ChangeNotifier,
    IHubConsolidationOperations ConsolidationOps,
    IHubIssueOperations IssueOps,
    IAgentJobLifecycleService LifecycleService,
    IAgentTokenRefreshService TokenRefreshService,
    ILogger Logger,
    IAgentOrphanRecoveryService OrphanRecoveryService,
    IHubContext<UiHub> UiContext,
    IHubTriageOperations? TriageOps = null,
    ICredentialUsageObserver? UsageObserver = null,
    IInRunFallbackHandler? InRunFallbacks = null);
