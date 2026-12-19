using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Spec 061 DD6: whether a row's fallback can take over inside the running pod. Both profiles must run on the same
/// normalized job template; then Claude Code always can (both Claude credentials reach every Claude pod), OpenCode only
/// with the same base URL (another server has other session IDs), Kiro never (one credential).
/// </summary>
public static class InRunFallbackRule
{
    public static bool IsPossible(AgentProfile main, AgentProfile fallback, string? tool)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(fallback);
        var known = AgentToolCatalog.Find(tool);
        if (known is null || ReferenceEquals(known, AgentToolCatalog.Kiro))
            return false;
        if (!string.Equals(main.JobTemplateKey(), fallback.JobTemplateKey(), StringComparison.Ordinal))
            return false;
        if (ReferenceEquals(known, AgentToolCatalog.ClaudeCode))
            return true;
        return ReferenceEquals(known, AgentToolCatalog.OpenCode)
            && string.Equals(BaseUrl(main), BaseUrl(fallback), StringComparison.Ordinal);
    }

    private static string BaseUrl(AgentProfile profile) =>
        (profile.Settings?.GetValueOrDefault(ProviderSettingKeys.BaseUrl) ?? "").Trim();
}
