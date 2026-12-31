using System.ComponentModel;
using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CodingAgent.Api.Mcp;

/// <summary>
/// The run tools of the MCP server. They call the handlers behind <c>/api/ui/runs</c>, which check the project, and answer a
/// chosen part of what those return.
/// </summary>
[McpServerToolType]
internal sealed class RunTools(
    IUserAccess access, IProjectStore projects, IPipelineRunHistoryService history, IOrchestratorRunService runService,
    IDbContextFactory<PipelineDbContext> dbFactory)
{
    internal const int MaxRuns = 50;

    internal const string OutcomesDescription =
        "Only finished runs with one of these outcomes: Succeeded, PrCreated, DraftPr, WontDo, NeedsRefinement, Failed, Timeout, Cancelled, ConflictRestart, Requeued. " +
        "A failed run is Failed or Timeout.";

    internal const string TypesDescription =
        "Only runs of these types: Implementation, Review, DecompositionAnalysis, Decomposition, Consolidation, Triage, Rework, EpicReview.";

    [McpServerTool(Name = "find_runs", Title = "Find runs", ReadOnly = true, OpenWorld = false)]
    [Description("Lists agent runs, newest first, running ones included. Filter by issue or pull request number, outcome, type and start time.")]
    public async Task<McpRunList> FindRunsAsync(
        [Description(McpProjects.ArgumentDescription)] string? project = null,
        [Description("Issue or pull request number, for example 123. Finds runs for it and runs that opened it.")] string? number = null,
        [Description(OutcomesDescription)] string[]? outcomes = null,
        [Description(TypesDescription)] string[]? types = null,
        [Description("Only runs that started at or after this time (ISO 8601), for example 2026-01-31T08:00:00Z.")] string? since = null,
        [Description("At most this many finished runs, 1 to 50.")] int limit = 20,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > MaxRuns)
            throw new McpException($"limit must be between 1 and {MaxRuns}.");

        var startedSince = McpArguments.Time(since, nameof(since));
        var query = new RunHistoryQuery(
            PageSize: limit, IncludeActive: true, Since: startedSince,
            Outcomes: McpArguments.Names<RunOutcome>(outcomes, nameof(outcomes)),
            RunTypes: McpArguments.Names<PipelineRunType>(types, nameof(types)),
            ProjectId: await McpProjects.ResolveAsync(project, access, projects, ct))
        {
            Number = string.IsNullOrWhiteSpace(number) ? null : number.Trim().TrimStart('#', '!'),
        };
        var page = (await UiRunEndpoints.GetRuns(query, access, history, runService, dbFactory, ct))
            .Read<PagedResult<PipelineRunSummary>>();
        return new McpRunList(
            // The handler puts running runs first, whatever their start, for the UI's list.
            [.. page.Items.Where(r => startedSince is null || r.StartedAtOffset >= startedSince)
                .OrderByDescending(r => r.StartedAtOffset).Select(McpRun.From)],
            page.HasMore);
    }

    [McpServerTool(Name = "get_run", Title = "Get a run", ReadOnly = true, OpenWorld = false)]
    [Description("One run in detail: outcome, failure reason with a diagnosis and next step, quality gates, model, cost, changes and the last output lines.")]
    public async Task<McpRunDetail> GetRunAsync(
        [Description("The run ID from find_runs or get_queue.")] string runId,
        [Description("How many of the last output lines to include, 0 to 200.")] int outputLines = 50,
        CancellationToken ct = default)
    {
        if (outputLines is < 0 or > PipelineConstants.OutputTailCapacity)
            throw new McpException($"outputLines must be between 0 and {PipelineConstants.OutputTailCapacity}.");
        if (!Guid.TryParse(runId, out var id))
            throw new McpException("runId must be a run ID from find_runs or get_queue, not an issue number.");

        var detail = (await UiRunEndpoints.GetRun(id, access, history, runService, dbFactory, ct)).Read<UiRunDetail>();
        var run = detail.Run;
        return new McpRunDetail(
            McpRun.From(run),
            run.FailureReason,
            McpDiagnosis.From(await DiagnoseAsync(run, ct)),
            run.QualityGateOutcomes,
            new McpAgent(detail.Agent.ProfileName, detail.Agent.Model, detail.Agent.Effort, detail.Agent.FallbackText),
            new McpUsage(run.TotalTokens, run.TotalCost),
            new McpChange(run.BranchName, run.FilesChangedCount, run.LinesAdded, run.LinesRemoved, run.RetryCount),
            run.CodeReviewAgentsRun.Count == 0
                ? null
                : new McpReview(run.CodeReviewAgentsRun, run.CodeReviewCriticalCount, run.CodeReviewWarningCount, run.CodeReviewSuggestionCount),
            [.. (await OutputAsync(run, ct)).TakeLast(outputLines)],
            [.. (run.PodLogTail ?? []).TakeLast(outputLines)]);
    }

    /// <summary>The output stored with a finished run, or what a running one has printed so far, as the run page shows it.</summary>
    private async Task<IReadOnlyList<string>> OutputAsync(PipelineRunSummary run, CancellationToken ct) =>
        run.OutputTail ?? (run.FinalStep.IsTerminal() ? [] : await runService.GetOutputBacklogAsync(run.RunId, ct));

    /// <summary>
    /// The run page's diagnosis, with the same recent failures as context. They come through the checked handler, which refuses
    /// a caller without a global role who asks across projects.
    /// </summary>
    private async Task<RunDiagnosis?> DiagnoseAsync(PipelineRunSummary run, CancellationToken ct)
    {
        if (run.FinalStep != PipelineStep.Failed)
            return null;
        var query = RunDiagnoser.RecentFailuresQuery(run, access.Grant.GlobalRole >= AccessRole.ReadOnly);
        var recent = (await UiRunEndpoints.GetRuns(query, access, history, runService, dbFactory, ct))
            .Read<PagedResult<PipelineRunSummary>>();
        return RunDiagnoser.Diagnose(run, recent.Items);
    }
}
