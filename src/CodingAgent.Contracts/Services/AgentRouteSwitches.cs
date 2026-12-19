using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Spec 061 DD1, req 1.2: a route as dispatch sees it. With LightEnabled false the light fields are dropped (also the
/// fallback's); with FallbackEnabled false the fallback is dropped. Stored values are never changed (D8).
/// </summary>
public static class AgentRouteSwitches
{
    public static AgentRoute Effective(AgentRoute route, AgentRouting routing)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(routing);
        var result = route;
        if (!routing.LightEnabled)
            result = result with { LightModel = null, LightEffort = null };
        if (!routing.FallbackEnabled)
            result = result with { Fallback = null };
        else if (!routing.LightEnabled && result.Fallback is { } fallback)
            result = result with { Fallback = fallback with { LightModel = null, LightEffort = null } };
        return result;
    }
}
