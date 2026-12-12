using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;
using Moq;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Tests verifying that <see cref="OpenCodeAgentProvider.ExecuteAsync"/> populates
/// <see cref="AgentResult.UsageDetails"/> from the model calls (steps) of the call's session, and
/// <see cref="AgentResult.Usage"/> / <see cref="AgentResult.Cost"/> from the session's totals.
/// </summary>
public class OpenCodeUsageDetailsTests
{
    private static async Task<AgentResult> RunAsync(FakeRun run)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(run);
        return await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test prompt"), CancellationToken.None);
    }

    [Fact]
    public async Task ReportsTheCallSessionsModelCallsAsTurns()
    {
        var result = await RunAsync(new FakeRun
        {
            Events = s =>
            [
                FakeEvents.StepStarted(s, "msg_a"),         // call's session — counted
                FakeEvents.StepStarted(s, "msg_b"),         // call's session — counted
                FakeEvents.StepStarted("ses_other", "msg_c") // different session — ignored
            ]
        });

        result.UsageDetails.Should().NotBeNull();
        result.UsageDetails!.Turns.Should().Be(2);
        result.UsageDetails.BillingMode.Should().BeNull();
    }

    [Fact]
    public async Task RepeatedStepStartOfOneMessage_CountsItOnce()
    {
        var result = await RunAsync(new FakeRun
        {
            Events = s => [FakeEvents.StepStarted(s, "msg_a"), FakeEvents.StepStarted(s, "msg_a")]
        });

        result.UsageDetails!.Turns.Should().Be(1);
    }

    [Fact]
    public async Task ReportsThePeakStartAndEndContextOfTheModelCalls()
    {
        // Context of one call = input + cache read + cache write.
        var result = await RunAsync(new FakeRun
        {
            Events = s =>
            [
                FakeEvents.StepStarted(s, "msg_a"),
                FakeEvents.StepEnded(s, "msg_a", input: 1500, cacheRead: 30000),
                FakeEvents.StepStarted(s, "msg_b"),
                FakeEvents.StepEnded(s, "msg_b", input: 3000, cacheRead: 40000, cacheWrite: 10000),
                FakeEvents.StepStarted(s, "msg_c"),
                FakeEvents.StepEnded(s, "msg_c", input: 500, cacheRead: 8000),
            ]
        });

        result.UsageDetails!.PeakContextTokens.Should().Be(53000);
        result.UsageDetails.StartContextTokens.Should().Be(31500);
        result.UsageDetails.EndContextTokens.Should().Be(8500);
        result.UsageDetails.ContextWindowTokens.Should().BeNull();
    }

    [Fact]
    public async Task ModelCallsWithoutTokens_LeaveTheContextUnknown()
    {
        var result = await RunAsync(new FakeRun { Events = s => [FakeEvents.StepStarted(s, "msg_a")] });

        result.UsageDetails!.PeakContextTokens.Should().BeNull();
        result.UsageDetails.StartContextTokens.Should().BeNull();
        result.UsageDetails.EndContextTokens.Should().BeNull();
    }

    [Fact]
    public async Task NoModelCalls_LeaveUsageDetailsNull()
    {
        var result = await RunAsync(new FakeRun());

        result.UsageDetails.Should().BeNull();
    }

    [Fact]
    public async Task UsageAndCost_AreTheSessionsTotals_AsADeltaPerCall()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Tokens = (800, 500, 30, 200, 10), Cost = 0.00996 });
        ctx.Server.EnqueueRun(new FakeRun { Tokens = (100, 50, 0, 1000, 0), Cost = 0.001 });

        var first = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("one", useResume: true), CancellationToken.None);
        var second = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("two", useResume: true), CancellationToken.None);

        first.Usage.Should().BeEquivalentTo(new TokenUsage
        {
            InputTokens = 800,
            OutputTokens = 500,
            ReasoningTokens = 30,
            CacheReadTokens = 200,
            CacheWriteTokens = 10
        });
        first.Cost.Should().BeApproximately(0.00996m, 0.000001m);
        second.Usage.Should().BeEquivalentTo(new TokenUsage
        {
            InputTokens = 100,
            OutputTokens = 50,
            ReasoningTokens = 0,
            CacheReadTokens = 1000,
            CacheWriteTokens = 0
        }, "the second call of the resumed session reports only its own share");
        second.Cost.Should().BeApproximately(0.001m, 0.000001m);
    }

    [Fact]
    public async Task ZeroCost_IsUnknownPricing_NotFree()
    {
        var result = await RunAsync(new FakeRun { Tokens = (10, 10, 0, 0, 0), Cost = 0 });

        result.Usage!.InputTokens.Should().Be(10);
        result.Cost.Should().BeNull();
    }

    [Fact]
    public async Task SubagentUsage_IsCountedInTheCallsUsageAndCost()
    {
        var result = await RunAsync(new FakeRun
        {
            Tokens = (100, 10, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Tokens = (5000, 500, 0, 0, 0), Cost = 0.5 },
                new FakeRun { Tokens = (200, 20, 0, 0, 0), Cost = 0.02 })
        });

        result.Usage!.InputTokens.Should().Be(5300, "the parent's two rounds and the child's round");
        result.Usage.OutputTokens.Should().Be(530);
        result.Cost.Should().BeApproximately(0.53m, 0.000001m);
    }

    [Fact]
    public async Task NestedSubagentUsage_IsCounted()
    {
        var result = await RunAsync(new FakeRun
        {
            Tokens = (100, 0, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun
                {
                    Tokens = (1000, 0, 0, 0, 0),
                    Cost = 0.1,
                    Subagent = new FakeSubagent("ses_grandchild",
                        new FakeRun { Tokens = (10000, 0, 0, 0, 0), Cost = 1.0 },
                        new FakeRun())
                },
                new FakeRun())
        });

        result.Usage!.InputTokens.Should().Be(11100, "the parent, its child and the child's child");
        result.Cost.Should().BeApproximately(1.11m, 0.000001m);
    }

    [Fact]
    public async Task ResumedSession_CountsEachChildSessionOnce()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Tokens = (100, 0, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Tokens = (5000, 0, 0, 0, 0), Cost = 0.5 },
                new FakeRun())
        });
        ctx.Server.EnqueueRun(new FakeRun { Tokens = (50, 0, 0, 0, 0), Cost = 0.005 });

        var first = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("one", useResume: true), CancellationToken.None);
        var second = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("two", useResume: true), CancellationToken.None);

        first.Usage!.InputTokens.Should().Be(5100);
        first.Cost.Should().BeApproximately(0.51m, 0.000001m);
        second.Usage!.InputTokens.Should().Be(50, "the child is listed again but its delta is 0");
        second.Cost.Should().BeApproximately(0.005m, 0.000001m);
    }

    [Fact]
    public async Task ChildSessionUsage_IsLoggedWithChildCount_AndChildCost()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Tokens = (100, 10, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Tokens = (5000, 500, 0, 0, 0), Cost = 0.5 },
                new FakeRun { Tokens = (200, 20, 0, 0, 0), Cost = 0.02 })
        });

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test prompt"), CancellationToken.None);

        ctx.LoggerMock.Verify(l => l.Information(
            It.Is<string>(t => t.Contains("child sessions={ChildSessions}, child_cost=${ChildCost:F4}")),
            It.Is<object[]>(a => a.Length == 10 && (int)a[8] == 1 && Math.Abs((double)a[9] - 0.5) < 1e-9)),
            Times.Once);
    }

    [Fact]
    public async Task ChildSessionListingFailure_KeepsTheCallsOwnUsage()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Tokens = (100, 0, 0, 0, 0), Cost = 0.01 });
        ctx.Server.Intercept = request =>
            request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath == "/api/session"
                && request.RequestUri.Query.Contains("parentID=", StringComparison.Ordinal)
                ? throw new HttpRequestException("listing failed")
                : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test prompt"), CancellationToken.None);

        ctx.Server.Requests.Should().Contain(
            r => r.Method == HttpMethod.Get && r.Path == "/api/session"
                && r.RequestUri!.Query.Contains("parentID=", StringComparison.Ordinal),
            "the listing must have been attempted for this test to exercise the failure path");
        result.ExitCode.Should().Be(ExitCodes.Success);
        result.Usage!.InputTokens.Should().Be(100, "a failed listing must not lose the call's own usage");
        result.Cost.Should().BeApproximately(0.01m, 0.000001m);
    }

    [Fact]
    public async Task ChildSessionReadFailure_KeepsTheUsageReadSoFar()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Tokens = (100, 10, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Tokens = (5000, 500, 0, 0, 0), Cost = 0.5 },
                new FakeRun())
        });
        ctx.Server.Intercept = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/session/ses_child"
                ? throw new HttpRequestException("read failed")
                : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test prompt"), CancellationToken.None);

        ctx.Server.Requests.Should().Contain(
            r => r.Method == HttpMethod.Get && r.Path == "/api/session/ses_child",
            "the child's usage must have been read for this test to exercise the failure path");
        result.Usage!.InputTokens.Should().Be(100, "the parent's usage read before the child's read failed is kept");
        result.Cost.Should().BeApproximately(0.01m, 0.000001m);
    }

    [Fact]
    public async Task UnreadableChildSession_IsNotCountedAsAChild()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Tokens = (100, 0, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Tokens = (5000, 0, 0, 0, 0), Cost = 0.5 },
                new FakeRun())
        });
        ctx.Server.Intercept = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/session/ses_child"
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test prompt"), CancellationToken.None);

        result.Usage!.InputTokens.Should().Be(100, "a child whose usage cannot be read is not counted");
        result.Cost.Should().BeApproximately(0.01m, 0.000001m);
        ctx.LoggerMock.Verify(l => l.Information(
            It.Is<string>(t => t.Contains("child sessions={ChildSessions}, child_cost=${ChildCost:F4}")),
            It.Is<object[]>(a => a.Length == 10 && (int)a[8] == 0 && Math.Abs((double)a[9]) < 1e-9)),
            Times.Once);
    }
}
