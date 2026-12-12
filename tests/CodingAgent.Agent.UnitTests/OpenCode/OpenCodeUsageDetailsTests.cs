using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;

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
            InputTokens = 800, OutputTokens = 500, ReasoningTokens = 30, CacheReadTokens = 200, CacheWriteTokens = 10
        });
        first.Cost.Should().BeApproximately(0.00996m, 0.000001m);
        second.Usage.Should().BeEquivalentTo(new TokenUsage
        {
            InputTokens = 100, OutputTokens = 50, ReasoningTokens = 0, CacheReadTokens = 1000, CacheWriteTokens = 0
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
    public async Task SubagentUsage_StaysOnItsChildSession_AndIsNotCounted()
    {
        // OpenCode 2.5.1 adds usage only to the session that made the model call; counting the child sessions is a
        // follow-up. This pins today's behaviour.
        var result = await RunAsync(new FakeRun
        {
            Tokens = (100, 10, 0, 0, 0),
            Cost = 0.01,
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Tokens = (5000, 500, 0, 0, 0), Cost = 0.5 },
                new FakeRun { Tokens = (200, 20, 0, 0, 0), Cost = 0.02 })
        });

        result.Usage!.InputTokens.Should().Be(300, "the parent's two rounds");
        result.Cost.Should().BeApproximately(0.03m, 0.000001m);
    }
}
