using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services.RouteInsights;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="RouteScoreboard.Build"/> — the Insights "Routes" card's per-run-type,
/// per-route figures (runs, success, retries, median cycle, cost per run and light-tier share).
/// </summary>
public class RouteScoreboardTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static PipelineRunSummary Run(
        string? profile = "claude",
        string? model = "opus",
        string? effort = "auto",
        PipelineRunType runType = PipelineRunType.Implementation,
        int retryCount = 0,
        PipelineStep finalStep = PipelineStep.Completed,
        RunOutcome? outcome = RunOutcome.Succeeded,
        DateTimeOffset? startedAt = null,
        TimeSpan? duration = null,
        bool completed = true,
        decimal? totalCost = null,
        IReadOnlyDictionary<string, PhaseUsage>? phases = null)
    {
        var started = startedAt ?? Start;
        return new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "1",
            IssueTitle = "t",
            FinalStep = finalStep,
            Outcome = outcome,
            StartedAtOffset = started,
            CompletedAtOffset = completed ? started.Add(duration ?? TimeSpan.FromMinutes(5)) : null,
            RetryCount = retryCount,
            RunType = runType,
            AgentProfileName = profile,
            ModelName = model,
            AgentEffort = effort,
            TotalCost = totalCost,
            PhaseBreakdown = phases,
            InitiatedBy = "manual",
        };
    }

    private static IReadOnlyDictionary<string, PhaseUsage> Phases(
        params (string Key, double Seconds, string? Model, string? BillingMode)[] phases) =>
        phases.ToDictionary(
            p => p.Key,
            p => new PhaseUsage(0, null, 1, p.Seconds, "test", p.Model) { BillingMode = p.BillingMode });

    [Fact]
    public void Build_GroupsByRunTypeThenRoute_AndOrdersByRunCount()
    {
        Assert.Throws<ArgumentNullException>(() => RouteScoreboard.Build(null!));

        var runs = new[]
        {
            // Different run counts so the groups and rows must be ordered by Runs descending, not by enum
            // or insertion order.
            Run(runType: PipelineRunType.Implementation, profile: "beta", model: "m", effort: "auto"),
            Run(runType: PipelineRunType.Implementation, profile: "beta", model: "m", effort: "auto"),
            Run(runType: PipelineRunType.Implementation, profile: "beta", model: "m", effort: "auto"),
            // Equal counts inside Implementation, inserted in the non-ordinal order ("alpha" before "Zeta").
            // Same profile with different effort stays a separate route, and effort breaks the tie.
            Run(runType: PipelineRunType.Implementation, profile: "alpha", model: "a", effort: "b"),
            Run(runType: PipelineRunType.Implementation, profile: "alpha", model: "a", effort: "b"),
            Run(runType: PipelineRunType.Implementation, profile: "alpha", model: "a", effort: "a"),
            Run(runType: PipelineRunType.Implementation, profile: "alpha", model: "a", effort: "a"),
            // Same profile across different models stays separate, and model breaks the tie.
            Run(runType: PipelineRunType.Implementation, profile: "Zeta", model: "sonnet", effort: "auto"),
            Run(runType: PipelineRunType.Implementation, profile: "Zeta", model: "sonnet", effort: "auto"),
            Run(runType: PipelineRunType.Implementation, profile: "Zeta", model: "opus", effort: "auto"),
            Run(runType: PipelineRunType.Implementation, profile: "Zeta", model: "opus", effort: "auto"),
            Run(runType: PipelineRunType.Implementation, profile: "Zeta", model: "opus", effort: "high"),
            Run(runType: PipelineRunType.Implementation, profile: "Zeta", model: "opus", effort: "high"),
            // Different counts across run types, inserted with the later enum value first.
            Run(runType: PipelineRunType.Triage, profile: "triage"),
            Run(runType: PipelineRunType.Triage, profile: "triage"),
            Run(runType: PipelineRunType.Review, profile: "review"),
            Run(runType: PipelineRunType.Review, profile: "review"),
            Run(runType: PipelineRunType.Review, profile: "review"),
        };

        var result = RouteScoreboard.Build(runs);

        result.Select(g => g.RunType).Should().Equal(
            PipelineRunType.Implementation, PipelineRunType.Review, PipelineRunType.Triage);
        result.Select(g => g.Runs).Should().Equal(13, 3, 2);

        // Rows with equal counts fall back to ordinal profile, model and effort order; "Zeta" ('Z')
        // sorts before "alpha" ('a'), and the helper's defaults are model "opus", effort "auto".
        result[0].Rows.Select(r => (r.Profile, r.Model, r.Effort, r.Runs)).Should().Equal(
            ("beta", "m", "auto", 3),
            ("Zeta", "opus", "auto", 2),
            ("Zeta", "opus", "high", 2),
            ("Zeta", "sonnet", "auto", 2),
            ("alpha", "a", "a", 2),
            ("alpha", "a", "b", 2));
    }

    [Fact]
    public void Build_LabelsNullProfileModelAndEffort()
    {
        var result = RouteScoreboard.Build([Run(profile: null, model: null, effort: null)]);

        var row = result.Single().Rows.Single();
        row.Profile.Should().Be("Not recorded");
        row.Model.Should().Be("Tool default");
        row.Effort.Should().Be("Not recorded");
    }

    [Fact]
    public void Build_SuccessRate_UsesRunOutcomeDisplay_ExcludingRejected()
    {
        var runs = new[]
        {
            Run(finalStep: PipelineStep.Completed, outcome: RunOutcome.Succeeded),
            Run(finalStep: PipelineStep.Failed, outcome: RunOutcome.Failed),
            Run(finalStep: PipelineStep.Completed, outcome: RunOutcome.NeedsRefinement),
            Run(finalStep: PipelineStep.Completed, outcome: RunOutcome.WontDo),
            Run(finalStep: PipelineStep.ConflictRestart, outcome: RunOutcome.ConflictRestart),
        };

        var row = RouteScoreboard.Build(runs).Single().Rows.Single();

        row.Runs.Should().Be(5);
        // 1 succeeded of 2 decided (succeeded + failed); rejected and restarted are left out.
        row.SuccessRate.Should().Be(50);
    }

    [Fact]
    public void Build_RetryRate_IsShareOfRunsWithRetries()
    {
        var runs = new[]
        {
            Run(retryCount: 2),
            Run(retryCount: 0),
            Run(retryCount: 0),
            Run(retryCount: 0),
        };

        RouteScoreboard.Build(runs).Single().Rows.Single().RetryRate.Should().Be(25);
    }

    [Fact]
    public void Build_MedianCycle_EvenAndOddCounts_OnlySucceededRuns()
    {
        var runs = new[]
        {
            // Odd count: 100, 200, 1000 -> median 200, while the mean would be 433.3.
            Run(profile: "odd", duration: TimeSpan.FromSeconds(100)),
            Run(profile: "odd", duration: TimeSpan.FromSeconds(1000)),
            Run(profile: "odd", duration: TimeSpan.FromSeconds(200)),
            // A failed run with a huge cycle must not move the median.
            Run(profile: "odd", finalStep: PipelineStep.Failed, outcome: RunOutcome.Failed,
                duration: TimeSpan.FromSeconds(100_000)),
            // Neither may a succeeded run with no completion or one with a zero duration: including the
            // zero would make the count even and the median 150.
            Run(profile: "odd", completed: false, duration: TimeSpan.FromSeconds(100_000)),
            Run(profile: "odd", duration: TimeSpan.Zero),
            // Even count: 100, 300 -> mean of the middle two = 200.
            Run(profile: "even", duration: TimeSpan.FromSeconds(100)),
            Run(profile: "even", duration: TimeSpan.FromSeconds(300)),
            // A failed run and a succeeded run with no duration: nothing qualifies, so no median.
            Run(profile: "none", finalStep: PipelineStep.Failed, outcome: RunOutcome.Failed,
                duration: TimeSpan.FromSeconds(50)),
            Run(profile: "none", completed: false),
        };

        var rows = RouteScoreboard.Build(runs).Single().Rows;

        rows.Single(r => r.Profile == "odd").MedianCycleSeconds.Should().Be(200.0);
        rows.Single(r => r.Profile == "even").MedianCycleSeconds.Should().Be(200.0);
        rows.Single(r => r.Profile == "none").MedianCycleSeconds.Should().BeNull(
            "no succeeded run with a positive duration qualifies");
    }

    [Fact]
    public void Build_Cost_IgnoresRunsBeforeCostReliableSince()
    {
        var runs = new[]
        {
            Run(startedAt: RouteScoreboard.CostReliableSince.AddDays(-1), totalCost: 10m,
                phases: Phases(("codegen", 600, "opus", AgentBillingModes.Subscription))),
            // Exactly on the boundary is eligible: the filter is StartedAtOffset >= CostReliableSince.
            Run(startedAt: RouteScoreboard.CostReliableSince, totalCost: 4m),
            Run(startedAt: RouteScoreboard.CostReliableSince.AddDays(1), totalCost: 2m),
        };

        var cost = RouteScoreboard.Build(runs).Single().Rows.Single().Cost;

        cost.EligibleRuns.Should().Be(2);
        cost.CostedRuns.Should().Be(2);
        cost.AveragePerRun.Should().Be(3m);
        cost.IsEstimate.Should().BeFalse("the reliable runs have no recorded billing mode");
    }

    [Fact]
    public void Build_Cost_NullAverageWhenNoCostedRuns()
    {
        var runs = new[]
        {
            Run(startedAt: RouteScoreboard.CostReliableSince.AddDays(1), totalCost: null),
            Run(startedAt: RouteScoreboard.CostReliableSince.AddDays(1), totalCost: 0m),
            Run(startedAt: RouteScoreboard.CostReliableSince.AddDays(-5), totalCost: 4m),
        };

        var cost = RouteScoreboard.Build(runs).Single().Rows.Single().Cost;

        cost.EligibleRuns.Should().Be(2);
        cost.CostedRuns.Should().Be(0);
        cost.AveragePerRun.Should().BeNull();
        cost.IsEstimate.Should().BeFalse();
    }

    [Fact]
    public void Build_Cost_IsEstimate_WhenAllCostedRunsAreSubscription()
    {
        var started = RouteScoreboard.CostReliableSince.AddDays(1);
        var subscription = Phases(("codegen", 600, "opus", AgentBillingModes.Subscription));
        var api = Phases(("codegen", 600, "opus", AgentBillingModes.Api));

        var runs = new[]
        {
            Run(profile: "sub", startedAt: started, totalCost: 1m, phases: subscription),
            Run(profile: "sub", startedAt: started, totalCost: 3m, phases: subscription),
            Run(profile: "api", startedAt: started, totalCost: 5m, phases: api),
            // One subscription and one API run: not every costed run is an estimate.
            Run(profile: "mixed", startedAt: started, totalCost: 2m, phases: subscription),
            Run(profile: "mixed", startedAt: started, totalCost: 4m, phases: api),
        };

        var rows = RouteScoreboard.Build(runs).Single().Rows;

        var sub = rows.Single(r => r.Profile == "sub");
        sub.Cost.AveragePerRun.Should().Be(2m);
        sub.Cost.IsEstimate.Should().BeTrue();

        rows.Single(r => r.Profile == "api").Cost.IsEstimate.Should().BeFalse();
        rows.Single(r => r.Profile == "mixed").Cost.IsEstimate.Should().BeFalse(
            "only every costed run being a subscription makes the average an estimate");
    }

    [Fact]
    public void Build_Cost_RunWithoutABreakdown_KeepsTheEstimateMark()
    {
        var started = RouteScoreboard.CostReliableSince.AddDays(1);

        var runs = new[]
        {
            Run(startedAt: started, totalCost: 1m,
                phases: Phases(("codegen", 600, "opus", AgentBillingModes.Subscription))),
            // A run that died: it has a cost but no phase breakdown, so its billing mode is unknown.
            Run(startedAt: started, totalCost: 3m),
        };

        var cost = RouteScoreboard.Build(runs).Single().Rows.Single().Cost;

        cost.IsEstimate.Should().BeTrue("a run with an unknown billing mode does not decide");
        cost.AveragePerRun.Should().Be(2m);
    }

    [Fact]
    public void Build_LightTimeShare_CountsPhasesWhoseModelDiffersFromRunModel()
    {
        // Two runs on the same route, each with its own light phase, so the share comes from summing both.
        var first = Phases(
            ("codegen", 300, "opus", null),
            ("cleanup", 100, "haiku", null),
            ("pr_description", 100, null, null));
        var second = Phases(
            ("codegen", 400, "opus", null),
            ("fix_warnings", 200, "haiku", null));

        var row = RouteScoreboard.Build(
            [Run(model: "opus", phases: first), Run(model: "opus", phases: second)]).Single().Rows.Single();

        // 300 light of 1100 total agent time; the unknown-model phase counts in the total but not in the
        // light part.
        row.Runs.Should().Be(2);
        row.LightTimeShare.Should().Be(27);
    }

    [Fact]
    public void Build_LightTimeShare_NullWhenNoLightPhase()
    {
        var runs = new[]
        {
            Run(profile: "main", model: "opus",
                phases: Phases(("codegen", 400, "opus", null), ("analysis", 100, "opus", null))),
            Run(profile: "none", model: "opus", phases: null),
        };

        var rows = RouteScoreboard.Build(runs).Single().Rows;

        rows.Single(r => r.Profile == "main").LightTimeShare.Should().BeNull();
        rows.Single(r => r.Profile == "none").LightTimeShare.Should().BeNull();
    }

    [Fact]
    public void Build_LowSample_BelowMinSample()
    {
        var runs = Enumerable.Range(0, 9).Select(_ => Run(profile: "small"))
            .Concat(Enumerable.Range(0, 10).Select(_ => Run(profile: "big")))
            .ToList();

        var rows = RouteScoreboard.Build(runs).Single().Rows;

        rows.Single(r => r.Profile == "small").LowSample.Should().BeTrue();
        rows.Single(r => r.Profile == "big").LowSample.Should().BeFalse();
    }
}
