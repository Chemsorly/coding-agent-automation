namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: the built-in notification templates, their placeholders and preview sample values.</summary>
public static class NotificationTemplateCatalog
{
    public const string TimeFormat = "yyyy-MM-dd HH:mm 'UTC'";

    private static readonly IReadOnlyList<string> s_runPlaceholders =
    [
        "event", "project", "time", "issue.title", "issue.id", "issue.url", "run.type", "run.outcome",
        "run.url", "pr.url", "failure", "agent", "model",
    ];

    private static readonly IReadOnlyList<string> s_triagePlaceholders =
    [
        "event", "project", "time", "triage.title", "triage.state", "triage.url", "issue.url", "drafts",
    ];

    private static readonly IReadOnlyList<string> s_credentialPlaceholders =
    [
        "event", "project", "time", "credential", "reason", "source", "until", "detail",
    ];

    /// <summary>The built-in templates by event key.</summary>
    public static IReadOnlyDictionary<string, NotificationTemplate> Defaults { get; } =
        new Dictionary<string, NotificationTemplate>(StringComparer.Ordinal)
        {
            [NotificationEventKinds.RunFailed] = new(
                "Run failed: {{issue.title}}",
                "{{run.type}} for {{issue.id}} in {{project}} ended as {{run.outcome}}.\n{{failure}}"),
            [NotificationEventKinds.RunNeedsRefinement] = new(
                "Needs refinement: {{issue.title}}",
                "The analysis found {{issue.id}} in {{project}} not ready to implement. The reasons are in a comment on the issue."),
            [NotificationEventKinds.RunPrReady] = new(
                "PR ready for review: {{issue.title}}",
                "{{issue.id}} in {{project}} has a pull request ready for review."),
            [NotificationEventKinds.PlanReady] = new(
                "Epic waits for you: {{issue.title}}",
                "{{run.type}} for {{issue.id}} in {{project}} is done. Read the newest comment on the epic. To create the sub-issues it proposes, change the label to agent:epic-approved."),
            [NotificationEventKinds.TriageNeedsYou] = new(
                "Triage needs you: {{triage.title}}",
                "{{triage.state}} in {{project}}."),
            [NotificationEventKinds.CredentialPaused] = new(
                "Credential paused: {{credential}}",
                "Reason: {{reason}} ({{source}}). Paused until: {{until}}.\n{{detail}}"),
            [NotificationEventKinds.CredentialResumed] = new(
                "Credential available again: {{credential}}",
                "{{credential}} was resumed ({{source}})."),
        };

    /// <summary>The allowed placeholder names for <paramref name="kind"/>, in display order.</summary>
    public static IReadOnlyList<string> PlaceholdersFor(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return kind switch
        {
            NotificationEventKinds.RunFailed or NotificationEventKinds.RunNeedsRefinement
                or NotificationEventKinds.RunPrReady or NotificationEventKinds.PlanReady => s_runPlaceholders,
            NotificationEventKinds.TriageNeedsYou => s_triagePlaceholders,
            NotificationEventKinds.CredentialPaused or NotificationEventKinds.CredentialResumed => s_credentialPlaceholders,
            _ => [],
        };
    }

    /// <summary>One preview value for every placeholder of <paramref name="kind"/>.</summary>
    public static IReadOnlyDictionary<string, string> SampleValues(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return kind switch
        {
            NotificationEventKinds.RunFailed or NotificationEventKinds.RunNeedsRefinement
                or NotificationEventKinds.RunPrReady or NotificationEventKinds.PlanReady => RunSampleValues(kind),
            NotificationEventKinds.TriageNeedsYou => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["event"] = NotificationEventKinds.DisplayName(kind),
                ["project"] = "frontend",
                ["time"] = "2026-12-16 13:52 UTC",
                ["triage.title"] = "Login fails after the 12-15 deploy",
                ["triage.state"] = "RCA to review",
                ["triage.url"] = "https://caa.example.com/triage/7c9e6679-7425-40de-944b-e07fc1f90ae7",
                ["issue.url"] = "https://github.com/acme/frontend/issues/820",
                ["drafts"] = "2",
            },
            NotificationEventKinds.CredentialPaused => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["event"] = NotificationEventKinds.DisplayName(kind),
                ["project"] = "",
                ["time"] = "2026-12-16 13:52 UTC",
                ["credential"] = "claude-subscription",
                ["reason"] = "quota used up",
                ["source"] = "auto",
                ["until"] = "2026-12-16 18:00 UTC",
                ["detail"] = "You have reached your usage limit.",
            },
            NotificationEventKinds.CredentialResumed => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["event"] = NotificationEventKinds.DisplayName(kind),
                ["project"] = "",
                ["time"] = "2026-12-16 13:52 UTC",
                ["credential"] = "claude-subscription",
                ["reason"] = "",
                ["source"] = "manual",
                ["until"] = "",
                ["detail"] = "",
            },
            _ => new Dictionary<string, string>(StringComparer.Ordinal),
        };
    }

    private static Dictionary<string, string> RunSampleValues(string kind) => new(StringComparer.Ordinal)
    {
        ["event"] = NotificationEventKinds.DisplayName(kind),
        ["project"] = "frontend",
        ["time"] = "2026-12-16 13:52 UTC",
        ["issue.title"] = "Add dark mode toggle",
        ["issue.id"] = "acme/frontend#812",
        ["issue.url"] = "https://github.com/acme/frontend/issues/812",
        ["run.type"] = kind == NotificationEventKinds.PlanReady ? "Decomposition analysis" : "Implementation",
        ["run.outcome"] = kind switch
        {
            NotificationEventKinds.RunFailed => "Draft PR",
            NotificationEventKinds.RunNeedsRefinement => "Needs refinement",
            NotificationEventKinds.RunPrReady => "PR ready for review",
            NotificationEventKinds.PlanReady => "Succeeded",
            _ => "",
        },
        ["run.url"] = "https://caa.example.com/runs/3f2b8c1e-5d4a-4e7b-9c1d-2a6f8e0b4c71",
        ["pr.url"] = kind is NotificationEventKinds.RunFailed or NotificationEventKinds.RunPrReady
            ? "https://github.com/acme/frontend/pull/813"
            : "",
        ["failure"] = kind == NotificationEventKinds.RunFailed
            ? "Quality gates failed after 3 attempts"
            : "",
        ["agent"] = "Kiro",
        ["model"] = "auto",
    };
}
