namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Values for the Claude Code agent provider's <c>authMode</c> setting.
/// </summary>
public static class ClaudeCodeAuthModes
{
    /// <summary>Use the Anthropic API key (billed per token).</summary>
    public const string ApiKey = "apiKey";

    /// <summary>Use the long-lived subscription token from <c>claude setup-token</c>.</summary>
    public const string Subscription = "subscription";

    /// <summary>The two modes; spec 056 removed <c>auto</c>, which picked the API key when one was configured.</summary>
    public static readonly string[] All = [Subscription, ApiKey];

    /// <summary>True when <paramref name="value"/> is one of <see cref="All"/> (case-insensitive).</summary>
    public static bool IsKnown(string? value) =>
        All.Any(m => m.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Maps any input to one of <see cref="All"/>; unknown, empty or the former <c>auto</c> become <see cref="Subscription"/>
    /// (spec 056 D8: prefer the subscription).
    /// </summary>
    public static string Normalize(string? value) =>
        All.FirstOrDefault(m => m.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Subscription;
}
