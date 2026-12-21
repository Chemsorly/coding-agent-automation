using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>Spec 061 S9, S17: one agent profile using one credential, through its own settings or a route.</summary>
public sealed record AgentCredentialUse(AgentProfile Profile, string Credential);

/// <summary>
/// Spec 061 S9, S17: which profile uses which credential: each profile's base credential (its job template's tool and
/// settings, no model) and every credential of every main, light and fallback route of the global rows and of every
/// template's repository rows, with the switches applied (AgentRouteSwitches.Effective). Distinct by profile id and
/// credential. Its credentials are the set AgentCredentials.InUse(routing, templates, profiles, toolsByKey) returns.
/// </summary>
public static class AgentCredentialUses
{
    public static IReadOnlyList<AgentCredentialUse> Of(
        AgentRouting routing, IEnumerable<PipelineJobTemplate> templates, IReadOnlyList<AgentProfile> profiles,
        IReadOnlyDictionary<string, string> toolsByKey)
    {
        ArgumentNullException.ThrowIfNull(routing);
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(toolsByKey);
        var uses = new List<AgentCredentialUse>();
        foreach (var profile in profiles)
        {
            if (AgentCredentials.For(profile, toolsByKey) is { } credential)
                uses.Add(new AgentCredentialUse(profile, credential));
        }

        foreach (var row in Rows(routing, templates))
        {
            var effective = AgentRouteSwitches.Effective(row, routing);
            AddRoute(uses, effective, profiles, toolsByKey);
            if (effective.Fallback is { } fallback)
                AddRoute(uses, fallback, profiles, toolsByKey);
        }

        return uses.DistinctBy(u => (u.Profile.Id, u.Credential)).ToList();
    }

    private static IEnumerable<AgentRoute> Rows(AgentRouting routing, IEnumerable<PipelineJobTemplate> templates) =>
        new[] { routing.Default }
            .Concat(routing.ByTaskType?.Values ?? [])
            .Concat(templates.SelectMany(t => t.AgentRoutes?.Values ?? []))
            .OfType<AgentRoute>();

    private static void AddRoute(
        List<AgentCredentialUse> uses, AgentRoute route, IReadOnlyList<AgentProfile> profiles,
        IReadOnlyDictionary<string, string> toolsByKey)
    {
        var profile = profiles.FirstOrDefault(p => string.Equals(p.Id, route.ProfileId, StringComparison.Ordinal));
        if (profile is null)
            return;
        foreach (var credential in AgentCredentials.ForRoute(route, profile, toolsByKey))
            uses.Add(new AgentCredentialUse(profile, credential));
    }
}
