using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Spec 061 DD8: the route settings a provider config carries, shared by the agent factories and the agent providers.
/// </summary>
public static class ProviderConfigRoute
{
    /// <summary>The route's model as the agent config carries it (setting <c>model</c>); null when unset.</summary>
    public static string? ModelOf(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Settings.GetValueOrDefault(ProviderSettingKeys.Model);
    }

    /// <summary>The route's effort (setting <c>effort</c>) as an <see cref="AgentEffortLevel"/>.</summary>
    public static AgentEffortLevel EffortOf(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return AgentEffortLevelExtensions.ParseEffort(config.Settings.GetValueOrDefault(ProviderSettingKeys.Effort));
    }

    /// <summary>The route's light model; blank means the route has none.</summary>
    public static string? LightModelOf(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var value = config.Settings.GetValueOrDefault(ProviderSettingKeys.LightModel);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>
    /// The route's light effort; blank means the route has none, which differs from <c>auto</c>: that is the tool's own
    /// default, and a call that applies the light tier then runs with it instead of the route's effort.
    /// </summary>
    public static AgentEffortLevel? LightEffortOf(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var value = config.Settings.GetValueOrDefault(ProviderSettingKeys.LightEffort);
        return string.IsNullOrWhiteSpace(value) ? null : AgentEffortLevelExtensions.ParseEffort(value);
    }
}
