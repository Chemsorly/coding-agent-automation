using System.Net.Http.Json;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;

namespace CodingAgent.Web.Ui;

/// <summary>
/// Spec 059 req 7: Settings → System → Notifications (global admin) and the project page's Notifications tab
/// (admin on the project). Destinations never carry their URL in a response; a refusal throws
/// <see cref="InvalidOperationException"/> with the API's reason.
/// </summary>
public interface IUiNotificationClient
{
    Task<UiNotificationSettings> GetSettingsAsync(CancellationToken ct = default);

    /// <summary>Replaces the global overrides; a refusal throws InvalidOperationException with the API's reason.</summary>
    Task SaveTemplatesAsync(Dictionary<string, NotificationTemplate> templates, CancellationToken ct = default);

    Task<UiNotificationTestResult> SendGlobalTestAsync(string destinationName, CancellationToken ct = default);

    /// <summary>The last deliveries of the project's stored destinations, in stored order; admin on the project.</summary>
    Task<IReadOnlyList<UiDeliveryStatus>> GetProjectStatusAsync(string projectId, CancellationToken ct = default);

    /// <summary>Sends the test message to the form's destination; a refusal (400, 404) throws InvalidOperationException with the API's reason.</summary>
    Task<UiNotificationTestResult> SendProjectTestAsync(string projectId, NotificationDestination draft, CancellationToken ct = default);
}

public sealed class UiNotificationClient(HttpClient http, IUiAccessTokenSource tokens) : UiApiClient(http, tokens), IUiNotificationClient
{
    private const string Settings = "/api/ui/settings/notifications";
    private const string Projects = "/api/ui/settings/projects";

    public Task<UiNotificationSettings> GetSettingsAsync(CancellationToken ct = default) =>
        GetAsync(Settings, UiJsonContext.Default.UiNotificationSettings, ct);

    public Task SaveTemplatesAsync(Dictionary<string, NotificationTemplate> templates, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(templates);
        return SendJsonAsync(HttpMethod.Put, $"{Settings}/templates", templates,
            UiJsonContext.Default.DictionaryStringNotificationTemplate, ct);
    }

    public Task<UiNotificationTestResult> SendGlobalTestAsync(string destinationName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationName);
        return SendForResultAsync(HttpMethod.Post, $"{Settings}/test",
            JsonContent.Create(new UiNotificationTestRequest(destinationName), UiJsonContext.Default.UiNotificationTestRequest),
            UiJsonContext.Default.UiNotificationTestResult, ct);
    }

    public Task<IReadOnlyList<UiDeliveryStatus>> GetProjectStatusAsync(string projectId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return GetAsync($"{Projects}/{Uri.EscapeDataString(projectId)}/notifications/status",
            UiJsonContext.Default.IReadOnlyListUiDeliveryStatus, ct);
    }

    public Task<UiNotificationTestResult> SendProjectTestAsync(string projectId, NotificationDestination draft, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(draft);
        return SendForResultAsync(HttpMethod.Post, $"{Projects}/{Uri.EscapeDataString(projectId)}/notifications/test",
            JsonContent.Create(draft, UiJsonContext.Default.NotificationDestination),
            UiJsonContext.Default.UiNotificationTestResult, ct);
    }
}
