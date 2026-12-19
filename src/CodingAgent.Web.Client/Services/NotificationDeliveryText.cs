using System.Globalization;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;

namespace CodingAgent.Web.Services;

/// <summary>Spec 059 req 7.3: the "last delivery" text of a destination.</summary>
public static class NotificationDeliveryText
{
    public static string Format(UiDeliveryStatus? status, DateTimeOffset now)
    {
        if (status is null)
            return "Never sent";

        var label = status.Outcome switch
        {
            NotificationOutcomes.Delivered => "Delivered",
            NotificationOutcomes.Failed => "Failed",
            NotificationOutcomes.Rejected => "Rejected",
            NotificationOutcomes.RateLimited => "Rate limited",
            _ => status.Outcome,
        };
        var text = $"{label} {Age(status.AttemptedAt, now)}";
        if (status.Outcome == NotificationOutcomes.Delivered)
            return text;

        var parts = new List<string>();
        if (status.StatusCode is { } statusCode)
            parts.Add(statusCode.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(status.Error))
            parts.Add($"({status.Error})");
        return parts.Count == 0 ? text : $"{text}: {string.Join(" ", parts)}";
    }

    private static string Age(DateTimeOffset attemptedAt, DateTimeOffset now)
    {
        var elapsed = now - attemptedAt;
        if (elapsed < TimeSpan.FromMinutes(1))
            return "just now";
        if (elapsed < TimeSpan.FromHours(1))
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes} min ago");
        if (elapsed < TimeSpan.FromDays(1))
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours} h ago");
        return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalDays} d ago");
    }
}
