using System.Text.Json.Serialization;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Contracts.Ui;

/// <summary>PUT /api/ui/settings/provider-configs/owner: the connections and their new owner project; null makes them global.</summary>
public sealed record UiConnectionOwnerRequest(IReadOnlyList<string> ConnectionIds, string? ProjectId);

/// <summary>
/// The Pipelines tab of a project (<c>GET /api/ui/settings/projects/{projectId}/connections</c>, admin on the project).
/// </summary>
/// <param name="Connections">The connections the project owns, credentials masked, by name.</param>
/// <param name="GlobalBrains">Every global brain, so that a repository can select it: ID and name only.</param>
/// <param name="EpicTrackerName">The name of the project's epic tracker, also of a global one; null when it has none.</param>
/// <param name="AllowedServers">The addresses a project admin may enter.</param>
/// <param name="StackLabels">The labels that quality gates and reviewers match, as suggestions.</param>
/// <param name="BrainReviewAfterRuns">After how many runs a brain is reviewed automatically; 0 when that is off.</param>
public sealed record UiProjectConnections(
    IReadOnlyList<UiProjectConnection> Connections,
    IReadOnlyList<UiConnectionName> GlobalBrains,
    string? EpicTrackerName,
    IReadOnlyList<string> AllowedServers,
    IReadOnlyList<string> StackLabels,
    int BrainReviewAfterRuns)
{
    /// <summary>The enabled quality gates in the order they run, so that a form can show which ones stack labels pick.</summary>
    public IReadOnlyList<UiLabelTarget> QualityGates { get; init; } = [];

    /// <summary>The enabled reviewers in the order they run.</summary>
    public IReadOnlyList<UiLabelTarget> Reviewers { get; init; } = [];
}

/// <summary>A quality gate or reviewer by its name and the labels it matches; without labels it always applies.</summary>
public sealed record UiLabelTarget(string Name, IReadOnlyList<string> Labels);

/// <summary>One owned connection and what uses it.</summary>
/// <param name="Uses">The repositories and the epic tracker that use it, as <c>template "Api" (repository)</c>.</param>
/// <param name="ReviewTemplateId">For a brain: the template its review starts from; null when it cannot be started.</param>
/// <param name="ReviewUnavailable">For a brain: why its review cannot be started; null when it can.</param>
public sealed record UiProjectConnection(
    ProviderConfig Connection, IReadOnlyList<string> Uses, string? ReviewTemplateId = null, string? ReviewUnavailable = null);

/// <summary>A connection a project may use but not see.</summary>
public sealed record UiConnectionName(string Id, string Name);

/// <summary>The answer to a saved connection: its ID and what its check said.</summary>
public sealed record UiSavedConnection(string Id, string Message);

/// <summary>
/// POST …/connections/check: the form's values, and the stored connection they edit, whose credentials replace the masked ones.
/// </summary>
public sealed record UiConnectionCheckRequest(string? ConnectionId, ProviderConfig Draft);

/// <summary>
/// One connection part of the "Add pipeline" form. Exactly one of the three is set: a stored connection, the same provider
/// and repository as the repository part, or the values of a new connection.
/// </summary>
public sealed record UiConnectionPart(string? ExistingId, bool SameAsRepository, ProviderConfig? Draft);

/// <summary>The parts of the form that name a connection.</summary>
public enum UiRepositoryPart { Repository, IssueTracker, Ci }

/// <summary>
/// POST /api/ui/settings/projects/{projectId}/repositories: a repository with its connections. All of it is stored, or
/// nothing.
/// </summary>
public sealed record UiAddRepositoryRequest
{
    public required string Name { get; init; }

    public required UiConnectionPart Repository { get; init; }

    public required UiConnectionPart IssueTracker { get; init; }

    /// <summary>Null: no CI.</summary>
    public UiConnectionPart? Ci { get; init; }

    public string? BrainId { get; init; }

    public bool BrainReadOnly { get; init; }

    public IReadOnlyList<string>? StackLabels { get; init; }

    public bool ImplementationEnabled { get; init; } = true;

    public bool ReviewEnabled { get; init; } = true;

    public bool DecompositionEnabled { get; init; }

    public bool TriageEnabled { get; init; }

    public bool HousekeepingEnabled { get; init; }

    /// <summary>Create the agent labels on the tracker afterwards.</summary>
    public bool CreateLabels { get; init; } = true;

    /// <summary>
    /// For the global admin: the project owns the new connections. Otherwise they are global. A project admin's always
    /// belong to the project, and an existing repository connection decides for its copies.
    /// </summary>
    public bool ManagedByProject { get; init; }
}

/// <summary>The added repository; <paramref name="Note"/> says what did not work after it was stored.</summary>
public sealed record UiAddedRepository(string TemplateId, string? Note);

/// <summary>Why a repository was not added, and at which part; null when it concerns the whole.</summary>
public sealed record UiRepositoryRefusal(UiRepositoryPart? Part, string Message);

/// <summary>
/// PUT …/repositories/{templateId}/binding: what a project admin sets on a repository besides its behaviour.
/// <paramref name="Enabled"/> only counts when the project owns the repository and tracker connection. Every field replaces
/// the stored value, so a body without one is refused: read as false or null, it would switch the repository off.
/// </summary>
public sealed record UiRepositoryBinding(
    [property: JsonRequired] string? BrainId,
    [property: JsonRequired] bool BrainReadOnly,
    [property: JsonRequired] string? CiId,
    [property: JsonRequired] IReadOnlyList<string>? StackLabels,
    [property: JsonRequired] bool Enabled);

/// <summary>PUT …/epic-tracker: a tracker the project owns, or null for none.</summary>
public sealed record UiEpicTrackerRequest([property: JsonRequired] string? ConnectionId);
