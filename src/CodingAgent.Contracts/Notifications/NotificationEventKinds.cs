namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: the keys of the events that can be sent as notifications.</summary>
public static class NotificationEventKinds
{
    public const string RunFailed = "run.failed";
    public const string RunNeedsRefinement = "run.needs_refinement";
    public const string RunPrReady = "run.pr_ready";
    public const string PlanReady = "plan.ready";
    public const string TriageNeedsYou = "triage.needs_you";
    public const string CredentialPaused = "credential.paused";
    public const string CredentialResumed = "credential.resumed";

    /// <summary>Used by "Send test" only; never selectable and has no template.</summary>
    public const string Test = "test";

    /// <summary>The seven events, in display order.</summary>
    public static readonly IReadOnlyList<string> All = [RunFailed, RunNeedsRefinement, RunPrReady, PlanReady,
        TriageNeedsYou, CredentialPaused, CredentialResumed];

    /// <summary>The events a project destination can select and a project can override.</summary>
    public static readonly IReadOnlyList<string> ProjectEvents = [RunFailed, RunNeedsRefinement, RunPrReady,
        PlanReady, TriageNeedsYou];

    /// <summary>How an event reads in messages and the UI; an unknown key is returned as it is.</summary>
    public static string DisplayName(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return kind switch
        {
            RunFailed => "Run failed",
            RunNeedsRefinement => "Needs refinement",
            RunPrReady => "PR ready for review",
            PlanReady => "Plan ready to approve",
            TriageNeedsYou => "Triage needs you",
            CredentialPaused => "Credential paused",
            CredentialResumed => "Credential available again",
            Test => "Test",
            _ => kind,
        };
    }
}
