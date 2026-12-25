using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Components.Connections;

/// <summary>What a form holds of a connection: the provider type and the settings its fields show.</summary>
public sealed record ConnectionDraft(string ProviderType, IReadOnlyDictionary<string, string> Settings)
{
    /// <summary>An empty connection of the provider type, with its public server and the usual base branch filled in.</summary>
    public static ConnectionDraft New(ConnectionProviderType type, ProviderKind kind)
    {
        ArgumentNullException.ThrowIfNull(type);
        var settings = new Dictionary<string, string>();
        if (type.Settings.Contains(ProviderSettingKeys.ApiUrl))
            settings[ProviderSettingKeys.ApiUrl] = ConnectionAddress.ToStore(type.Type, null);
        if (kind == ProviderKind.Repository && type.Settings.Contains(ProviderSettingKeys.BaseBranch))
            settings[ProviderSettingKeys.BaseBranch] = ProviderSettingKeys.DefaultBaseBranch;
        return new ConnectionDraft(type.Type, settings);
    }

    /// <summary>A stored connection as the API gave it, with "****" for its credentials. Settings its type does not list are left out.</summary>
    public static ConnectionDraft Of(ProviderConfig stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var known = ConnectionProviderTypes.Find(stored.ProviderType)?.Settings ?? [];
        return new ConnectionDraft(stored.ProviderType, stored.Settings.Where(s => known.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value));
    }

    public string Value(string key) => Settings.GetValueOrDefault(key) ?? "";

    public ConnectionDraft With(string key, string value) => this with { Settings = new Dictionary<string, string>(Settings) { [key] = value } };

    public ProviderConfig ToConfig(ProviderKind kind, RepositoryRole role, string name) => new()
    {
        Kind = kind, ProviderType = ProviderType, RepositoryRole = role, DisplayName = name, Settings = new Dictionary<string, string>(Settings),
    };
}
