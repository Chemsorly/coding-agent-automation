using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Spec 056 DD4: what a run is billed to. A credential is derived from the routed profile: its job template's tool,
/// plus the auth mode for Claude Code. Every caller maps a tool to a credential through <see cref="For"/>.
/// </summary>
public static class AgentCredentials
{
    /// <summary>The Kiro subscription.</summary>
    public const string Kiro = "kiro";

    /// <summary>The OpenCode provider account.</summary>
    public const string Opencode = "opencode";

    /// <summary>The prefix of an OpenCode backend credential (spec 061 req 2.1).</summary>
    public const string OpencodeBackendPrefix = "opencode:";

    /// <summary>The longest OpenCode backend name a credential accepts (spec 061 req 2.1).</summary>
    public const int MaxBackendLength = 64;

    /// <summary>The Claude subscription token (<c>claude setup-token</c>).</summary>
    public const string ClaudeSubscription = "claude-subscription";

    /// <summary>The Anthropic API key.</summary>
    public const string ClaudeApiKey = "claude-api-key";

    /// <summary>Every credential, in the order the UI lists them.</summary>
    public static IReadOnlyList<string> All { get; } = [Kiro, ClaudeSubscription, ClaudeApiKey, Opencode];

    /// <summary>True when <paramref name="credential"/> is one of <see cref="All"/> (ordinal).</summary>
    public static bool IsKnown(string? credential) =>
        credential is not null && All.Contains(credential, StringComparer.Ordinal);

    /// <summary>Spec 061 req 2.3, DD14: one of All, or "opencode:" + a valid backend other than "auto". Path values are checked with this.</summary>
    public static bool IsValid(string? credential) =>
        credential is not null
        && (All.Contains(credential, StringComparer.Ordinal)
            || (credential.StartsWith(OpencodeBackendPrefix, StringComparison.Ordinal)
                && IsBackendName(credential[OpencodeBackendPrefix.Length..])
                && credential[OpencodeBackendPrefix.Length..] != "auto"));

    /// <summary>
    /// The credential of <paramref name="tool"/> (a job template's <c>providerType</c>) with a profile's
    /// <paramref name="settings"/>: Claude Code with <c>authMode</c> <c>apiKey</c> → <see cref="ClaudeApiKey"/>, any other
    /// Claude Code auth mode → <see cref="ClaudeSubscription"/> (D9). Null for an empty or unknown tool.
    /// </summary>
    public static string? For(string? tool, IReadOnlyDictionary<string, string>? settings)
    {
        var known = AgentToolCatalog.Find(tool);
        if (known is null)
            return null;
        if (ReferenceEquals(known, AgentToolCatalog.Kiro))
            return Kiro;
        if (ReferenceEquals(known, AgentToolCatalog.OpenCode))
            return Opencode;

        var authMode = settings is not null && settings.TryGetValue(ProviderSettingKeys.AuthMode, out var value)
            ? value?.Trim()
            : null;
        return string.Equals(authMode, ClaudeCodeAuthModes.ApiKey, StringComparison.OrdinalIgnoreCase)
            ? ClaudeApiKey
            : ClaudeSubscription;
    }

    /// <summary>
    /// Spec 061 req 2.1: the credential of a route on <paramref name="tool"/> with <paramref name="model"/>. Like
    /// For(tool, settings), except OpenCode with a model "backend/…": "opencode:" + the backend, trimmed and lower-cased,
    /// when it is 1–64 characters of a–z, 0–9, '.', '_' and '-' and not "auto". A blank, auto or provider-less model
    /// (no '/', or '/' first or last) keeps "opencode".
    /// </summary>
    public static string? For(string? tool, IReadOnlyDictionary<string, string>? settings, string? model)
    {
        var credential = For(tool, settings);
        if (credential != Opencode)
            return credential;
        return OpencodeBackendOf(model) is { } backend ? OpencodeBackendPrefix + backend : Opencode;
    }

    private static string? OpencodeBackendOf(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;
        var value = model.Trim();
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1)
            return null;
        var backend = value[..slash].Trim().ToLowerInvariant();
        if (backend == "auto" || !IsBackendName(backend))
            return null;
        return backend;
    }

    private static bool IsBackendName(string value) =>
        value.Length is >= 1 and <= MaxBackendLength
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// Spec 061 req 2.2: the credentials of <paramref name="route"/> on <paramref name="profile"/>: that of its model and,
    /// when its light model is set, that of the light model; distinct, main first. Empty when the profile's job template
    /// or its tool is unknown in <paramref name="toolsByKey"/>.
    /// </summary>
    public static IReadOnlyList<string> ForRoute(AgentRoute route, AgentProfile profile, IReadOnlyDictionary<string, string> toolsByKey)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(toolsByKey);
        return toolsByKey.TryGetValue(profile.JobTemplateKey(), out var tool)
            ? CredentialsOf(tool, profile.Settings, route.Model, route.LightModel)
            : [];
    }

    /// <summary>Spec 061 S2: ForRoute for a pinned snapshot: its Tool, the profile's settings, its Model and LightModel.</summary>
    public static IReadOnlyList<string> ForSnapshot(AgentRouteSnapshot snapshot, AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        return CredentialsOf(snapshot.Tool, profile.Settings, snapshot.Model, snapshot.LightModel);
    }

    private static IReadOnlyList<string> CredentialsOf(
        string? tool, IReadOnlyDictionary<string, string>? settings, string? model, string? lightModel)
    {
        var result = new List<string>(2);
        AddCredential(result, For(tool, settings, model));
        if (!string.IsNullOrWhiteSpace(lightModel))
            AddCredential(result, For(tool, settings, lightModel));
        return result;
    }

    private static void AddCredential(List<string> credentials, string? credential)
    {
        if (credential is not null && !credentials.Contains(credential, StringComparer.Ordinal))
            credentials.Add(credential);
    }

    /// <summary>
    /// The credential of <paramref name="profile"/>: the tool of its job template in <paramref name="toolsByKey"/>
    /// (<c>JobTemplateStore.ToolsByKey</c>) and its settings. Null when the template or its tool is unknown.
    /// </summary>
    public static string? For(AgentProfile profile, IReadOnlyDictionary<string, string> toolsByKey)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(toolsByKey);
        return toolsByKey.TryGetValue(profile.JobTemplateKey(), out var tool) ? For(tool, profile.Settings) : null;
    }

    /// <summary>The name of <paramref name="credential"/> in texts; the value itself when unknown.</summary>
    public static string DisplayName(string credential) => credential switch
    {
        Kiro => "Kiro",
        Opencode => "OpenCode",
        ClaudeSubscription => "Claude subscription",
        ClaudeApiKey => "Claude API key",
        _ when credential.StartsWith(OpencodeBackendPrefix, StringComparison.Ordinal) && credential.Length > OpencodeBackendPrefix.Length => $"OpenCode · {credential[OpencodeBackendPrefix.Length..]}",
        _ => credential,
    };

    /// <summary>
    /// The credentials that at least one of <paramref name="profiles"/> uses, in the order of <see cref="All"/>.
    /// A profile whose job template is missing or has no known tool uses none.
    /// </summary>
    public static IReadOnlyList<string> InUse(IEnumerable<AgentProfile> profiles, IReadOnlyDictionary<string, string> toolsByKey)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(toolsByKey);
        var used = profiles.Select(p => For(p, toolsByKey)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return All.Where(used.Contains).ToList();
    }

    /// <summary>
    /// Spec 061 S9: every credential in use: the base credential of every profile (as InUse(profiles, toolsByKey)) and
    /// every credential of every route — main, light and fallback, global rows and every template's rows — after
    /// AgentRouteSwitches.Effective. Ordered as All first, then "opencode:" backends ordinally. A route whose profile
    /// does not exist adds nothing.
    /// </summary>
    public static IReadOnlyList<string> InUse(
        AgentRouting routing, IEnumerable<PipelineJobTemplate> templates, IReadOnlyList<AgentProfile> profiles,
        IReadOnlyDictionary<string, string> toolsByKey)
    {
        ArgumentNullException.ThrowIfNull(routing);
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(toolsByKey);
        var used = InUse(profiles, toolsByKey).ToHashSet(StringComparer.Ordinal);
        var rows = new[] { routing.Default }
            .Concat(routing.ByTaskType?.Values ?? [])
            .Concat(templates.SelectMany(t => t.AgentRoutes?.Values ?? []));
        foreach (var route in rows)
        {
            foreach (var credential in RouteCredentials(route, routing, profiles, toolsByKey))
                used.Add(credential);
        }
        return All.Where(used.Contains)
            .Concat(used.Where(c => !All.Contains(c, StringComparer.Ordinal)).Order(StringComparer.Ordinal))
            .ToList();
    }

    private static IEnumerable<string> RouteCredentials(
        AgentRoute? route, AgentRouting routing, IReadOnlyList<AgentProfile> profiles,
        IReadOnlyDictionary<string, string> toolsByKey)
    {
        if (route is null)
            yield break;
        var effective = AgentRouteSwitches.Effective(route, routing);
        var main = FindProfile(profiles, effective.ProfileId);
        if (main is not null)
        {
            foreach (var credential in ForRoute(effective, main, toolsByKey))
                yield return credential;
        }
        if (effective.Fallback is { } fallback && FindProfile(profiles, fallback.ProfileId) is { } fallbackProfile)
        {
            foreach (var credential in ForRoute(fallback, fallbackProfile, toolsByKey))
                yield return credential;
        }
    }

    private static AgentProfile? FindProfile(IReadOnlyList<AgentProfile> profiles, string id) =>
        profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
}
