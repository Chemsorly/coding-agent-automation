using System.Net.Http.Json;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;

namespace CodingAgent.Web.Ui;

/// <summary>
/// Spec 059 req 7: Settings → System → Notifications (global admin). Global destinations never carry their URL;
/// a refusal throws <see cref="InvalidOperationException"/> with the API's reason.
/// </summary>
public interface IUiNotificationClient
{
    Task<UiNotificationSettings> GetSettingsAsync(CancellationToken ct = default);

    /// <summary>Replaces the global overrides; a refusal throws InvalidOperationException with the API's reason.</summary>
    Task SaveTemplatesAsync(Dictionary<string, NotificationTemplate> templates, CancellationToken ct = default);

    Task<UiNotificationTestResult> SendGlobalTestAsync(string destinationName, CancellationToken ct = default);
}

public sealed class UiNotificationClient(HttpClient http, IUiAccessTokenSource tokens) : UiApiClient(http, tokens), IUiNotificationClient
{
    private const string Settings = "/api/ui/settings/notifications";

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
}
