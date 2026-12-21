using System.Net;
using System.Net.Http.Json;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Ui;

/// <summary>
/// Spec 058 DD8, req 2.1, 2.2: updates a credential's model list (its list key, admin). The update runs a model-fetch
/// Job in the API and can take minutes (DV3).
/// </summary>
public interface IUiModelListClient
{
    /// <summary>The stored list after a successful update, or the reason the update failed (409, 502, …).</summary>
    Task<(AgentModelList? List, string? Error)> UpdateAsync(string credential, CancellationToken ct = default);
}

public sealed class UiModelListClient(HttpClient http, IUiAccessTokenSource tokens) : UiApiClient(http, tokens), IUiModelListClient
{
    public async Task<(AgentModelList? List, string? Error)> UpdateAsync(string credential, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/ui/settings/models/{Uri.EscapeDataString(credential)}/update");
        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.GatewayTimeout)
            return (null, RequestTimedOut);
        if (!response.IsSuccessStatusCode)
            return (null, await ReadReasonAsync(response, ct));
        return (await response.Content.ReadFromJsonAsync(UiJsonContext.Default.AgentModelList, ct), null);
    }
}
