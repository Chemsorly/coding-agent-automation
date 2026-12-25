using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Serilog;

namespace CodingAgent.Api.Connections;

/// <summary>
/// The servers a project admin may connect to (spec 062): the two public ones and those of the Helm value
/// <c>connections.allowedServers</c>. The API sends requests and credentials to the address a user enters, so it is
/// checked before any request.
/// </summary>
internal sealed class AllowedServers
{
    public const string SectionName = "Connections:AllowedServers";

    private const string AddressRule =
        "The API URL must be an https address without a user name, a path or a query, for example https://gitlab.example.com.";

    private readonly HashSet<string> _servers = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="configured">Entries as <c>host</c> or <c>host:port</c>. An entry that is neither is logged and left out.</param>
    public AllowedServers(IEnumerable<string?> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        Add(new Uri(ProviderSettingKeys.DefaultApiUrl));
        Add(new Uri(ProviderSettingKeys.DefaultGitLabApiUrl));
        foreach (var entry in configured.Select(e => e?.Trim() ?? ""))
        {
            if (Uri.TryCreate($"https://{entry}", UriKind.Absolute, out var uri) && IsServerOnly(uri) && uri.AbsolutePath == "/" && !entry.Contains('/'))
                Add(uri);
            else
                Log.Warning("The entry {Server} of connections.allowedServers is not a host or host:port and is ignored", entry);
        }
        Addresses = _servers.Select(s => $"https://{s}").ToList();
    }

    public static AllowedServers From(IConfiguration configuration) =>
        new(configuration.GetSection(SectionName).GetChildren().Select(c => c.Value));

    /// <summary>The servers as a user enters them, the public ones first.</summary>
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>
    /// Why a project admin cannot connect to <paramref name="apiUrl"/>, or null. An empty address is the provider's public
    /// server. The parsed address is compared, never the text.
    /// </summary>
    public string? Refusal(string providerType, string? apiUrl)
    {
        if (string.IsNullOrWhiteSpace(apiUrl))
            return null;
        if (!Uri.TryCreate(apiUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !IsServerOnly(uri))
            return AddressRule;
        var server = ConnectionAddress.HostAndPort(uri);
        if (!_servers.Contains(server))
            return $"The server '{server}' is not allowed. Ask a global admin to add it to the allowed servers.";
        return ConnectionAddress.OwnPath(providerType, uri).Length == 0 ? null : AddressRule;
    }

    private static bool IsServerOnly(Uri uri) =>
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private void Add(Uri uri) => _servers.Add(ConnectionAddress.HostAndPort(uri));
}
