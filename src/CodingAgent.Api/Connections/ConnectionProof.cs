using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Connections;

/// <summary>
/// What a connection has to pass before a project's page stores or tries it (spec 062): its server is allowed, and its
/// credentials have the rights the runs need. The operator is limited by neither, as in Settings; for them only credentials
/// that do not work fail.
/// </summary>
internal sealed class ConnectionProof(AllowedServers servers, IConnectionChecker checker, ConnectionLog log)
{
    public IReadOnlyList<string> AllowedAddresses => servers.Addresses;

    /// <summary>Why the user may not connect to the server of <paramref name="draft"/> as it was entered, or null.</summary>
    public string? ServerRefusal(ProviderConfig draft, string projectId, IUserAccess access)
    {
        if (access.IsGlobalAdmin
            || servers.Refusal(draft.ProviderType, draft.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl)) is not { } refusal)
            return null;
        log.RequestRefused(ConnectionLog.ServerNotAllowed, UiNotificationEndpoints.CurrentUser(access), projectId);
        return refusal;
    }

    /// <summary>Asks the provider. Call <see cref="ServerRefusal"/> first: this sends the credentials to the server.</summary>
    public Task<UiProviderCheck> CheckAsync(ProviderConfig connection, IUserAccess access, CancellationToken ct) =>
        checker.CheckAsync(connection, mustProveAccess: !access.IsGlobalAdmin, ct);
}
