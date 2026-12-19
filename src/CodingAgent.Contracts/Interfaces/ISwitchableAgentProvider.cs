using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Spec 061 DD8: an agent provider that can move to another route's settings in place — model, effort, light model,
/// light effort and, for Claude Code, the auth mode — keeping the same instance, its session registry and its usage
/// totals, so a resumed call continues the run's session. Nothing else changes (executable, MCP config, base URL).
/// </summary>
public interface ISwitchableAgentProvider
{
    /// <summary>Uses <paramref name="fallback"/>'s route settings for every later call.</summary>
    void SwitchTo(ProviderConfig fallback);
}
