using CodingAgent.Pipeline.Models;

namespace CodingAgent.Contracts.Ui;

/// <summary>PUT /api/ui/settings/provider-configs/owner: the connections and their new owner project; null makes them global.</summary>
public sealed record UiConnectionOwnerRequest(IReadOnlyList<string> ConnectionIds, string? ProjectId);

/// <summary>
/// The Connections tab of a project (<c>GET /api/ui/settings/projects/{projectId}/connections</c>, admin on the project).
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
    int BrainReviewAfterRuns);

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
