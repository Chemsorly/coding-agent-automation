using CodingAgent.Kubernetes;
using CodingAgent.Orchestration.Health;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Orchestration.Dispatch;

/// <summary>
/// Groups the mandatory constructor dependencies of <see cref="ModelFetchJobService"/>
/// to reduce constructor parameter count (S107). Optional members are test-only overrides.
/// T3 (arch-audit 2026-08-22): Logger promoted to required — every production and test
/// construction site already supplies it; the null default was incidentally set.
/// Spec 058 DD14: <see cref="Gate"/> serializes a Kiro fetch's PVC claim with the other agent starts.
/// </summary>
public sealed record ModelFetchJobDependencies(
    IKubernetesJobClient KubeClient,
    JobTemplateStore TemplateStore,
    DispatchServiceOptions Options,
    IPipelineConfigStore ConfigStore,
    IModelFetchReceiver ModelFetchReceiver,
    IAgentStartGate Gate,
    int? PollTimeoutSecondsOverride = null,
    int PollIntervalMs = 2000,
    Serilog.ILogger? Logger = null);
