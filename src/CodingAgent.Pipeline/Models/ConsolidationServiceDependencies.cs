using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Groups the constructor dependencies of <see cref="Services.ConsolidationService"/>
/// to reduce constructor parameter count (S107). Optional members default to null.
/// <see cref="PipelineConfigStore"/> supplies the live global configuration at trigger time; without
/// it (tests), <see cref="Config"/> stands in for it. <see cref="ProviderConfigStore"/> says which project owns a brain;
/// without it every brain counts as global.
/// </summary>
public sealed record ConsolidationServiceDependencies(
    Serilog.ILogger Logger,
    PipelineConfiguration Config,
    IProjectStore ProjectStore,
    IWorkDistributor? WorkDistributor = null,
    IPipelineConfigStore? PipelineConfigStore = null,
    IProviderConfigStore? ProviderConfigStore = null);
