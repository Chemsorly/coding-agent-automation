using System.Text;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Writes a triage run's context: the report (<see cref="AgentWorkspacePaths.IssueContextFilePath"/>, from the
/// issue or the operator's form, which the assignment carries) and the triage context
/// (<see cref="AgentWorkspacePaths.TriageContextFilePath"/>: earlier attempts and other triages, rendered by the
/// API). Both are critical: the investigation reads them. Then it downloads the open and recently closed issues of
/// every tracker of the project into <see cref="AgentWorkspacePaths.OpenIssuesDirectory"/>, which is only enrichment.
/// </summary>
public sealed class WriteTriageContextStep : IPipelineStep
{
    private const int PageSize = 50;
    private const int MaxDescriptionChars = 2_000;
    private const string OwnTrackerName = "issue-tracker";

    private readonly string? _triageContextMarkdown;

    /// <summary>The tracker the triaged issue lives in (the job's issue provider), or null.</summary>
    internal string? OwnTrackerId { get; }

    /// <param name="triageContextMarkdown">The assignment's <see cref="JobAssignmentMessage.TriageContextMarkdown"/>.</param>
    /// <param name="ownTrackerId">The assignment's <see cref="JobAssignmentMessage.IssueProviderConfigId"/>: the tracker of the triaged issue.</param>
    public WriteTriageContextStep(string? triageContextMarkdown, string? ownTrackerId = null)
    {
        _triageContextMarkdown = triageContextMarkdown;
        OwnTrackerId = ownTrackerId;
    }

    public string StepName => "WriteTriageContext";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("WriteTriageContext");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);

        context.Callbacks.TransitionTo(PipelineStep.DownloadingOpenIssues);

        if (context.Issue is null)
        {
            await context.FailRunAsync("The triage report is missing from the job assignment", FailureReason.InfrastructureFailure, ct);
            return StepResult.Stop;
        }

        var workspace = context.Run.WorkspacePath!;
        var written = await context.TryCriticalAsync(async () =>
        {
            Directory.CreateDirectory(Path.Combine(workspace, AgentWorkspacePaths.MetadataDirectory));

            var comments = IssueCommentCaps.TakeLastPerKind(
                (context.IssueComments ?? []).OrderBy(c => c.CreatedAt).ToList(),
                TriageConstants.MaxCommentsForContext);
            UnverifiedInputTelemetry.RecordIssueContext(activity, context.Logger, context.Run.RunId, context.Issue, comments);
            var parsed = context.ParsedIssue ?? new ParsedIssue { AcceptanceCriteria = [], RequirementsSection = "" };
            var report = PromptBuilder.BuildIssueContextFileContent(
                context.Issue, parsed, comments, context.DownloadedImages, descriptionIsReport: true);
            await File.WriteAllTextAsync(Path.Combine(workspace, AgentWorkspacePaths.IssueContextFilePath), report, ct);

            var triageContext = string.IsNullOrWhiteSpace(_triageContextMarkdown)
                ? "# Triage Context\n\nThis is the first attempt, and the project has no other recent triages.\n"
                : _triageContextMarkdown;
            await File.WriteAllTextAsync(Path.Combine(workspace, AgentWorkspacePaths.TriageContextFilePath), triageContext, ct);
        }, "Write the triage report", ct);

        if (written == StepResult.Stop)
            return StepResult.Stop;

        context.Callbacks.EmitOutputLine("📋 Wrote the triage report and context");

        var (open, closed) = await DownloadIssuesAsync(context, workspace, OwnTrackerId, ct);
        context.Run.OpenIssuesDownloaded = open + closed;
        context.Callbacks.EmitOutputLine($"📥 Downloaded {open} open and {closed} recently closed issues of the project's trackers");
        return StepResult.Continue;
    }

    /// <summary>
    /// Lists the open and recently closed issues of every tracker of the project, and of the triaged issue's own
    /// tracker when no repository uses it (the epic tracker). A listing that fails is skipped: these issues only help
    /// the agent find duplicates and problems that were already fixed.
    /// </summary>
    private static async Task<(int Open, int Closed)> DownloadIssuesAsync(PipelineStepContext context, string workspace, string? ownTrackerId, CancellationToken ct)
    {
        var trackers = (context.ProjectContext?.Repositories ?? [])
            .Where(r => !string.IsNullOrEmpty(r.IssueProviderId))
            .GroupBy(r => r.IssueProviderId!, StringComparer.Ordinal)
            .Select(g => (TrackerId: g.Key, Name: g.First().TemplateName))
            .ToList();

        // A triage of an issue in the epic tracker: that tracker is not a repository's, but duplicates live there too
        if (!string.IsNullOrEmpty(ownTrackerId) && !TriageConstants.IsOperatorTriage(ownTrackerId)
            && trackers.TrueForAll(t => !string.Equals(t.TrackerId, ownTrackerId, StringComparison.Ordinal)))
        {
            trackers.Add((ownTrackerId, OwnTrackerName));
        }

        var outputDir = Path.Combine(workspace, AgentWorkspacePaths.OpenIssuesDirectory);
        Directory.CreateDirectory(outputDir);

        var maxPerTracker = Math.Max(1, context.Config.MaxOpenIssuesForContext);
        var closedBudget = OpenIssueContextWriter.ClosedIssueBudget(maxPerTracker);
        var closedSince = DateTime.UtcNow.AddDays(-OpenIssueContextWriter.ClosedIssueLookbackDays);
        var open = 0;
        var closed = 0;
        foreach (var (trackerId, name) in trackers)
        {
            var written = await WriteIssuesAsync(context, outputDir, name, isClosed: false, maxPerTracker - closedBudget,
                page => context.IssueOps.ListOpenIssuesForProviderAsync(trackerId, page, PageSize, null, ct), ct);

            // The tracker is most likely down: a second listing would only wait through its retries again
            if (written is null)
                continue;

            open += written.Value;
            closed += await WriteIssuesAsync(context, outputDir, name, isClosed: true, closedBudget,
                page => context.IssueOps.ListClosedIssuesForProviderAsync(trackerId, page, PageSize, null, closedSince, ct), ct) ?? 0;
        }

        return (open, closed);
    }

    /// <summary>Writes up to <paramref name="budget"/> issues of one listing; null when the listing failed.</summary>
    private static async Task<int?> WriteIssuesAsync(
        PipelineStepContext context, string outputDir, string repository, bool isClosed, int budget,
        Func<int, Task<PagedResult<IssueSummary>>> listPageAsync, CancellationToken ct)
    {
        try
        {
            var issues = new List<IssueSummary>();
            var page = 1;
            var more = true;
            while (more && issues.Count < budget)
            {
                var result = await listPageAsync(page++);
                // The triaged issue itself is the report, not an existing issue
                issues.AddRange(result.Items.Where(i => i.Url is null || i.Url != context.Issue?.Url));
                more = result.HasMore && result.Items.Count > 0;
            }

            var written = 0;
            foreach (var issue in issues.Take(budget))
            {
                var fileName = $"{SafeName(repository)}-{SafeName(issue.Identifier)}.md";
                await File.WriteAllTextAsync(Path.Combine(outputDir, fileName), FormatIssue(repository, issue, isClosed), ct);
                written++;
            }

            return written;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var state = isClosed ? "closed" : "open";
            context.Logger.Warning(ex, "Pipeline {RunId}: could not list the {State} issues of {Repository}'s tracker; continuing without them",
                context.Run.RunId, state, repository);
            context.Callbacks.EmitOutputLine($"⚠️ Could not list the {state} issues of {repository}");
            return null;
        }
    }

    private static string FormatIssue(string repository, IssueSummary issue, bool isClosed)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"repository: {repository}");
        sb.AppendLine($"identifier: {issue.Identifier}");
        if (isClosed)
            sb.AppendLine("status: closed");
        if (issue.Url is not null)
            sb.AppendLine($"url: {issue.Url}");
        if (issue.Labels.Count > 0)
            sb.AppendLine($"labels: [{string.Join(", ", issue.Labels)}]");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"# {UnverifiedInputText.Title(issue)}");
        var description = issue.IsAuthorVerified ? issue.Description : AgentTextNormalizer.Normalize(issue.Description);
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.AppendLine();
            if (!issue.IsAuthorVerified)
                UnverifiedInputText.AppendSectionStart(sb);
            sb.AppendLine(description.Length > MaxDescriptionChars
                ? description[..MaxDescriptionChars] + "\n…"
                : description);
        }
        return sb.ToString();
    }

    private static string SafeName(string value)
    {
        var chars = value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var name = new string(chars).Trim('_');
        return name.Length == 0 ? "x" : name;
    }
}
