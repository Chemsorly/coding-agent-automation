using CodingAgent.Pipeline.Models;

// NOTE [WARNING] The file declares namespace `CodingAgent.Web.Services.RouteInsights`, but Requirement 1
// explicitly requires namespace `CodingAgent.Web.Services` (same pattern as `FeedbackCategoryRanking.cs`)
// with `RouteRow`, `RouteCost`, `RouteGroup` and `RouteScoreboard` in that namespace. The extra
// `@using CodingAgent.Web.Services.RouteInsights` in `Insights.razor:8` and
// `tests/CodingAgent.Web.UnitTests/Services/RouteScoreboardTests.cs:3` only compensates for this deviation.
// Moving the records to CodingAgent.Web.Services would make `RouteRow` ambiguous with
// CodingAgent.Web.Components.Shared.RouteRow (RouteTable.razor.cs) in RepositoryPage.razor and would shadow
// it inside RepositoryPageService.cs and AgentRoutingSection.razor. Those files are outside the allowed diff,
// so the child namespace stays until their RouteRow references are qualified.
namespace CodingAgent.Web.Services.RouteInsights;

/// <summary>One route (profile · model · effort) and its descriptive figures within a run type.</summary>
public sealed record RouteRow(
    string Profile, string Model, string Effort,
    int Runs, int? SuccessRate, int RetryRate, double? MedianCycleSeconds,
    RouteCost Cost, int? LightTimeShare, bool LowSample);

/// <summary>One route's cost per run over the runs whose reported cost is reliable.</summary>
public sealed record RouteCost(decimal? AveragePerRun, int CostedRuns, int EligibleRuns, bool IsEstimate);

/// <summary>A run type and the routes that ran under it, most-used first.</summary>
public sealed record RouteGroup(PipelineRunType RunType, int Runs, IReadOnlyList<RouteRow> Rows);

/// <summary>
/// Groups the Insights run window by run type and route so the page can compare how each route performs:
/// runs, success rate, retry rate, median cycle time, cost per run and the light tier's share of agent
/// time. The figures are descriptive, not causal; routes of different run types did different work.
/// </summary>
public static class RouteScoreboard
{
    /// <summary>Below this many runs a row is marked as too small a sample to compare.</summary>
    public const int MinSample = 10;

    /// <summary>
    /// Cost is only comparable from <see cref="CostReliableSince"/> (2026-12-14) on: the Claude Code cumulative-cost fix (#4293) and the OpenCode subagent-cost fix (#4524) landed before this date, so earlier runs are left out of the per-route average instead of skewing it.
    /// </summary>
    public static readonly DateTimeOffset CostReliableSince = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Groups <paramref name="runs"/> by <see cref="PipelineRunSummary.RunType"/>, then by
    /// (<see cref="PipelineRunSummary.AgentProfileName"/>, <see cref="PipelineRunSummary.ModelName"/>,
    /// <see cref="PipelineRunSummary.AgentEffort"/>). Groups are ordered by run count descending, then
    /// run type ascending; rows by run count descending, then profile, model and effort (ordinal).
    /// </summary>
    public static IReadOnlyList<RouteGroup> Build(IEnumerable<PipelineRunSummary> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);

        return runs
            .GroupBy(r => r.RunType)
            .Select(typeGroup => new RouteGroup(
                typeGroup.Key,
                typeGroup.Count(),
                typeGroup
                    .GroupBy(r => (r.AgentProfileName, r.ModelName, r.AgentEffort))
                    .Select(BuildRow)
                    .OrderByDescending(row => row.Runs)
                    .ThenBy(row => row.Profile, StringComparer.Ordinal)
                    .ThenBy(row => row.Model, StringComparer.Ordinal)
                    .ThenBy(row => row.Effort, StringComparer.Ordinal)
                    .ToList()))
            .OrderByDescending(group => group.Runs)
            .ThenBy(group => group.RunType)
            .ToList();
    }

    /// <summary>Builds one route row from the runs that share a profile, model and effort.</summary>
    private static RouteRow BuildRow(
        IGrouping<(string? AgentProfileName, string? ModelName, string? AgentEffort), PipelineRunSummary> group)
    {
        var runs = group.ToList();

        return new RouteRow(
            Profile: group.Key.AgentProfileName ?? "Not recorded",
            Model: group.Key.ModelName ?? "Tool default",
            Effort: group.Key.AgentEffort ?? "Not recorded",
            Runs: runs.Count,
            SuccessRate: RunOutcomeDisplay.SuccessRate(runs),
            RetryRate: (int)Math.Round(100.0 * runs.Count(r => r.RetryCount > 0) / runs.Count),
            MedianCycleSeconds: Median(runs),
            Cost: BuildCost(runs),
            LightTimeShare: LightShare(runs),
            LowSample: runs.Count < MinSample);
    }

    /// <summary>
    /// Median start-to-finish seconds of the run's succeeded runs that have a positive duration, or null
    /// when no run qualifies. An even count uses the mean of the two middle values.
    /// </summary>
    private static double? Median(IEnumerable<PipelineRunSummary> runs)
    {
        var seconds = runs
            .Where(r => RunOutcomeDisplay.Classify(r) == RunOutcomeGroup.Succeeded && r.CompletedAtOffset is not null)
            .Select(r => (r.CompletedAtOffset!.Value - r.StartedAtOffset).TotalSeconds)
            .Where(seconds => seconds > 0)
            .OrderBy(seconds => seconds)
            .ToList();

        if (seconds.Count == 0)
            return null;

        var middle = seconds.Count / 2;
        return seconds.Count % 2 == 1
            ? seconds[middle]
            : (seconds[middle - 1] + seconds[middle]) / 2.0;
    }

    /// <summary>
    /// The route's cost per run over the runs from <see cref="CostReliableSince"/> on that reported a
    /// positive cost, with whether the costed runs whose billing mode is known were all covered by a
    /// subscription (an API-price estimate).
    /// </summary>
    private static RouteCost BuildCost(IEnumerable<PipelineRunSummary> runs)
    {
        var eligible = runs.Where(r => r.StartedAtOffset >= CostReliableSince).ToList();
        var costed = eligible.Where(r => r.TotalCost is > 0m).ToList();

        var averagePerRun = costed.Count == 0
            ? (decimal?)null
            : costed.Sum(r => r.TotalCost!.Value) / costed.Count;

        // A run that ended without a phase breakdown has no known mode and does not decide.
        var modes = costed
            .Select(r => RunUsage.ResolveBillingMode(r.PhaseBreakdown?.Values))
            .Where(mode => mode is not null)
            .ToHashSet();
        var isEstimate = modes.Count > 0 && modes.All(mode => mode == AgentBillingModes.Subscription);

        return new RouteCost(averagePerRun, costed.Count, eligible.Count, isEstimate);
    }

    /// <summary>
    /// The share of the route's agent time spent on a phase whose model differs from the run's main
    /// model — the light-tier stages. Null when no agent time was recorded or none of it was light.
    /// Phases with an unknown model count in the total but never in the light part.
    /// </summary>
    private static int? LightShare(IEnumerable<PipelineRunSummary> runs)
    {
        double total = 0;
        double light = 0;

        foreach (var run in runs)
        {
            if (run.PhaseBreakdown is not { } phases)
                continue;

            foreach (var phase in phases.Values)
            {
                total += phase.AgentTimeSeconds;
                if (phase.Model is not null && !string.Equals(phase.Model, run.ModelName, StringComparison.Ordinal))
                    light += phase.AgentTimeSeconds;
            }
        }

        if (total <= 0 || light <= 0)
            return null;

        return (int)Math.Round(100.0 * light / total);
    }
}
