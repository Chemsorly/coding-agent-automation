namespace CodingAgent.Pipeline.Models;

/// <summary>
/// What a connection points at, as a key that all connections to the same repository or tracker share, whatever their
/// ID, name or credentials, and however their server is spelled (<see cref="ConnectionAddress"/>).
/// </summary>
public static class ConnectionTarget
{
    /// <summary>The key of <paramref name="connection"/>, or null when it does not name its repository or project.</summary>
    public static string? KeyOf(ProviderConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.Equals(connection.ProviderType, ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase))
            return Key(connection, Setting(connection, ProviderSettingKeys.Owner), Setting(connection, ProviderSettingKeys.Repo));
        if (string.Equals(connection.ProviderType, ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
            return Key(connection, Number(Setting(connection, ProviderSettingKeys.ProjectId)));
        return null;
    }

    private static string? Key(ProviderConfig connection, params string[] names)
    {
        if (names.Any(name => name.Length == 0))
            return null;
        var server = ConnectionAddress.ServerOf(connection.ProviderType, connection.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl));
        return string.Join('|', [connection.ProviderType, server, .. names]).ToUpperInvariant();
    }

    private static string Setting(ProviderConfig connection, string key) =>
        (connection.Settings.GetValueOrDefault(key) ?? "").Trim().Trim('/');

    /// <summary>The GitLab client reads the project ID as a number, so 012 is project 12.</summary>
    private static string Number(string text) =>
        long.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : text;
}
