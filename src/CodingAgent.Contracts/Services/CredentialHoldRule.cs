namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Spec 061 S10: a Pending item waits for a paused credential when its credential is paused and it has no fallback,
/// or its fallback credential is paused too. The EF query in PendingHoldResets and the dispatch code use the same rule.
/// </summary>
public static class CredentialHoldRule
{
    public static bool Holds(string? credential, string? fallbackCredential, IReadOnlySet<string> paused)
    {
        ArgumentNullException.ThrowIfNull(paused);
        return credential is not null && paused.Contains(credential)
            && (fallbackCredential is null || paused.Contains(fallbackCredential));
    }
}
