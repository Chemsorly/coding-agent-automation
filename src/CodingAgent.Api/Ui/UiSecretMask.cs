using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 051 D4: secret values never leave the API on the UI surface, not even for an admin. The
/// fixed list here covers every project secret, every repository secret of a template, every MCP server env value
/// and header (headers
/// carry tokens for HTTP servers), every provider secret, the provider credential settings
/// (<see cref="ProviderSecretSettings"/>) and every notification destination URL of a project. Other values are returned in clear.
///
/// <para>
/// Reading replaces each secret value with <see cref="Mask"/>. Writing <see cref="Mask"/> back keeps
/// the stored value under the same key (of the same MCP server, matched by name), so a form can be
/// saved unchanged. A key that is left out is removed. A <see cref="Mask"/> with no stored value
/// behind it is refused rather than stored as a literal.
/// </para>
/// </summary>
internal static class UiSecretMask
{
    public const string Mask = "****";

    /// <summary>Provider Settings keys that hold credentials (D4). Every <see cref="ProviderConfig.Secrets"/> value is one too.</summary>
    internal static readonly IReadOnlySet<string> ProviderSecretSettings = new HashSet<string>(StringComparer.Ordinal)
    {
        ProviderSettingKeys.PrivateKeyBase64,
        ProviderSettingKeys.Token,
        ProviderSettingKeys.AccessToken,
    };

    /// <summary>Provider Settings keys that say where credentials are sent.</summary>
    private static readonly string[] ProviderUrlSettings = [ProviderSettingKeys.ApiUrl, ProviderSettingKeys.BaseUrl];

    public static PipelineProject Redact(PipelineProject project) => project with
    {
        Secrets = project.Secrets?.ToDictionary(s => s.Key, _ => Mask),
        McpServers = project.McpServers?.Select(Redact).ToList(),
        Notifications = project.Notifications is null ? null : project.Notifications with
        {
            Destinations = (project.Notifications.Destinations ?? [])
                .Where(d => d is not null)
                .Select(d => d with { Url = Mask })
                .ToList(),
        },
    };

    public static AgentProfile Redact(AgentProfile profile) => profile with
    {
        McpServers = profile.McpServers.Select(Redact).ToList(),
    };

    private static McpServerConfig Redact(McpServerConfig server) => server with
    {
        Env = server.Env.ToDictionary(e => e.Key, _ => Mask),
        Headers = server.Headers.ToDictionary(h => h.Key, _ => Mask),
    };

    public static PipelineJobTemplate Redact(PipelineJobTemplate template) => template with
    {
        Secrets = template.Secrets?.ToDictionary(s => s.Key, _ => Mask),
    };

    /// <summary>
    /// The template for somebody who cannot administer its project, and so cannot save it: also without the setup
    /// commands and the steering. The step names stay, because the repository page counts the steps.
    /// </summary>
    public static PipelineJobTemplate RedactForReader(PipelineJobTemplate template) => Redact(template) with
    {
        SetupSteps = template.SetupSteps?.Select(s => s with { Command = Mask }).ToList(),
        SteeringContent = null,
    };

    public static ProviderConfig Redact(ProviderConfig config) => Copy(config,
        config.Settings.ToDictionary(s => s.Key, s => ProviderSecretSettings.Contains(s.Key) ? Mask : s.Value),
        config.Secrets?.ToDictionary(s => s.Key, _ => Mask));

    /// <summary>The project to store: masked values replaced by the stored ones. Null with a reason when a mask has nothing behind it.</summary>
    public static (PipelineProject? Restored, string? Error) Restore(PipelineProject incoming, PipelineProject? stored)
    {
        var errors = new List<string>();
        var restored = incoming with
        {
            Secrets = incoming.Secrets is null ? null : RestoreValues(incoming.Secrets, stored?.Secrets, "project secret", errors),
            McpServers = incoming.McpServers?.Select(s => Restore(s, stored?.McpServers, sameTarget: true, errors)).ToList(),
            Notifications = RestoreNotifications(incoming.Notifications, stored?.Notifications, errors),
        };
        return errors.Count == 0 ? (restored, null) : (null, string.Join(" ", errors));
    }

    /// <summary>
    /// Spec 059 req 3.4: a destination URL sent as the mask keeps the stored URL of the destination with the same Id
    /// in this project; a mask with no such destination is refused. A request without notifications keeps the stored
    /// ones (a page of an older release sends none); an empty object removes them.
    /// </summary>
    private static ProjectNotifications? RestoreNotifications(
        ProjectNotifications? incoming, ProjectNotifications? stored, List<string> errors)
    {
        if (incoming is null)
            return stored;
        var incomingDestinations = incoming.Destinations ?? [];
        var destinations = new List<NotificationDestination>(incomingDestinations.Count);
        foreach (var item in incomingDestinations)
        {
            var destination = item ?? new NotificationDestination();
            if (destination.Url != Mask)
            {
                destinations.Add(destination);
                continue;
            }
            var match = destination.Id == Guid.Empty
                ? null
                : stored?.Destinations?.FirstOrDefault(s => s is not null && s.Id == destination.Id);
            if (match is null)
                errors.Add($"Destination '{destination.Name}': the URL must be entered again.");
            else
                destinations.Add(destination with { Url = match.Url });
        }
        return incoming with { Destinations = destinations };
    }

    /// <summary>The profile to store: masked values replaced by the stored ones. Null with a reason when a mask has nothing behind it.</summary>
    public static (AgentProfile? Restored, string? Error) Restore(AgentProfile incoming, AgentProfile? stored)
    {
        var errors = new List<string>();
        var restored = incoming with
        {
            McpServers = incoming.McpServers.Select(s => Restore(s, stored?.McpServers, sameTarget: false, errors)).ToList(),
        };
        return errors.Count == 0 ? (restored, null) : (null, string.Join(" ", errors));
    }

    /// <param name="sameTarget">
    /// True for a project: a stored value is only used with the URL or command it was entered for, like a provider
    /// credential (D4). False for an agent profile, which only a global admin edits, who may export every value.
    /// </param>
    private static McpServerConfig Restore(
        McpServerConfig incoming, IReadOnlyList<McpServerConfig>? storedServers, bool sameTarget, List<string> errors)
    {
        // NOTE [WARNING] A project can still get two same-named MCP servers with env or headers (the first save passes
        // because only one is stored), after which every save that sends the masks back gets `400`, including the
        // enable/disable toggle on the projects list (ProjectsListSection.razor:125) and the general project save
        // (SaveAsync in ProjectDetailSection.razor); typing the values in works for that one save only, and the message
        // does not say to remove or rename one (before, those saves passed but silently gave the second server the first
        // one's secret). The issue mandates this code and keeps project duplicates allowed, so keep the code and name this
        // effect in the PR description.
        var sameName = (storedServers ?? []).Where(s => string.Equals(s.Name, incoming.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var masked = incoming.Env.Values.Concat(incoming.Headers.Values).Contains(Mask);
        if (sameName.Count > 1 && masked)
        {
            // The mask does not say which of them it stands for, and a guess could give one server the key of the other.
            errors.Add($"Two stored MCP servers are named '{incoming.Name}': enter the env values and headers of this server again.");
            return incoming;
        }

        var stored = sameName.FirstOrDefault();
        if (sameTarget && masked && stored is not null && !HasSameTarget(incoming, stored))
        {
            errors.Add($"The URL or command of MCP server '{incoming.Name}' changed: enter its env values and headers again.");
            return incoming;
        }

        return incoming with
        {
            Env = RestoreValues(incoming.Env, stored?.Env, $"env value of MCP server '{incoming.Name}'", errors),
            Headers = RestoreValues(incoming.Headers, stored?.Headers, $"header of MCP server '{incoming.Name}'", errors),
        };
    }

    /// <summary>Whether both servers reach the same place: the URL of an http or sse server, the command line of any other.</summary>
    private static bool HasSameTarget(McpServerConfig a, McpServerConfig b)
    {
        if (IsUrlBased(a) != IsUrlBased(b))
            return false;
        return IsUrlBased(a)
            ? string.Equals(a.Url?.Trim().TrimEnd('/'), b.Url?.Trim().TrimEnd('/'), StringComparison.Ordinal)
            : string.Equals(a.Command?.Trim(), b.Command?.Trim(), StringComparison.Ordinal) && (a.Args ?? []).SequenceEqual(b.Args ?? []);
    }

    private static bool IsUrlBased(McpServerConfig server) =>
        string.Equals(server.Type, "http", StringComparison.OrdinalIgnoreCase)
        || string.Equals(server.Type, "sse", StringComparison.OrdinalIgnoreCase);

    /// <summary>The template to store: masked secrets replaced by the stored ones. Null with a reason when a mask has nothing behind it.</summary>
    public static (PipelineJobTemplate? Restored, string? Error) Restore(PipelineJobTemplate incoming, PipelineJobTemplate? stored)
    {
        var errors = new List<string>();
        var restored = incoming with
        {
            Secrets = incoming.Secrets is null ? null : RestoreValues(incoming.Secrets, stored?.Secrets, "repository secret", errors),
        };
        return errors.Count == 0 ? (restored, null) : (null, string.Join(" ", errors));
    }

    /// <summary>
    /// The provider config to store or to run an operation with: masked values replaced by the stored
    /// ones. A stored credential is only ever used with its stored URL (D4): a draft that changes the
    /// API or base URL while leaving a credential masked is refused, so a stored key cannot be sent to
    /// a URL of the caller's choosing.
    /// </summary>
    public static (ProviderConfig? Restored, string? Error) Restore(ProviderConfig incoming, ProviderConfig? stored)
    {
        var errors = new List<string>();
        var settings = RestoreValues(incoming.Settings, stored?.Settings, "provider setting", errors);
        var secrets = incoming.Secrets is null ? null : RestoreValues(incoming.Secrets, stored?.Secrets, "provider secret", errors);

        var restoresACredential = incoming.Settings.Any(s => s.Value == Mask) || incoming.Secrets?.Any(s => s.Value == Mask) == true;
        if (errors.Count == 0 && restoresACredential && stored is not null && ProviderUrlSettings.Any(key => UrlChanged(key, incoming, stored)))
            errors.Add("The API URL changed: enter the credentials again. A stored credential is only used with its stored URL.");

        return errors.Count == 0 ? (Copy(incoming, settings, secrets), null) : (null, string.Join(" ", errors));
    }

    private static bool UrlChanged(string key, ProviderConfig incoming, ProviderConfig stored) =>
        !string.Equals(EffectiveUrl(key, incoming), EffectiveUrl(key, stored), StringComparison.Ordinal);

    /// <summary>
    /// The URL the provider calls: a left-out API URL is the provider's default, as the form fills it
    /// in, and a trailing slash does not change it.
    /// </summary>
    private static string EffectiveUrl(string key, ProviderConfig config)
    {
        var url = config.Settings.GetValueOrDefault(key)?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(url) || key != ProviderSettingKeys.ApiUrl)
            return url ?? "";
        return config.ProviderType switch
        {
            ProviderTypes.GitHub => ProviderSettingKeys.DefaultApiUrl,
            ProviderTypes.GitLab => ProviderSettingKeys.DefaultGitLabApiUrl,
            _ => "",
        };
    }

    /// <summary>ProviderConfig is a class with init-only properties, so a changed copy is built field by field.</summary>
    internal static ProviderConfig Copy(ProviderConfig config, Dictionary<string, string> settings, Dictionary<string, string>? secrets) => new()
    {
        BlacklistedPaths = config.BlacklistedPaths,
        DisplayName = config.DisplayName,
        Id = config.Id,
        Kind = config.Kind,
        ProviderType = config.ProviderType,
        RepositoryRole = config.RepositoryRole,
        RequiredLabels = config.RequiredLabels,
        Secrets = secrets,
        Settings = settings,
        SetupSteps = config.SetupSteps,
        SteeringContent = config.SteeringContent,
        OwnerProjectId = config.OwnerProjectId,
    };

    private static Dictionary<string, string> RestoreValues(
        IReadOnlyDictionary<string, string> incoming,
        IReadOnlyDictionary<string, string>? stored,
        string what,
        List<string> errors)
    {
        var result = new Dictionary<string, string>(incoming.Count);
        foreach (var (key, value) in incoming)
        {
            if (value != Mask)
                result[key] = value;
            else if (stored is not null && stored.TryGetValue(key, out var storedValue))
                result[key] = storedValue;
            else
                errors.Add($"The {what} '{key}' is masked but no value is stored for it; enter the value.");
        }
        return result;
    }
}
