using System.Diagnostics;
using System.Globalization;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;

namespace CodingAgent.Pipeline.Services.Notifications;

/// <summary>Spec 059: turns a finished run, a rejected run, a triage or a credential pause into a notification event.</summary>
public static class NotificationEventFactory
{
    private const int MaxFailureLength = 300;

    public static NotificationEvent? ForRun(PipelineRun run, RunOutcome? outcome, DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.IsConsolidation())
            return null;

        var kind = KindFor(run, outcome);
        if (kind is null)
            return null;

        return CreateRunEvent(
            run,
            kind,
            OutcomeText(outcome!.Value),
            CutRedacted(run.FailureReason),
            occurredAt);
    }

    public static NotificationEvent? ForRejectedRun(PipelineRun run, string reason, DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(reason);
        if (run.IsConsolidation())
            return null;

        return CreateRunEvent(
            run,
            NotificationEventKinds.RunFailed,
            OutcomeText(RunOutcome.Failed),
            CutRedacted(reason),
            occurredAt);
    }

    public static NotificationEvent? ForTriage(TriageRecord triage, string? projectName, DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(triage);
        if (triage.State is not (TriageState.NeedsReview or TriageState.NeedsInput))
            return null;

        const string kind = NotificationEventKinds.TriageNeedsYou;
        var values = BuildValues(kind, occurredAt, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["project"] = projectName,
            ["triage.title"] = triage.Title,
            ["triage.state"] = TriageStateText(triage.State),
            ["triage.url"] = "",
            ["issue.url"] = triage.IssueUrl,
            ["drafts"] = triage.Drafts.Count.ToString(CultureInfo.InvariantCulture),
        });

        return new NotificationEvent
        {
            Kind = kind,
            ProjectId = ParseProjectId(triage.ProjectId),
            Values = values,
            CockpitPath = $"/triage/{triage.Id:D}",
            OccurredAt = occurredAt,
            ParentContext = Activity.Current?.Context ?? default,
            TriageId = triage.Id,
        };
    }

    public static NotificationEvent ForCredentialPaused(AgentCredentialPause pause, DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(pause);
        const string kind = NotificationEventKinds.CredentialPaused;
        var values = BuildValues(kind, occurredAt, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["project"] = "",
            ["credential"] = pause.Credential,
            ["reason"] = CredentialPauseReasons.Text(pause.Reason),
            ["source"] = pause.Source,
            ["until"] = pause.Until is { } until
                ? until.UtcDateTime.ToString(NotificationTemplateCatalog.TimeFormat, CultureInfo.InvariantCulture)
                : "unknown",
            ["detail"] = CutRedacted(pause.Detail),
        });

        return new NotificationEvent
        {
            Kind = kind,
            Values = values,
            CockpitPath = CredentialCockpitPath,
            OccurredAt = occurredAt,
            ParentContext = Activity.Current?.Context ?? default,
            Credential = pause.Credential,
        };
    }

    public static NotificationEvent ForCredentialResumed(string credential, string source, DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(source);
        const string kind = NotificationEventKinds.CredentialResumed;
        var values = BuildValues(kind, occurredAt, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["project"] = "",
            ["credential"] = credential,
            ["reason"] = "",
            ["source"] = source,
            ["until"] = "",
            ["detail"] = "",
        });

        return new NotificationEvent
        {
            Kind = kind,
            Values = values,
            CockpitPath = CredentialCockpitPath,
            OccurredAt = occurredAt,
            ParentContext = Activity.Current?.Context ?? default,
            Credential = credential,
        };
    }

    private static string CredentialCockpitPath => $"/settings?section={SettingsNodes.AgentCredentials}";

    private static string? KindFor(PipelineRun run, RunOutcome? outcome) => outcome switch
    {
        RunOutcome.Failed or RunOutcome.Timeout or RunOutcome.DraftPr => NotificationEventKinds.RunFailed,
        RunOutcome.NeedsRefinement => NotificationEventKinds.RunNeedsRefinement,
        RunOutcome.PrCreated => NotificationEventKinds.RunPrReady,
        RunOutcome.Succeeded when run.RunType == PipelineRunType.DecompositionAnalysis =>
            NotificationEventKinds.PlanReady,
        RunOutcome.Succeeded when run.RunType == PipelineRunType.EpicReview && run.FinalLabel == AgentLabels.Review =>
            NotificationEventKinds.PlanReady,
        _ => null,
    };

    private static NotificationEvent CreateRunEvent(
        PipelineRun run,
        string kind,
        string outcomeText,
        string failure,
        DateTimeOffset occurredAt)
    {
        var values = BuildValues(kind, occurredAt, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["project"] = run.ProjectName,
            ["issue.title"] = run.IssueTitle,
            ["issue.id"] = run.IssueIdentifier.Value,
            ["issue.url"] = run.IssueUrl,
            ["run.type"] = RunTypeText(run.RunType),
            ["run.outcome"] = outcomeText,
            ["run.url"] = "",
            ["pr.url"] = run.PullRequestUrl,
            ["failure"] = failure,
            ["agent"] = run.AgentProfileName,
            ["model"] = run.ModelName,
        });

        return new NotificationEvent
        {
            Kind = kind,
            ProjectId = ParseProjectId(run.ProjectId),
            Values = values,
            CockpitPath = $"/runs/{run.RunId}",
            OccurredAt = occurredAt,
            ParentContext = Activity.Current?.Context ?? default,
            RunId = run.RunId,
        };
    }

    private static Dictionary<string, string> BuildValues(
        string kind,
        DateTimeOffset occurredAt,
        IReadOnlyDictionary<string, string?> source)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var placeholder in NotificationTemplateCatalog.PlaceholdersFor(kind))
        {
            var value = placeholder switch
            {
                "event" => NotificationEventKinds.DisplayName(kind),
                "time" => occurredAt.UtcDateTime.ToString(NotificationTemplateCatalog.TimeFormat, CultureInfo.InvariantCulture),
                _ => source.TryGetValue(placeholder, out var raw) ? raw ?? "" : "",
            };
            values[placeholder] = value;
        }
        return values;
    }

    private static string RunTypeText(PipelineRunType runType) => runType switch
    {
        PipelineRunType.Implementation => "Implementation",
        PipelineRunType.Review => "Review",
        PipelineRunType.Rework => "Rework",
        PipelineRunType.DecompositionAnalysis => "Decomposition analysis",
        PipelineRunType.Decomposition => "Decomposition",
        PipelineRunType.EpicReview => "Epic review",
        PipelineRunType.Consolidation => "Consolidation",
        PipelineRunType.Triage => "Triage",
        _ => runType.ToString(),
    };

    private static string OutcomeText(RunOutcome outcome) => outcome switch
    {
        RunOutcome.Failed => "Failed",
        RunOutcome.Timeout => "Timed out",
        RunOutcome.DraftPr => "Draft PR",
        RunOutcome.NeedsRefinement => "Needs refinement",
        RunOutcome.PrCreated => "PR ready for review",
        RunOutcome.Succeeded => "Succeeded",
        _ => outcome.ToString(),
    };

    private static string TriageStateText(TriageState state) => state switch
    {
        TriageState.NeedsReview => "RCA to review",
        TriageState.NeedsInput => "Questions to answer",
        _ => "",
    };

    private static string CutRedacted(string? text) =>
        NotificationTemplateRenderer.Cut(SecretPatternRedactor.Redact(text ?? ""), MaxFailureLength);

    private static Guid? ParseProjectId(string? projectId) =>
        Guid.TryParse(projectId, out var id) ? id : null;
}
