using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Dispatch;

/// <summary>
/// Spec 061 S10: the hold text of an item whose credential is paused, by <see cref="CredentialHoldRule.Holds"/>: null
/// when the rule does not hold it (an available fallback, or nothing paused); the two-pause text when its fallback
/// credential is paused too.
/// </summary>
internal static class CredentialHoldTexts
{
    public static string? For(string? credential, string? fallbackCredential, IReadOnlyDictionary<string, AgentCredentialPause> pauses)
    {
        ArgumentNullException.ThrowIfNull(pauses);
        var paused = pauses.Keys.ToHashSet(StringComparer.Ordinal);
        if (!CredentialHoldRule.Holds(credential, fallbackCredential, paused))
            return null;
        var main = pauses[credential!];
        return fallbackCredential is not null && pauses.TryGetValue(fallbackCredential, out var fallback)
            ? HoldTexts.CredentialPausedWithFallback(main, fallback)
            : HoldTexts.CredentialPaused(main);
    }
}
