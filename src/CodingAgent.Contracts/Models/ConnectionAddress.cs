namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Gives the address of a GitHub or GitLab server one spelling: lower-case host without a trailing dot, a port only when
/// it is not the default, no trailing slash. An address that cannot be read is kept as text, so one bad stored
/// connection breaks no rule for the others.
/// </summary>
public static class ConnectionAddress
{
    private const string GitHubApiPath = "/api/v3";
    private const string GitLabApiPath = "/api/v4";

    /// <summary>
    /// The server <paramref name="address"/> names, for comparing: without the provider's own API path, and http counts as
    /// https. A missing address means the provider's public server.
    /// </summary>
    public static string ServerOf(string providerType, string? address)
    {
        ArgumentNullException.ThrowIfNull(providerType);
        var text = OrDefault(providerType, address);
        return Parse(text) is { } uri ? HostAndPort(uri) + OwnPath(providerType, uri) : text;
    }

    /// <summary>
    /// The spelling an address is stored in. GitLab's loses its API path, because issue links are compared with the stored
    /// address; GitHub Enterprise keeps or gets it, because the GraphQL address is derived from it.
    /// </summary>
    public static string ToStore(string providerType, string? address)
    {
        ArgumentNullException.ThrowIfNull(providerType);
        var text = OrDefault(providerType, address);
        if (Parse(text) is not { } uri)
            return text;
        var server = HostAndPort(uri) + OwnPath(providerType, uri);
        var isEnterprise = IsGitHub(providerType) && server != ServerOf(providerType, ProviderSettingKeys.DefaultApiUrl);
        return $"{uri.Scheme}://{server}{(isEnterprise ? GitHubApiPath : "")}";
    }

    /// <summary>The path in <paramref name="address"/> besides the provider's own API path; empty when there is none.</summary>
    public static string OwnPath(string providerType, Uri address)
    {
        ArgumentNullException.ThrowIfNull(providerType);
        ArgumentNullException.ThrowIfNull(address);
        var path = address.AbsolutePath.TrimEnd('/');
        var apiPath = IsGitHub(providerType) ? GitHubApiPath : GitLabApiPath;
        return path.EndsWith(apiPath, StringComparison.OrdinalIgnoreCase) ? path[..^apiPath.Length].TrimEnd('/') : path;
    }

    /// <summary>The host as DNS spells it, and the port when it is not the default of the scheme.</summary>
    public static string HostAndPort(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var host = address.HostNameType == UriHostNameType.Dns ? address.IdnHost : address.Host;
        host = host.TrimEnd('.').ToLowerInvariant();
        return address.IsDefaultPort ? host : $"{host}:{address.Port}";
    }

    private static string OrDefault(string providerType, string? address)
    {
        if (address?.Trim().TrimEnd('/') is { Length: > 0 } text)
            return text;
        return IsGitHub(providerType) ? ProviderSettingKeys.DefaultApiUrl : ProviderSettingKeys.DefaultGitLabApiUrl;
    }

    private static Uri? Parse(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;

    private static bool IsGitHub(string providerType) =>
        string.Equals(providerType, ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase);
}
