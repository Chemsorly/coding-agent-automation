using System.Globalization;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 061 req 5.9, design revision 2 B4: the Run page line of a run that ran on its row's fallback, built from the
/// work item's route snapshot and credential (the credential the item runs on, R1).
/// </summary>
internal static class RunFallbackText
{
    public static string? For(AgentRouteSnapshot? route, string? credential)
    {
        if (route is not { IsFallback: true })
            return null;
        var reason = route.FallbackReason is { Length: > 0 } r ? $" ({CredentialPauseReasons.Text(r)})" : "";
        var mainCredential = route.FallbackFrom is { Length: > 0 } f ? AgentCredentials.DisplayName(f) : null;
        return route.SwitchedAt is { } at
            ? SwitchText(route, credential, at, mainCredential, reason)
            : DispatchText(route, credential, mainCredential, reason);
    }

    // A run routed to its fallback at dispatch. Without FallbackFrom (a payload stored before spec 061 was complete)
    // the text names the credential the item runs on instead.
    private static string DispatchText(AgentRouteSnapshot route, string? credential, string? mainCredential, string reason) =>
        mainCredential is not null
            ? $"Fallback: {mainCredential} paused{reason}"
            : $"Fallback route on {To(route, credential)}: the main route's credential was paused{reason}";

    // A run that switched to its same-image fallback inside the pod.
    private static string SwitchText(AgentRouteSnapshot route, string? credential, DateTimeOffset at, string? mainCredential, string reason)
    {
        var step = string.IsNullOrWhiteSpace(route.SwitchedAtStep) ? "an unknown step" : route.SwitchedAtStep.Replace('_', ' ');
        var time = at.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        return mainCredential is not null
            ? $"Switched to {To(route, credential)} at {step}, {time} UTC: {mainCredential} refused the call{reason}"
            : $"Switched to {To(route, credential)} at {step}, {time} UTC{reason}";
    }

    private static string To(AgentRouteSnapshot route, string? credential) =>
        credential is { Length: > 0 } ? AgentCredentials.DisplayName(credential) : route.ProfileName;
}
