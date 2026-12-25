using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Connections;

/// <summary>
/// What an admin of a project does with the connections the project owns (spec 062 DD4). For these operations a connection
/// that the project does not own does not exist, for the operator either: global ones have the routes of Settings. GitHub
/// and GitLab are asked before the lock is taken; the rows are read again under it.
/// </summary>
internal sealed class ProjectConnectionService(
    IConfigurationStore store, IConnectionStore connections, ConnectionLock connectionLock, OpenWorkReader openWork,
    ConnectionProof proof, ConnectionLog log)
{
    /// <summary>A stored key belongs to its repository: with it, a project admin could otherwise reach another one.</summary>
    internal const string CredentialsAgain =
        "Enter the credentials again. A stored credential only works for the repository it was entered for.";

    /// <summary>The same for an ID that does not exist and for a connection the project does not own.</summary>
    internal const string NotFoundText = "This connection does not exist. Reload the page.";

    /// <summary>A draft with its real credentials, and whether it changes nothing that needs a new proof of access.</summary>
    private sealed record Resolved(ProviderConfig Connection, bool IsProven);

    public async Task<IResult> AddAsync(string projectId, ProviderConfig draft, IUserAccess access, CancellationToken ct)
    {
        if (await store.GetProjectByIdAsync(projectId, ct) is null)
            return TypedResults.NotFound(NotFoundText);
        var (resolved, error) = ResolveNew(draft, projectId, access);
        if (resolved is null)
            return TypedResults.BadRequest(error);
        var check = await proof.CheckAsync(resolved.Connection, access, ct);
        if (!check.Success)
            return TypedResults.BadRequest(check.Message);

        return await connectionLock.RunAsync(async () =>
        {
            var state = await ConnectionState.LoadAsync(store, ct);
            if (state.Project(projectId) is not { } project)
                return TypedResults.NotFound(NotFoundText);
            var connection = resolved.Connection.WithOwner(project.Id);
            if (new ProjectConnectionRules(state, project, access).DuplicateRefusal(connection) is { } duplicate)
                return TypedResults.BadRequest(duplicate);
            await connections.AddAsync([connection], null, null, ct);
            return Saved(connection, ConnectionLog.Added, check.Message, access);
        }, ct);
    }

    public async Task<IResult> ChangeAsync(
        string projectId, string connectionId, ProviderConfig draft, IUserAccess access, CancellationToken ct)
    {
        if (await FindOwnedAsync(projectId, connectionId, access, ct) is not { } stored)
            return TypedResults.NotFound(NotFoundText);
        var (resolved, error) = Resolve(draft, stored, access);
        if (resolved is null)
            return TypedResults.BadRequest(error);
        var check = resolved.IsProven ? new UiProviderCheck(true, "") : await proof.CheckAsync(resolved.Connection, access, ct);
        if (!check.Success)
            return TypedResults.BadRequest(check.Message);

        return await connectionLock.RunAsync(async () =>
        {
            var state = await ConnectionState.LoadAsync(store, ct);
            if (state.Project(projectId) is not { } project || !ConnectionUseRules.IsOwnedBy(state.Connections.GetValueOrDefault(stored.Id), project.Id))
                return TypedResults.NotFound(NotFoundText);
            // The draft was filled from the row read before the check. Another save in between must not be undone by it.
            if (!HasSameSettings(state.Connections[stored.Id], stored))
                return ConnectionLockExtensions.Busy();
            var connection = resolved.Connection.WithOwner(project.Id);
            if (new ProjectConnectionRules(state, project, access).ChangeRefusal(stored, connection) is { } refused)
                return TypedResults.BadRequest(refused);
            await store.SaveProviderConfigAsync(connection, ct);
            return Saved(connection, ConnectionLog.Changed, check.Message, access);
        }, ct);
    }

    /// <summary>Deletes an owned connection. The caller's route holds the lock.</summary>
    public async Task<IResult> DeleteAsync(string projectId, string connectionId, IUserAccess access, CancellationToken ct)
    {
        if (await FindOwnedAsync(projectId, connectionId, access, ct) is not { } stored)
            return TypedResults.NotFound(NotFoundText);
        var state = await ConnectionState.LoadAsync(store, ct);
        return new ProjectConnectionRules(state, state.Project(projectId)!, access).ForeignUseRefusal(stored) is { } refused
            ? TypedResults.BadRequest(refused)
            : await ConfigEndpoints.DeleteProviderConfig(stored.Id, stored.Kind, store, openWork, access, log, ct);
    }

    /// <summary>Checks a draft: of a new connection, or with a <paramref name="connectionId"/> of a stored one.</summary>
    public async Task<IResult> CheckAsync(
        string projectId, string? connectionId, ProviderConfig draft, IUserAccess access, CancellationToken ct)
    {
        ProviderConfig? stored = null;
        if (await store.GetProjectByIdAsync(projectId, ct) is null
            || (connectionId is not null && (stored = await FindOwnedAsync(projectId, connectionId, access, ct)) is null))
            return TypedResults.NotFound(NotFoundText);
        var (resolved, error) = stored is null ? ResolveNew(draft, projectId, access) : Resolve(draft, stored, access);
        return resolved is null
            ? TypedResults.BadRequest(error)
            : TypedResults.Ok(await proof.CheckAsync(resolved.Connection, access, ct));
    }

    /// <summary>
    /// The connection, when the project owns it. One of another project or a global one is logged and answered like an ID
    /// that does not exist.
    /// </summary>
    public async Task<ProviderConfig?> FindOwnedAsync(string projectId, string connectionId, IUserAccess access, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(projectId) is not { } project || !state.Connections.TryGetValue(connectionId, out var connection))
            return null;
        if (ConnectionUseRules.IsOwnedBy(connection, project.Id))
            return connection;
        log.RequestRefused(ConnectionLog.ForeignConnection, UiNotificationEndpoints.CurrentUser(access), project.Id);
        return null;
    }

    private (Resolved? Resolved, string? Error) ResolveNew(ProviderConfig draft, string projectId, IUserAccess access)
    {
        if ((ConnectionDraftRules.Validate(draft) ?? proof.ServerRefusal(draft, projectId, access)) is { } refused)
            return (null, refused);
        var (connection, error) = UiSecretMask.Restore(ConnectionDraftRules.ToStore(draft, Guid.NewGuid().ToString()), null);
        return connection is null ? (null, error) : (new Resolved(connection, IsProven: false), null);
    }

    /// <summary>
    /// The draft of a stored connection, with the stored credentials where it carries the mask. For a project admin the mask
    /// only stands for a credential while nothing but the free fields changes; the operator keeps the rule of Settings.
    /// </summary>
    private (Resolved? Resolved, string? Error) Resolve(ProviderConfig draft, ProviderConfig stored, IUserAccess access)
    {
        if (draft.Kind != stored.Kind)
            return (null, "A connection keeps its kind.");
        if (ConnectionDraftRules.Validate(draft) is { } invalid)
            return (null, invalid);

        // Both in one spelling, because the operator's forms store an address as it was typed. Only this spelling is used from
        // here on: a mask with spaces around it is the mask as well.
        var spelled = ConnectionDraftRules.ToStore(draft, stored.Id);
        var (connection, error) = UiSecretMask.Restore(spelled, ConnectionDraftRules.ToStore(stored));
        var isProven = connection is not null && ConnectionDraftRules.ChangesOnlyFreeFields(connection, stored);
        if (!access.IsGlobalAdmin && !isProven && spelled.Settings.ContainsValue(UiSecretMask.Mask))
            return (null, CredentialsAgain);
        if (connection is null)
            return (null, error);
        // An unchanged address was accepted when it was stored: a connection the operator handed over can still be renamed.
        if (!isProven && proof.ServerRefusal(draft, stored.OwnerProjectId!, access) is { } refused)
            return (null, refused);
        return (new Resolved(connection, isProven), null);
    }

    private IResult Saved(ProviderConfig connection, string action, string message, IUserAccess access)
    {
        log.Change(connection, action, UiNotificationEndpoints.CurrentUser(access), connection.OwnerProjectId);
        return TypedResults.Ok(new UiSavedConnection(connection.Id, message));
    }

    internal static bool HasSameSettings(ProviderConfig a, ProviderConfig b) =>
        a.RepositoryRole == b.RepositoryRole && a.ProviderType == b.ProviderType && a.Settings.Count == b.Settings.Count
        && a.Settings.All(s => b.Settings.TryGetValue(s.Key, out var value) && value == s.Value);
}
