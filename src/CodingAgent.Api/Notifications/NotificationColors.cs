using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Api.Notifications;

internal enum NotificationColor { Red, Amber, Green }

internal static class NotificationColors
{
    /// <summary>Red: run.failed, credential.paused; amber: run.needs_refinement, plan.ready, triage.needs_you; green: the rest (run.pr_ready, credential.resumed, test).</summary>
    public static NotificationColor Of(string kind) => kind switch
    {
        NotificationEventKinds.RunFailed or NotificationEventKinds.CredentialPaused => NotificationColor.Red,
        NotificationEventKinds.RunNeedsRefinement or NotificationEventKinds.PlanReady or NotificationEventKinds.TriageNeedsYou => NotificationColor.Amber,
        _ => NotificationColor.Green,   // run.pr_ready, credential.resumed and test (Send test)
    };
}
