using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// A cancellation the caller asked for propagates; one that comes from elsewhere (an HTTP layer giving up) is a failed
/// call. Either way the session and its subagents are stopped: the server keeps running them after the client gives up,
/// and they would go on editing the workspace while the pipeline moves on.
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
public class OpenCodeCancellationDiscriminationTests
{
    [Fact]
    public async Task InternalCancellation_ReturnsErrorResult_NotRethrow_AndStopsTheSession()
    {
        using var internalCts = new CancellationTokenSource();
        await internalCts.CancelAsync();
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/prompt", StringComparison.Ordinal)
            ? throw new OperationCanceledException("internal cancellation", internalCts.Token)
            : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(timeout: TimeSpan.FromSeconds(30)), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().ContainMatch("Operation cancelled unexpectedly*");
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/session/ses_1/interrupt");
    }

    [Fact]
    public async Task CallerCancellation_Rethrows_AndStopsTheSessionAndItsSubagents()
    {
        var gate = new TaskCompletionSource();
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Subagent = new FakeSubagent("ses_child", new FakeRun { Gate = gate }, new FakeRun())
        });
        using var callerCts = new CancellationTokenSource();

        var execution = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), callerCts.Token);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Requests.Any(r => r.Path == "/api/experimental/session/ses_child/wait"));
        await callerCts.CancelAsync();

        await FluentActions.Awaiting(() => execution).Should().ThrowAsync<OperationCanceledException>();
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/session/ses_1/interrupt");
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/experimental/job/ses_child/cancel");
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Session("ses_child").Outcome is not null);
        ctx.Server.Session("ses_child").Outcome.Should().Be("interrupted");
    }

    [Fact]
    public async Task CallerCancellation_WhileTheSessionRuns_InterruptsIt()
    {
        var gate = new TaskCompletionSource();
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Gate = gate });
        using var callerCts = new CancellationTokenSource();

        var execution = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), callerCts.Token);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Requests.Any(r => r.Path == "/api/experimental/session/ses_1/wait"));
        await callerCts.CancelAsync();

        await FluentActions.Awaiting(() => execution).Should().ThrowAsync<OperationCanceledException>();
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Session("ses_1").Outcome is not null);
        ctx.Server.Session("ses_1").Outcome.Should().Be("interrupted");
    }
}
