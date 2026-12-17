namespace CodingAgent.Infrastructure.Telemetry;

/// <summary>
/// Spec 059 DD13: marks the outbound requests of notification deliveries. Their client span is dropped
/// (<see cref="OtelNoiseFilter.FilterHttpClientRequest"/>) because its url.full would carry the webhook token;
/// the Notification.Deliver span records the result instead.
/// </summary>
public static class NotificationHttp
{
    public static readonly HttpRequestOptionsKey<bool> Marker = new("caa.notification");

    /// <summary>Whether <paramref name="request"/> carries <see cref="Marker"/> set to true.</summary>
    public static bool IsMarked(HttpRequestMessage request) =>
        request.Options.TryGetValue(Marker, out var marked) && marked;
}
