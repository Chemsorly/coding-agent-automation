using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Connections;

/// <summary>One part of a repository to add, with the connection it stands for.</summary>
/// <param name="Source">The stored connection it is, or was copied from; it must be unchanged when the repository is stored.</param>
/// <param name="IsNew">The connection is stored with the repository.</param>
/// <param name="NeedsCheck">Its credentials are checked first: new ones, and a stored key the user did not choose by name.</param>
internal sealed record RepositoryPart(UiRepositoryPart Part, ProviderConfig Connection, ProviderConfig? Source, bool IsNew, bool NeedsCheck);

/// <summary>Why a part cannot be used. A missing one answers 404, so that it does not say which IDs exist.</summary>
internal sealed record PartRefusal(UiRepositoryPart Part, string? Message)
{
    public IResult ToResult() => Message is null
        ? TypedResults.NotFound(ProjectRepositoryService.NotFoundText)
        : TypedResults.BadRequest(new UiRepositoryRefusal(Part, Message));
}

/// <summary>
/// Turns the parts of the "Add repository" form into connections (spec 062 DD6). A credential is only ever copied from the
/// repository part to its tracker and CI, and the copies keep the owner of what they were copied from.
/// </summary>
internal sealed class RepositoryParts(
    UiAddRepositoryRequest request, ConnectionState state, PipelineProject project, IUserAccess access, ConnectionProof proof, ConnectionLog log)
{
    private readonly string _name = request.Name.Trim();

    /// <summary>The repository, its tracker and its CI (when it has one), or the first part that cannot be used.</summary>
    public (IReadOnlyList<RepositoryPart> Parts, PartRefusal? Refused) Resolve()
    {
        var parts = new List<RepositoryPart>();
        var (repository, refused) = Resolve(UiRepositoryPart.Repository, request.Repository, null);
        if (repository is null)
            return (parts, refused);
        parts.Add(repository);

        foreach (var (kind, form) in new[] { (UiRepositoryPart.IssueTracker, request.IssueTracker), (UiRepositoryPart.Ci, request.Ci) })
        {
            if (form is null && kind == UiRepositoryPart.Ci)
                continue;
            var (part, partRefused) = Resolve(kind, form, repository);
            if (part is null)
                return (parts, partRefused);
            parts.Add(part);
        }
        return (parts, null);
    }

    private (RepositoryPart? Part, PartRefusal? Refused) Resolve(UiRepositoryPart part, UiConnectionPart? form, RepositoryPart? repository)
    {
        return form switch
        {
            { ExistingId: { Length: > 0 } id, SameAsRepository: false, Draft: null } => Existing(part, id),
            { ExistingId: null or "", SameAsRepository: true, Draft: null } when repository is not null => SameAs(part, repository),
            { ExistingId: null or "", SameAsRepository: false, Draft: { } draft } => New(part, draft, repository),
            _ => Refuse(part, "Choose a connection."),
        };
    }

    /// <summary>A stored connection: the project's own, or for the global admin a global one.</summary>
    private (RepositoryPart?, PartRefusal?) Existing(UiRepositoryPart part, string id)
    {
        if (!state.Connections.TryGetValue(id, out var connection))
            return (null, new PartRefusal(part, null));
        if (!ConnectionUseRules.IsOwnedBy(connection, project.Id) && !(access.IsGlobalAdmin && connection.OwnerProjectId is null))
        {
            log.RequestRefused(ConnectionLog.ForeignConnection, UiNotificationEndpoints.CurrentUser(access), project.Id);
            return (null, new PartRefusal(part, null));
        }
        return ConnectionUseRules.Refusal(FieldOf(part), id, project.Id, state.Connections) is { } refused
            ? Refuse(part, refused)
            : (new RepositoryPart(part, connection, connection, IsNew: false, NeedsCheck: false), null);
    }

    private (RepositoryPart?, PartRefusal?) New(UiRepositoryPart part, ProviderConfig draft, RepositoryPart? repository)
    {
        var named = Named(part, draft);
        if (named.Kind != KindOf(part) || named.RepositoryRole != RepositoryRole.Work)
            return Refuse(part, "This connection does not fit here.");
        if ((ConnectionDraftRules.Validate(named) ?? proof.ServerRefusal(named, project.Id, access)) is { } refused)
            return Refuse(part, refused);
        var (connection, error) = UiSecretMask.Restore(ConnectionDraftRules.ToStore(named, Guid.NewGuid().ToString()), null);
        // Whoever manages the stored repository connection also manages what is added for it.
        var owner = repository is { IsNew: false } ? repository.Connection.OwnerProjectId : NewOwner;
        return connection is null
            ? Refuse(part, error!)
            : (new RepositoryPart(part, connection.WithOwner(owner), Source: null, IsNew: true, NeedsCheck: true), null);
    }

    /// <summary>
    /// The project's connection of this kind to the same repository when there is one, so that a removed repository can be
    /// added again; else a copy of the repository connection.
    /// </summary>
    private (RepositoryPart?, PartRefusal?) SameAs(UiRepositoryPart part, RepositoryPart repository)
    {
        var (source, kind) = (repository.Connection, KindOf(part));
        if (ConnectionProviderTypes.Find(source.ProviderType) is not { } type || !type.Kinds.Contains(kind))
            return Refuse(part, $"{source.ProviderType} has no connection of this kind.");

        var target = ConnectionTarget.KeyOf(source);
        var stored = state.Connections.Values
            .Where(c => c.Kind == kind && IsSameOwner(c, source) && target is not null && ConnectionTarget.KeyOf(c) == target)
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (stored is not null)
            return (new RepositoryPart(part, stored, stored, IsNew: false, NeedsCheck: true), null);

        var settings = type.SharedSettings.Where(source.Settings.ContainsKey).ToDictionary(key => key, key => source.Settings[key]);
        var copy = Named(part, new ProviderConfig { Kind = kind, ProviderType = source.ProviderType, DisplayName = "", Settings = settings });
        return (new RepositoryPart(
            part, ConnectionDraftRules.ToStore(copy, Guid.NewGuid().ToString()).WithOwner(source.OwnerProjectId),
            repository.Source, IsNew: true, NeedsCheck: true), null);
    }

    /// <summary>The Default project has no admins of its own, so the form does not ask there.</summary>
    private string? NewOwner =>
        access.IsGlobalAdmin && (!request.ManagedByProject || ConnectionUseRules.SameProject(project.Id, WellKnownIds.DefaultProjectId)) ? null : project.Id;

    private ProviderConfig Named(UiRepositoryPart part, ProviderConfig draft) => new()
    {
        DisplayName = part switch { UiRepositoryPart.IssueTracker => $"{_name} – issues", UiRepositoryPart.Ci => $"{_name} – CI", _ => _name },
        Kind = draft.Kind, ProviderType = draft.ProviderType, RepositoryRole = draft.RepositoryRole, Settings = draft.Settings,
        RequiredLabels = draft.RequiredLabels, Secrets = draft.Secrets, SetupSteps = draft.SetupSteps,
        SteeringContent = draft.SteeringContent, BlacklistedPaths = draft.BlacklistedPaths,
    };

    internal static bool IsSameOwner(ProviderConfig a, ProviderConfig b) =>
        a.OwnerProjectId is null ? b.OwnerProjectId is null : ConnectionUseRules.SameProject(a.OwnerProjectId, b.OwnerProjectId);

    private static (RepositoryPart?, PartRefusal?) Refuse(UiRepositoryPart part, string message) => (null, new PartRefusal(part, message));

    private static ProviderKind KindOf(UiRepositoryPart part) => part switch
    {
        UiRepositoryPart.IssueTracker => ProviderKind.Issue,
        UiRepositoryPart.Ci => ProviderKind.Pipeline,
        _ => ProviderKind.Repository,
    };

    private static ConnectionField FieldOf(UiRepositoryPart part) => part switch
    {
        UiRepositoryPart.IssueTracker => ConnectionField.IssueTracker,
        UiRepositoryPart.Ci => ConnectionField.Ci,
        _ => ConnectionField.Repository,
    };
}
