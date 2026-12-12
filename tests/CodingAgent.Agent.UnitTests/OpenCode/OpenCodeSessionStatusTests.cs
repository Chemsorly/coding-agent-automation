using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// The status the provider reports to the stall monitor (<see cref="CodingAgent.Pipeline.Models.AgentHealthStatus"/>):
/// <c>SessionStatus</c>/<c>SessionStatusMessage</c> from the call session's execution and retry events, and
/// <c>AllSessionsSummary</c> from the server's running sessions and the call's background jobs.
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
public class OpenCodeSessionStatusTests
{
    private static JsonElement Running() => JsonDocument.Parse("""{"type":"running"}""").RootElement;

    // ── BuildSessionStatusSummary ─────────────────────────────────────────

    [Fact]
    public void Summary_NothingRuns_IsNull()
    {
        OpenCodeAgentProvider.BuildSessionStatusSummary(new Dictionary<string, JsonElement>(), []).Should().BeNull();
        OpenCodeAgentProvider.BuildSessionStatusSummary(null, null).Should().BeNull();
    }

    [Fact]
    public void Summary_RunningSessionsAndJobs_NamesTheJobs()
    {
        var active = new Dictionary<string, JsonElement> { ["ses_1"] = Running(), ["ses_2"] = Running() };
        JobInfo[] jobs =
        [
            new() { Kind = "subagent", Title = "Map auth flow", Status = "running" },
            new() { Kind = "shell", Title = "npm test", Status = "running" },
        ];

        OpenCodeAgentProvider.BuildSessionStatusSummary(active, jobs)
            .Should().Be("2 running, background jobs: subagent \"Map auth flow\", shell \"npm test\"");
    }

    [Fact]
    public void Summary_ManyJobs_ListsThreeAndCountsTheRest()
    {
        var jobs = Enumerable.Range(1, 5).Select(i => new JobInfo { Kind = "subagent", Title = $"t{i}" }).ToList();

        OpenCodeAgentProvider.BuildSessionStatusSummary(null, jobs)
            .Should().Be("background jobs: subagent \"t1\", subagent \"t2\", subagent \"t3\" (+2 more)");
    }

    [Fact]
    public void Summary_JobWithoutTitle_ShowsItsKind()
    {
        OpenCodeAgentProvider.BuildSessionStatusSummary(null, [new JobInfo { Kind = "shell" }]).Should().Be("background jobs: shell");
    }

    // ── TryRefreshAllSessionStatusSummaryAsync ────────────────────────────

    [Fact]
    public async Task Refresh_ReadsTheRunningSessionsAndTheCallsJobs()
    {
        var gate = new TaskCompletionSource();
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Duration = TimeSpan.Zero,
            Subagent = new FakeSubagent("ses_child", new FakeRun { Gate = gate }, new FakeRun(), "Map auth flow")
        });
        var call = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        // The provider waits for the subagent once the parent is idle.
        await WaitUntilAsync(() => ctx.Server.Requests.Any(r => r.Path == "/api/experimental/session/ses_child/wait"));

        await ctx.Provider.TryRefreshAllSessionStatusSummaryAsyncForTest(CancellationToken.None, "ses_1");

        ctx.Provider.AllSessionsSummaryForTest.Should().Be("1 running, background jobs: subagent \"Map auth flow\"");
        gate.SetResult();
        await call;
    }

    [Fact]
    public async Task Refresh_RouteFails_DoesNotThrow()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.Intercept = _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);

        await ctx.Provider.TryRefreshAllSessionStatusSummaryAsyncForTest(CancellationToken.None, "ses_1");

        ctx.Provider.AllSessionsSummaryForTest.Should().BeNull();
    }

    // ── PollAllSessionStatusesAsync ───────────────────────────────────────

    [Fact]
    public async Task Poll_CancelledImmediately_ExitsCleanly_WithoutACall()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await ctx.Provider.PollAllSessionStatusesAsyncForTest(cts.Token, TimeSpan.FromMilliseconds(10));

        ctx.Server.Requests.Should().BeEmpty("a pre-cancelled token must exit before the first poll cycle");
    }

    [Fact]
    public async Task Poll_RunsAtLeastOneCycle_BeforeCancellation()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Provider.StatusPollInterval = TimeSpan.FromMilliseconds(20);
        using var cts = new CancellationTokenSource();

        var poll = ctx.Provider.PollAllSessionStatusesAsyncForTest(cts.Token, TimeSpan.FromMilliseconds(10));
        await WaitUntilAsync(() => ctx.Server.Requests.Count(r => r.Path == "/api/session/active") >= 2);
        await cts.CancelAsync();
        await poll;

        ctx.Server.Requests.Count(r => r.Path == "/api/session/active").Should().BeGreaterThanOrEqualTo(2);
    }

    // ── Execution and retry events ────────────────────────────────────────

    [Fact]
    public async Task RetryScheduled_IsShownLive_AndReportedAsRetryStatus()
    {
        var gate = new TaskCompletionSource();
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Gate = gate,
            Events = s => [FakeEvents.RetryScheduled(s, 2, "provider.rate-limit", 429, "Rate limit reached")]
        });
        var lines = new List<string>();
        var call = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None, line => { lock (lines) lines.Add(line); });

        await WaitUntilAsync(() => ctx.Provider.GetHealthStatus().SessionStatus == "retry");
        var health = ctx.Provider.GetHealthStatus();
        gate.SetResult();
        await call;

        health.SessionStatusMessage.Should().Be("attempt 2: provider.rate-limit 429: Rate limit reached");
        lines.Should().Contain("[session.retry] attempt 2: provider.rate-limit 429: Rate limit reached");
        ctx.Provider.GetHealthStatus().SessionStatus.Should().Be("idle", "the run's end clears the retry");
        ctx.Provider.GetHealthStatus().SessionStatusMessage.Should().BeNull();
    }

    [Fact]
    public async Task ExecutionStarted_IsReportedAsBusy()
    {
        var gate = new TaskCompletionSource();
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Gate = gate });

        var call = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        await WaitUntilAsync(() => ctx.Provider.GetHealthStatus().SessionStatus == "busy");
        ctx.Provider.GetHealthStatus().IsExecuting.Should().BeTrue();
        gate.SetResult();
        await call;

        ctx.Provider.GetHealthStatus().IsExecuting.Should().BeFalse();
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }
}
