using System.Net.Http.Json;
using System.Text.Json;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Ui;

/// <summary>
/// The connections, repositories and epic tracker of one project, for its admins (spec 062). Credentials come back as
/// "****". A refusal throws <see cref="InvalidOperationException"/> with the API's reason.
/// </summary>
public interface IUiProjectConnectionClient
{
    /// <summary>What the Connections tab shows; null when the project does not exist.</summary>
    Task<UiProjectConnections?> GetConnectionsAsync(string projectId, CancellationToken ct = default);

    /// <summary>Checks and adds a connection; the API gives it its ID.</summary>
    Task<UiSavedConnection> AddConnectionAsync(string projectId, ProviderConfig draft, CancellationToken ct = default);

    /// <summary>Changes a connection; "****" keeps the stored credential, only for the repository it was entered for.</summary>
    Task<UiSavedConnection> ChangeConnectionAsync(string projectId, string connectionId, ProviderConfig draft, CancellationToken ct = default);

    Task DeleteConnectionAsync(string projectId, string connectionId, CancellationToken ct = default);

    /// <summary>Checks a draft; with <paramref name="connectionId"/>, "****" stands for that connection's credential.</summary>
    Task<UiProviderCheck> CheckConnectionAsync(string projectId, string? connectionId, ProviderConfig draft, CancellationToken ct = default);

    /// <summary>The repositories the entered GitHub App can reach.</summary>
    Task<IReadOnlyList<UiRepository>> ListRepositoriesAsync(string projectId, ProviderConfig draft, CancellationToken ct = default);

    /// <summary>Creates the agent labels on a tracker; true when all of them exist afterwards.</summary>
    Task<bool> EnsureAgentLabelsAsync(string projectId, string connectionId, CancellationToken ct = default);

    /// <summary>Adds a repository with its connections; a refusal throws <see cref="RepositoryRefusedException"/>.</summary>
    Task<UiAddedRepository> AddRepositoryAsync(string projectId, UiAddRepositoryRequest request, CancellationToken ct = default);

    Task SaveBindingAsync(string projectId, string templateId, UiRepositoryBinding binding, CancellationToken ct = default);

    Task RemoveRepositoryAsync(string projectId, string templateId, CancellationToken ct = default);

    /// <summary>Sets the project's epic tracker, or none with null.</summary>
    Task SetEpicTrackerAsync(string projectId, string? connectionId, CancellationToken ct = default);
}

/// <summary>Why a repository was not added, and at which part of the form; null when it concerns the whole.</summary>
public sealed class RepositoryRefusedException(UiRepositoryPart? part, string message) : InvalidOperationException(message)
{
    public UiRepositoryPart? Part { get; } = part;
}

public sealed class UiProjectConnectionClient(HttpClient http, IUiAccessTokenSource tokens) : UiApiClient(http, tokens), IUiProjectConnectionClient
{
    private static string Project(string projectId, string rest) => $"/api/ui/settings/projects/{Uri.EscapeDataString(projectId)}/{rest}";

    private static string Connection(string projectId, string connectionId, string rest = "") =>
        Project(projectId, $"connections/{Uri.EscapeDataString(connectionId)}{rest}");

    private static string Repository(string projectId, string templateId, string rest = "") =>
        Project(projectId, $"repositories/{Uri.EscapeDataString(templateId)}{rest}");

    public Task<UiProjectConnections?> GetConnectionsAsync(string projectId, CancellationToken ct = default) =>
        FindAsync(Project(projectId, "connections"), UiJsonContext.Default.UiProjectConnections, ct);

    public Task<UiSavedConnection> AddConnectionAsync(string projectId, ProviderConfig draft, CancellationToken ct = default) =>
        SendForResultAsync(HttpMethod.Post, Project(projectId, "connections"), Body(draft), UiJsonContext.Default.UiSavedConnection, ct);

    public Task<UiSavedConnection> ChangeConnectionAsync(string projectId, string connectionId, ProviderConfig draft, CancellationToken ct = default) =>
        SendForResultAsync(HttpMethod.Put, Connection(projectId, connectionId), Body(draft), UiJsonContext.Default.UiSavedConnection, ct);

    public Task DeleteConnectionAsync(string projectId, string connectionId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, Connection(projectId, connectionId), ct);

    public Task<UiProviderCheck> CheckConnectionAsync(string projectId, string? connectionId, ProviderConfig draft, CancellationToken ct = default) =>
        SendForResultAsync(HttpMethod.Post, Project(projectId, "connections/check"),
            JsonContent.Create(new UiConnectionCheckRequest(connectionId, draft), UiJsonContext.Default.UiConnectionCheckRequest),
            UiJsonContext.Default.UiProviderCheck, ct);

    public Task<IReadOnlyList<UiRepository>> ListRepositoriesAsync(string projectId, ProviderConfig draft, CancellationToken ct = default) =>
        SendForResultAsync(HttpMethod.Post, Project(projectId, "connections/repositories"), Body(draft), UiJsonContext.Default.IReadOnlyListUiRepository, ct);

    public Task<bool> EnsureAgentLabelsAsync(string projectId, string connectionId, CancellationToken ct = default) =>
        SendForResultAsync(HttpMethod.Post, Connection(projectId, connectionId, "/agent-labels"), null, UiJsonContext.Default.Boolean, ct);

    public async Task<UiAddedRepository> AddRepositoryAsync(string projectId, UiAddRepositoryRequest request, CancellationToken ct = default)
    {
        try
        {
            return await SendForResultAsync(HttpMethod.Post, Project(projectId, "repositories"),
                JsonContent.Create(request, UiJsonContext.Default.UiAddRepositoryRequest), UiJsonContext.Default.UiAddedRepository, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith('{') && ReadRefusal(ex.Message) is { } refusal)
        {
            throw new RepositoryRefusedException(refusal.Part, refusal.Message);
        }
    }

    public Task SaveBindingAsync(string projectId, string templateId, UiRepositoryBinding binding, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Put, Repository(projectId, templateId, "/binding"), binding, UiJsonContext.Default.UiRepositoryBinding, ct);

    public Task RemoveRepositoryAsync(string projectId, string templateId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, Repository(projectId, templateId), ct);

    public Task SetEpicTrackerAsync(string projectId, string? connectionId, CancellationToken ct = default) =>
        SendJsonAsync(HttpMethod.Put, Project(projectId, "epic-tracker"), new UiEpicTrackerRequest(connectionId), UiJsonContext.Default.UiEpicTrackerRequest, ct);

    private static JsonContent Body(ProviderConfig draft) => JsonContent.Create(draft, UiJsonContext.Default.ProviderConfig);

    /// <summary>The refusal names the part of the form, so it is an object, unlike the plain texts of the other routes.</summary>
    private static UiRepositoryRefusal? ReadRefusal(string body)
    {
        try
        {
            return JsonSerializer.Deserialize(body, UiJsonContext.Default.UiRepositoryRefusal) is { Message.Length: > 0 } refusal ? refusal : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
