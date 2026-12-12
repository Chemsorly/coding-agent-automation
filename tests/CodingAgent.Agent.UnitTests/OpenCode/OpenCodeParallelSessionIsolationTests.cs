using AwesomeAssertions;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Parallel isolated calls (review agents) on one provider each get their own session, and each reads only its own
/// session's events and reply, although every call sees every event of the server.
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "parallel-isolation")]
public class OpenCodeParallelSessionIsolationTests
{
    [Fact]
    public async Task ParallelCalls_EachGetsItsOwnSession_AndItsOwnReplyAndTurns()
    {
        const int parallelCount = 5;
        var ctx = OpenCodeTestHelpers.CreateFake();
        for (var i = 0; i < parallelCount; i++)
        {
            var reply = $"reply {i}";
            ctx.Server.EnqueueRun(new FakeRun
            {
                Reply = [reply],
                Duration = TimeSpan.FromMilliseconds(100 + 40 * i),
                Events = s => [FakeEvents.StepStarted(s, $"msg_{s}")]
            });
        }

        var results = await Task.WhenAll(Enumerable.Range(0, parallelCount)
            .Select(i => ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest($"review prompt {i}"), CancellationToken.None)));

        results.Should().AllSatisfy(r => r.ExitCode.Should().Be(ExitCodes.Success));
        results.Select(r => r.OutputLines.Single()).Should().OnlyHaveUniqueItems().And.HaveCount(parallelCount);
        results.Should().AllSatisfy(r => r.UsageDetails!.Turns.Should().Be(1, "another call's model calls are not this call's"));
        var prompted = ctx.Server.Requests.Where(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal)).Select(r => r.Path).ToList();
        prompted.Should().HaveCount(parallelCount).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ParallelCalls_UsageIsReadPerSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Tokens = (100, 1, 0, 0, 0), Duration = TimeSpan.FromMilliseconds(200) });
        ctx.Server.EnqueueRun(new FakeRun { Tokens = (100, 1, 0, 0, 0), Duration = TimeSpan.FromMilliseconds(50) });

        var results = await Task.WhenAll(
            ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("a"), CancellationToken.None),
            ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("b"), CancellationToken.None));

        results.Should().AllSatisfy(r => r.Usage!.InputTokens.Should().Be(100));
    }
}
