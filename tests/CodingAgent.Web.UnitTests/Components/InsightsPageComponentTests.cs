using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for the Insights page. Covers the #2943 behaviour that a later merge had silently
/// reverted (page size, gate "no data" vs "no failures"), the outcome classification of terminal-like
/// steps, and the outcome-mix layout when the cost card is hidden.
/// </summary>
public class InsightsPageComponentTests : BunitContext
{
    private readonly Mock<CodingAgent.Web.Ui.IUiRunClient> _history = new();

    public InsightsPageComponentTests()
    {
        Services.AddSingleton(_history.Object);
        Services.AddSingleton(new CockpitState());
        Services.AddSingleton(Mock.Of<IJSRuntime>());
    }

    private void Returns(params PipelineRunSummary[] runs) =>
        _history.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = runs.ToList(), Page = 1, PageSize = 500, HasMore = false });

    private static PipelineRunSummary Run(PipelineStep finalStep, IReadOnlyList<GateOutcome>? gates = null, long tokens = 0, DateTimeOffset? startedAt = null, RunFeedback? feedback = null, RunOutcome? outcome = null) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "1",
        IssueTitle = "t",
        FinalStep = finalStep,
        Outcome = outcome,
        StartedAtOffset = startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAtOffset = DateTimeOffset.UtcNow,
        TotalTokens = tokens,
        QualityGateOutcomes = gates?.ToList() ?? [],
        InitiatedBy = "manual",
        Feedback = feedback,
    };

    private static PipelineRunSummary RouteRun(
        string profile, string model, TimeSpan? duration = null, PipelineRunType runType = PipelineRunType.Implementation)
    {
        var completedAt = DateTimeOffset.UtcNow;
        return new()
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "1",
            IssueTitle = "t",
            RunType = runType,
            FinalStep = PipelineStep.Completed,
            Outcome = RunOutcome.Succeeded,
            StartedAtOffset = completedAt - (duration ?? TimeSpan.FromMinutes(5)),
            CompletedAtOffset = completedAt,
            InitiatedBy = "manual",
            AgentProfileName = profile,
            ModelName = model,
            AgentEffort = "auto",
        };
    }

    private static string? StatValue(IRenderedComponent<Insights> cut, string labelPrefix) =>
        cut.FindAll(".cockpit-stat")
            .FirstOrDefault(s => s.QuerySelector(".cockpit-stat-l")?.TextContent.Trim().StartsWith(labelPrefix) == true)
            ?.QuerySelector(".cockpit-stat-v")?.TextContent.Trim();

    [Fact]
    public void Load_RequestsFiveHundredRuns()
    {
        Returns(Run(PipelineStep.Completed));

        Render<Insights>();

        _history.Verify(c => c.GetRunHistoryAsync(
            It.Is<RunHistoryQuery>(q => q.Page == 1 && q.PageSize == 500 && !q.FeedbackOnly && !q.IncludeActive),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void OutcomeMix_ClassifiesTerminalLikeSteps_AndSuccessRateIgnoresRestarts()
    {
        Returns(
            Run(PipelineStep.Completed),
            Run(PipelineStep.PrMerged),
            Run(PipelineStep.Failed),
            Run(PipelineStep.PrClosed),
            Run(PipelineStep.ConflictRestart));

        var cut = Render<Insights>();

        // succeeded 2 (completed + merged) of 4 decided (the restart doesn't count)
        StatValue(cut, "Success rate").Should().Be("50%");
        var legend = cut.Markup;
        legend.Should().Contain("Succeeded <strong").And.Contain("Restarted <strong");
        cut.FindAll("[title='Restarted: 1']").Should().ContainSingle("the restart gets its own outcome-mix segment");
        cut.FindAll("[title='Cancelled: 1']").Should().ContainSingle("a closed PR counts as cancelled");
        cut.FindAll("[title='Succeeded: 2']").Should().ContainSingle("a merged PR counts as succeeded");
    }

    /// <summary>
    /// Runs the analysis gate returned (needs refinement, won't do) form their own Rejected series and
    /// are left out of the success rate: the gate did its job, the issue was not ready or needs no change.
    /// </summary>
    [Fact]
    public void OutcomeMix_RejectedRuns_ShownSeparately_AndLeftOutOfSuccessRate()
    {
        Returns(
            Run(PipelineStep.Completed, outcome: RunOutcome.Succeeded),
            Run(PipelineStep.Failed, outcome: RunOutcome.NeedsRefinement),
            Run(PipelineStep.Completed, outcome: RunOutcome.WontDo));

        var cut = Render<Insights>();

        StatValue(cut, "Success rate").Should().Be("100%",
            "only the succeeded run is decided; the two gate rejections are left out");
        cut.Find("[data-testid='insights-rejected']").TextContent.Trim().Should().Be("2");
        cut.FindAll("[title='Rejected: 2']").Should().ContainSingle("rejected runs get their own outcome-mix segment");
    }

    [Fact]
    public void OutcomeMix_SpansFullWidth_WhenCostCardIsHidden()
    {
        Returns(Run(PipelineStep.Completed, tokens: 0));

        var cut = Render<Insights>();

        cut.FindAll("h2").Select(h => h.TextContent.Trim()).Should().NotContain("Cost");
        cut.FindAll(".cockpit-two-col-asymmetric").Should().BeEmpty(
            "without the cost card a two-column grid leaves an empty right-hand column");
    }

    [Fact]
    public void OutcomeMix_SharesTheRow_WhenCostCardIsShown()
    {
        Returns(Run(PipelineStep.Completed, tokens: 1200));

        var cut = Render<Insights>();

        cut.FindAll(".cockpit-two-col-asymmetric").Should().ContainSingle();
    }

    [Theory]
    [InlineData("Kiro")]
    [InlineData("OpenCode")]
    [InlineData("Claude")]
    public void CostCard_WhenShown_ShouldNotNameAnAgentTool(string toolName)
    {
        Returns(Run(PipelineStep.Completed, tokens: 1200));

        var cut = Render<Insights>();

        var costCard = cut.FindAll(".cockpit-card").Single(c => c.QuerySelector("h2")?.TextContent.Trim() == "Cost");
        costCard.TextContent.Should().NotContain(toolName,
            "which agent tools report cost depends on the deployment; the card shows the share of runs with cost instead");
    }

    [Theory]
    [InlineData("168", "Last 7d", 7)]
    [InlineData("0", "All runs", 1)]
    public void TimeWindow_DailyWindows_UseDailyBucketsAndDateLabels(string windowValue, string windowLabel, int expectedBuckets)
    {
        // Pin StartedAtOffset to noon today UTC so the run is always in the current UTC day,
        // regardless of when the test runs (avoids midnight-boundary flakiness where -5 min
        // would place the run in the previous UTC day, producing 2 buckets for "All").
        var todayNoon = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddHours(12);
        Returns(Run(PipelineStep.Completed, startedAt: todayNoon), Run(PipelineStep.Failed, startedAt: todayNoon));
        var cut = Render<Insights>();

        cut.Find("select[aria-label='Time window']").Change(windowValue);

        cut.FindAll(".cockpit-stat-l").Select(l => l.TextContent.Trim())
            .Should().Contain($"Success rate · {windowLabel}");
        // One bar column per day; the runs are pinned to today noon, so "All" spans just today.
        var columns = cut.FindAll("[title$='run(s)']");
        columns.Should().HaveCount(expectedBuckets);
        // Month name is culture-dependent ("Sep", "Sept.", "Sep."), so only the shape is asserted.
        columns[columns.Count - 1].GetAttribute("title").Should().MatchRegex(@"^\D+ \d{1,2} UTC — 2 run\(s\)$");
    }

    [Fact]
    public void GateCard_SaysNoGateData_WhenNoRunHasGateOutcomes()
    {
        Returns(Run(PipelineStep.Completed));

        var cut = Render<Insights>();

        cut.Markup.Should().Contain("No gate data for runs in this window.");
    }

    [Fact]
    public void GateCard_SaysNoFailures_WhenGatesRanAndAllPassed()
    {
        Returns(
            Run(PipelineStep.Completed, [new GateOutcome("Build", true)]),
            Run(PipelineStep.Completed, [new GateOutcome("Build", true)]));

        var cut = Render<Insights>();

        cut.Markup.Should().Contain("No gate failures in 2 runs with gate data.");
    }

    // ── Issue #3077 — server-side since filter ─────────────────────────────

    /// <summary>
    /// For hourly windows (24h), Insights must pass a non-null <c>since</c> value to the API client
    /// equal to the window start (approximately UtcNow minus the window hours, truncated to the hour).
    /// This verifies the pre-filter moved server-side rather than remaining a client-side LINQ filter.
    /// </summary>
    [Fact]
    public void Load_PassesWindowStartAsSinceToApiClient()
    {
        DateTimeOffset? capturedSince = DateTimeOffset.MaxValue; // sentinel — must be overwritten
        _history
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>(
                (query, _) => capturedSince = query.Since)
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [Run(PipelineStep.Completed)], Page = 1, PageSize = 500, HasMore = false });

        var cut = Render<Insights>();
        // Default window is 24h — a since value must be passed.
        // TODO: [WARNING] If the component's default window is already 24h, Render<Insights>() fires
        // GetRunHistoryAsync during initial render and overwrites capturedSince before Change("24") runs.
        // The assertions below then validate whichever call happened last (initial render or the
        // select change), not specifically the Change("24") call. If the default window changes to
        // something other than 24h, the Change fires the only non-null-since call and the test is
        // precise — but that's a coincidence. Fix: capture all invocations in a List and assert that
        // at least one had the expected since value, or initialise with the "All" window so only the
        // Change("24") triggers a non-null since. (TestQualityReviewer review finding #3077.)
        cut.Find("select[aria-label='Time window']").Change("24");

        capturedSince.Should().NotBeNull("the 24h window must pass a non-null since to the API");
        capturedSince.Should().NotBe(DateTimeOffset.MaxValue, "since must have been set by the callback");
        // The since value should be approximately UtcNow.AddHours(-24) truncated to the hour.
        var expectedSince = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero)
            .AddHours(DateTimeOffset.UtcNow.UtcDateTime.Hour)
            .AddHours(-24);
        capturedSince!.Value.Should().BeCloseTo(expectedSince, TimeSpan.FromMinutes(1),
            "since must be the window start (UtcNow truncated to hour minus 24h)");
    }

    /// <summary>
    /// For the "All" window (windowHours=0), Insights must pass a bounded <c>since</c> value equal to
    /// todayUtc minus (MaxAllWindowBuckets - 1) days so the headline fetch and the chart buckets cover
    /// the same date range (issue #4403 fix).
    /// </summary>
    [Fact]
    public void Load_PassesWindowStartSinceForAllWindow()
    {
        DateTimeOffset? capturedSince = DateTimeOffset.MaxValue; // sentinel
        _history
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>(
                (query, _) => capturedSince = query.Since)
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [Run(PipelineStep.Completed)], Page = 1, PageSize = 500, HasMore = false });

        var cut = Render<Insights>();
        cut.Find("select[aria-label='Time window']").Change("0"); // "All" window

        capturedSince.Should().NotBeNull("the 'All' window must pass a bounded since to the API");
        // Both values are truncated to midnight UTC, so realistic clock drift between the component's
        // DateTimeOffset.UtcNow call and this assertion is milliseconds. A 5-minute tolerance absorbs
        // that jitter while still catching a 24-hour off-by-one (e.g., AddDays(-365) instead of
        // AddDays(-364)), which a 25-hour tolerance would silently accept.
        var expectedAllWindowStart = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero)
            .AddDays(-(InsightsBucketer.MaxAllWindowBuckets - 1));
        capturedSince!.Value.Should().BeCloseTo(expectedAllWindowStart, TimeSpan.FromMinutes(5),
            "the 'All' window since must equal todayUtc minus (MaxAllWindowBuckets - 1) days");
    }

    /// <summary>
    /// _isTruncated (the "results may be partial" subtitle note) must mirror <c>HasMore</c> exactly.
    /// When the server returns HasMore=true (there are more in-window runs), the note must appear.
    /// When HasMore=false, the note must not appear.
    /// </summary>
    [Fact]
    public void Load_IsTruncated_OnlyWhenHasMoreIsTrue()
    {
        // HasMore=true → "results may be partial" must be shown.
        _history
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [Run(PipelineStep.Completed)],
                Page = 1,
                PageSize = 500,
                HasMore = true
            });

        var cut = Render<Insights>();

        cut.Find("[data-testid='insights-total']").ParentElement!.TextContent
            .Should().Contain("results may be partial",
                "when HasMore=true the subtitle must include the truncation note");

        // HasMore=false → no truncation note.
        _history
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [Run(PipelineStep.Completed)],
                Page = 1,
                PageSize = 500,
                HasMore = false
            });

        cut.Find("select[aria-label='Time window']").Change("24"); // trigger a reload

        // TODO: [WARNING] The mock is re-configured (re-Setup above) and then Change("24") triggers
        // an async reload. In bUnit, async state updates may not be flushed synchronously before this
        // assertion runs. If the second GetRunHistoryAsync completes after the assertion, the component
        // may still show the HasMore=true markup from the first render, causing this assertion to pass
        // for the wrong reason (stale render). Use WaitForAssertion or WaitForState to make the
        // flush-dependency explicit and prevent the assertion from masking a real regression where
        // HasMore=false incorrectly keeps the truncation note visible.
        // (TestQualityReviewer review finding #3077.)
        cut.Find("[data-testid='insights-total']").ParentElement!.TextContent
            .Should().NotContain("results may be partial",
                "when HasMore=false the truncation note must not appear");
    }

    // ── Feedback cards ─────────────────────────────────────────────────────────

    [Fact]
    public void FeedbackCards_RankHarnessCategories()
    {
        var mcpFeedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback { Category = "mcp tool timeout" },
        };
        var missingFeedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback { Category = "missing file context" },
        };

        Returns(
            Run(PipelineStep.Completed, feedback: mcpFeedback),
            Run(PipelineStep.Completed, feedback: mcpFeedback),
            Run(PipelineStep.Completed, feedback: missingFeedback));

        var cut = Render<Insights>();

        // The first category element should be "mcp tool timeout" (2 runs)
        var firstCategory = cut.FindAll("[data-testid='insights-harness-feedback-category']").First();
        firstCategory.TextContent.Should().Contain("mcp tool timeout");
        firstCategory.TextContent.Should().Contain("2 runs");
    }

    [Fact]
    public void FeedbackCards_ShowEmptyText_WhenNoFeedback()
    {
        Returns(Run(PipelineStep.Completed));

        var cut = Render<Insights>();

        cut.FindAll("[data-testid='insights-harness-feedback-empty']").Should().ContainSingle();
        cut.FindAll("[data-testid='insights-issue-feedback-empty']").Should().ContainSingle();
    }

    [Fact]
    public async Task FeedbackCard_RunRow_OpensRunPage()
    {
        const string runId = "run-1";
        var harnessFeedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback { Category = "mcp tool timeout" },
        };

        _history.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items =
                [
                    new PipelineRunSummary
                    {
                        RunId = runId,
                        IssueIdentifier = "42",
                        IssueTitle = "Test issue",
                        FinalStep = PipelineStep.Completed,
                        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
                        InitiatedBy = "manual",
                        Feedback = harnessFeedback,
                    },
                ],
                Page = 1,
                PageSize = 500,
                HasMore = false,
            });

        var cut = Render<Insights>();

        var runRow = cut.Find("[data-testid='insights-harness-feedback-run']");
        await cut.InvokeAsync(() => runRow.Click());

        // bUnit's NavigationManager records navigations via its Uri property
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"runs/{runId}");
    }

    [Fact]
    public void BarChart_ShowsTallestBarLabel_WithMaxBucketCount()
    {
        // One completed run goes into one bucket. _maxBucket = 1, so the label reads "Tallest bar: 1 run(s)".
        Returns(Run(PipelineStep.Completed));

        var cut = Render<Insights>();

        cut.Markup.Should().Contain("Tallest bar: 1 run(s)",
            "the chart must display the tallest-bar run count so bar heights are interpretable");
    }

    [Fact]
    public void BarChart_BarsContainer_HasBaselineBorder()
    {
        // The bars container must carry a bottom border so empty/short bars have a visual baseline.
        Returns(Run(PipelineStep.Completed));

        var cut = Render<Insights>();

        cut.Markup.Should().Contain("border-bottom: 1px solid var(--hairline)",
            "the bars container must have a bottom border to anchor bar heights visually");
    }

    private static PipelineRunSummary RunWithCost(decimal cost, string billingMode, long tokens = 0) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "1",
        IssueTitle = "t",
        FinalStep = PipelineStep.Completed,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAtOffset = DateTimeOffset.UtcNow,
        InitiatedBy = "manual",
        TotalTokens = tokens,
        TotalCost = cost,
        PhaseBreakdown = new Dictionary<string, PhaseUsage>
        {
            ["implementation"] = new PhaseUsage(Tokens: 1000, Cost: cost)
            {
                BillingMode = billingMode,
            },
        },
    };

    [Fact]
    public void CostTotal_WithASubscriptionRun_IsMarkedAsEstimate()
    {
        Returns(RunWithCost(1.5m, AgentBillingModes.Subscription));

        var cut = Render<Insights>();

        var total = cut.Find("[data-testid='insights-total-cost']");
        total.TextContent.Trim().Should().Be("≈ $1.50");
        total.GetAttribute("title").Should().Be("Includes subscription runs priced at API rates: an estimate, not billed");
    }

    [Fact]
    public void CostTotal_WithOnlyApiBilledRuns_HasNoEstimateMark()
    {
        Returns(RunWithCost(1.5m, AgentBillingModes.Api));

        var cut = Render<Insights>();

        var total = cut.Find("[data-testid='insights-total-cost']");
        total.TextContent.Trim().Should().Be("$1.50");
        total.GetAttribute("title").Should().BeNull();
    }

    [Fact]
    public void CostTotal_WithMixedApiAndSubscriptionRuns_IsMarkedAsEstimate()
    {
        Returns(
            RunWithCost(2.5m, AgentBillingModes.Api),
            RunWithCost(1.5m, AgentBillingModes.Subscription));

        var cut = Render<Insights>();

        var total = cut.Find("[data-testid='insights-total-cost']");
        total.TextContent.Trim().Should().Be("≈ $4.00");
        total.GetAttribute("title").Should().Be("Includes subscription runs priced at API rates: an estimate, not billed");
    }

    [Fact]
    public void CostTotal_WithZeroCostSubscriptionRun_HasNoEstimateMark()
    {
        Returns(RunWithCost(0m, AgentBillingModes.Subscription, tokens: 1000));

        var cut = Render<Insights>();

        var total = cut.Find("[data-testid='insights-total-cost']");
        total.TextContent.Trim().Should().Be("—");
        total.GetAttribute("title").Should().BeNull();
    }

    [Fact]
    public void CostTotal_ReloadWithNoRuns_ResetsEstimateFlag()
    {
        _history.SetupSequence(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [RunWithCost(1.5m, AgentBillingModes.Subscription)],
                Page = 1,
                PageSize = 500,
                HasMore = false,
            })
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [],
                Page = 1,
                PageSize = 500,
                HasMore = false,
            });

        var cut = Render<Insights>();
        cut.Find("[data-testid='insights-total-cost']").TextContent.Trim().Should().Be("≈ $1.50");

        cut.Find("select[aria-label='Time window']").Change("24");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No completed runs yet."));

        typeof(Insights)
            .GetField("_totalCostHasEstimate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(cut.Instance)
            .Should().Be(false, "a reload resets the estimate flag before new data arrives");
    }

    [Fact]
    public void RoutesCard_ShowsOneRowPerRoute()
    {
        Returns(
            RouteRun("claude", "opus"),
            RouteRun("claude", "opus"),
            RouteRun("kiro", "sonnet"));

        var cut = Render<Insights>();

        cut.FindAll("[data-testid='insights-routes']").Should().ContainSingle(
            "the Routes card renders when the window has runs");

        var rows = cut.FindAll("[data-testid='insights-route-row']");
        rows.Should().HaveCount(2, "two runs share one route and the third is on another");

        foreach (var row in rows)
            row.ClassList.Should().Contain("insights-route-low-sample", "each route has fewer than 10 runs");
    }

    [Fact]
    public void RoutesCard_NamesTheReworkGroup()
    {
        Returns(RouteRun("claude", "opus", runType: PipelineRunType.Rework));

        var cut = Render<Insights>();

        cut.Find("[data-testid='insights-routes']").TextContent.Should().Contain("Rework · 1 run");
    }

    [Fact]
    public void RoutesCard_NamesTheEpicReviewGroup()
    {
        Returns(RouteRun("claude", "opus", runType: PipelineRunType.EpicReview));

        var cut = Render<Insights>();

        cut.Find("[data-testid='insights-routes']").TextContent.Should().Contain("Epic review · 1 run");
    }

    // ── Issue #4986: both durations come from UiFormatters.FormatElapsed ──────

    [Fact]
    public void CycleTimes_ShowTheAverageInTheTileAndTheMedianPerRoute()
    {
        // Average 4 minutes, median 2 minutes: the two cells cannot be swapped unnoticed.
        Returns(
            RouteRun("claude", "opus", TimeSpan.FromMinutes(1)),
            RouteRun("claude", "opus", TimeSpan.FromMinutes(2)),
            RouteRun("claude", "opus", TimeSpan.FromMinutes(9)));

        var cut = Render<Insights>();

        cut.Find("[data-testid='insights-avg-cycle']").TextContent.Trim().Should().Be("4m 0s");
        cut.Find("[data-testid='insights-route-row']").QuerySelectorAll("td")[4].TextContent.Trim()
            .Should().Be("2m 0s");
    }
}
