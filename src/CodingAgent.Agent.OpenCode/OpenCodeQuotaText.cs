using System.Globalization;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Spec 056 req 5.4: the error codes and texts that mean the OpenCode provider account's quota or credit is used up.
/// OpenCode turns a stream <c>insufficient_quota</c> into "Quota exceeded. Check your plan and billing details." with
/// no status code, so the message counts as much as the response body. A reset time is read when the text names one
/// ("resets at &lt;ISO-8601 time&gt;").
/// </summary>
internal static class OpenCodeQuotaText
{
    private static readonly Regex ResetsAtPattern = new(@"resets at (\d{4}-\d{2}-\d{2}T[0-9:.]+(?:Z|[+-]\d{2}:\d{2}))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly string[] Markers =
    [
        "insufficient_quota",
        "credit_balance_exhausted",
        "organization_spend_limit_exceeded",
        "project_spend_limit_exceeded",
        "organization_usage_limit_exceeded",
        "enforced_spend_limit_reached",
        "quota exceeded",
        "credit balance is too low",
    ];

    /// <summary>True when <paramref name="text"/> carries one of the quota codes or texts (case-insensitive).</summary>
    public static bool IsQuota(string? text) =>
        !string.IsNullOrEmpty(text) && Markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The reset time a quota text names ("... resets at 2026-12-17T10:06:25.242Z ..."), as UTC; null when the text names
    /// none, the time cannot be parsed, or it is not after <paramref name="now"/>.
    /// </summary>
    internal static DateTimeOffset? ResetsAt(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        Match match;
        try
        {
            match = ResetsAtPattern.Match(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!match.Success)
            return null;

        var value = match.Groups[1].Value;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) && parsed > now
            ? parsed
            : null;
    }

    /// <summary>
    /// The provider failure the agent reports for <paramref name="category"/> (unmasked; the recording decorator masks
    /// and cuts it), or null when the category pauses nothing.
    /// </summary>
    public static AgentProviderFailure? Failure(AgentErrorCategory category, string detail) => category switch
    {
        AgentErrorCategory.ProviderQuotaExhausted => new AgentProviderFailure(
            AgentProviderFailure.QuotaExhausted, ResetsAt(detail, DateTimeOffset.UtcNow), detail),
        AgentErrorCategory.PermanentAuthFailure => new AgentProviderFailure(AgentProviderFailure.AuthFailed, null, detail),
        _ => null,
    };
}
