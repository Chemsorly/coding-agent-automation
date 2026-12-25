using System.Globalization;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// The input limits for a connection that comes from a project's pages (spec 062), and the one spelling it is stored and
/// compared in. Pure.
/// </summary>
public static class ConnectionDraftRules
{
    private const int MaxNameLength = 128;
    private const int MaxAddressLength = 2048;
    private const int MaxPrivateKeyLength = 16384;
    private const int MaxSettingLength = 255;

    /// <summary>The label each setting has in the forms.</summary>
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        [ProviderSettingKeys.ApiUrl] = "API URL",
        [ProviderSettingKeys.ClientId] = "Client ID",
        [ProviderSettingKeys.InstallationId] = "Installation ID",
        [ProviderSettingKeys.PrivateKeyBase64] = "Private Key",
        [ProviderSettingKeys.Owner] = "Owner",
        [ProviderSettingKeys.Repo] = "Repository",
        [ProviderSettingKeys.BaseBranch] = "Base Branch",
        [ProviderSettingKeys.AccessToken] = "Access Token",
        [ProviderSettingKeys.ProjectId] = "Project ID",
    };

    private static readonly string[] OptionalSettings = [ProviderSettingKeys.ApiUrl, ProviderSettingKeys.BaseBranch];

    /// <summary>
    /// Why <paramref name="draft"/> is refused before anything is looked up or called, or null. A masked credential passes
    /// as a value. With <paramref name="namesRepository"/> false the draft only lists what its credentials reach, so it
    /// needs neither a name nor a repository.
    /// </summary>
    public static string? Validate(ProviderConfig draft, bool namesRepository = true)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (ConnectionProviderTypes.Find(draft.ProviderType) is not { } type)
            return "This provider type is not supported.";
        if (!type.Kinds.Contains(draft.Kind) || !Enum.IsDefined(draft.RepositoryRole))
            return $"There is no {type.Label} connection of this kind.";
        if (draft.Kind != ProviderKind.Repository && draft.RepositoryRole != RepositoryRole.Work)
            return "Only a repository can be a brain.";
        if (HasRepositorySettings(draft))
            return "Agent labels, secrets, setup steps, steering and the commit blacklist are set on the repository.";
        if (namesRepository && NameRefusal(draft.DisplayName) is { } name)
            return name;
        if (draft.Settings is null)
            return "The connection has no settings.";

        if (draft.Settings.Keys.FirstOrDefault(key => !type.Settings.Contains(key)) is { } unknown)
            return $"{type.Label} connections have no setting \"{Shorten(unknown)}\".";
        // A JSON body can hold a null here, whatever the type says. Also for a setting this call does not judge: storing trims them all.
        if (type.Settings.FirstOrDefault(key => draft.Settings.TryGetValue(key, out var value) && value is null) is { } empty)
            return $"{Labels.GetValueOrDefault(empty, empty)} is required.";
        return type.Settings
            .Where(key => namesRepository || !IsRepositoryName(key))
            .Select(key => SettingRefusal(key, draft.Settings))
            .FirstOrDefault(refusal => refusal is not null);
    }

    /// <summary>
    /// <paramref name="connection"/> in the spelling it is stored in: values trimmed, the address as
    /// <see cref="ConnectionAddress.ToStore"/> writes it, numbers without leading zeros, and the default address and base
    /// branch written out. With <paramref name="id"/>, under that ID.
    /// </summary>
    public static ProviderConfig ToStore(ProviderConfig connection, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var settings = connection.Settings.ToDictionary(s => s.Key, s => Spelled(s.Key, s.Value), StringComparer.Ordinal);
        settings[ProviderSettingKeys.ApiUrl] =
            ConnectionAddress.ToStore(connection.ProviderType, connection.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl));
        if (connection.Kind == ProviderKind.Repository && string.IsNullOrEmpty(settings.GetValueOrDefault(ProviderSettingKeys.BaseBranch)))
            settings[ProviderSettingKeys.BaseBranch] = ProviderSettingKeys.DefaultBaseBranch;
        return new ProviderConfig
        {
            Id = id ?? connection.Id,
            Kind = connection.Kind,
            ProviderType = connection.ProviderType,
            RepositoryRole = connection.RepositoryRole,
            DisplayName = connection.DisplayName?.Trim() ?? "",
            Settings = settings,
            OwnerProjectId = connection.OwnerProjectId,
        };
    }

    /// <summary>
    /// Whether <paramref name="draft"/> changes at most what needs no proof of access: the name and, for a repository, the
    /// base branch. Runs push to a brain's base branch directly, so there it counts as a change. Both sides are compared in
    /// one spelling, because the operator's forms store what was typed.
    /// </summary>
    public static bool ChangesOnlyFreeFields(ProviderConfig draft, ProviderConfig stored)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(stored);
        if (draft.Kind != stored.Kind || draft.RepositoryRole != stored.RepositoryRole
            || !string.Equals(draft.ProviderType, stored.ProviderType, StringComparison.Ordinal))
            return false;

        var (now, before) = (ToStore(draft).Settings, ToStore(stored).Settings);
        var freeBranch = draft is { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Work };
        return (ConnectionProviderTypes.Find(draft.ProviderType)?.Settings ?? [])
            .Where(key => !freeBranch || key != ProviderSettingKeys.BaseBranch)
            .All(key => string.Equals(now.GetValueOrDefault(key) ?? "", before.GetValueOrDefault(key) ?? "", StringComparison.Ordinal));
    }

    private static bool HasRepositorySettings(ProviderConfig draft) =>
        draft.RequiredLabels is { Count: > 0 } || draft.Secrets is { Count: > 0 } || draft.SetupSteps is { Count: > 0 }
        || draft.BlacklistedPaths is { Count: > 0 } || !string.IsNullOrEmpty(draft.SteeringContent);

    private static string? NameRefusal(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Display Name is required.";
        return name.Trim().Length > MaxNameLength || name.Any(char.IsControl)
            ? $"Display Name can have at most {MaxNameLength} characters and no control characters."
            : null;
    }

    private static string? SettingRefusal(string key, IReadOnlyDictionary<string, string> settings)
    {
        var label = Labels.GetValueOrDefault(key, key);
        var isOptional = OptionalSettings.Contains(key);
        if (!settings.TryGetValue(key, out var value))
            return isOptional ? null : $"{label} is required.";
        if (!isOptional && string.IsNullOrWhiteSpace(value))
            return $"{label} is required.";
        var max = MaxLength(key);
        if (value.Length > max)
            return $"{label} can have at most {max} characters.";
        value = value.Trim();
        return value.Any(char.IsControl) ? $"{label} contains characters that are not allowed." : FormRefusal(key, label, value);
    }

    private static string? FormRefusal(string key, string label, string value) => key switch
    {
        ProviderSettingKeys.Owner or ProviderSettingKeys.Repo when !IsPathSegment(value) =>
            $"{label} can only have letters, digits, '-', '_' and '.'.",
        ProviderSettingKeys.InstallationId or ProviderSettingKeys.ProjectId when !IsNumber(value) => $"{label} must be a number.",
        ProviderSettingKeys.BaseBranch when value.Any(char.IsWhiteSpace) || value.StartsWith('-') =>
            $"{label} cannot contain spaces or start with '-'.",
        _ => null,
    };

    private static int MaxLength(string key) => key switch
    {
        ProviderSettingKeys.ApiUrl => MaxAddressLength,
        ProviderSettingKeys.PrivateKeyBase64 => MaxPrivateKeyLength,
        _ => MaxSettingLength,
    };

    private static bool IsRepositoryName(string key) =>
        key is ProviderSettingKeys.Owner or ProviderSettingKeys.Repo or ProviderSettingKeys.ProjectId;

    /// <summary>The value becomes a part of request paths, so it must not be able to leave its place in them.</summary>
    private static bool IsPathSegment(string value) =>
        value is not ("." or "..") && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool IsNumber(string value) =>
        value.All(char.IsAsciiDigit) && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static string Spelled(string key, string value)
    {
        var text = value.Trim();
        return key is ProviderSettingKeys.InstallationId or ProviderSettingKeys.ProjectId && IsNumber(text) && text.Length > 0
            ? long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : text;
    }

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40];
}
