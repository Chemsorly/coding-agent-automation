using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// OpenCode v2 answers a prompt as soon as it is queued and runs subagents as background jobs in child sessions that
/// wake their parent when they finish. A call must not return while any of them can still edit the workspace, and its
/// reply is the parent's last answer, after the subagents' results came in.
/// </summary>
public class OpenCodeSubagentSettleTests
{
    private static FakeContext Fake(FakeRun run)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(run);
        return ctx;
    }

    [Fact]
    public async Task BackgroundSubagent_IsWaitedFor_AndTheReplyIsTheParentsAnswerAfterItsResult()
    {
        var ctx = Fake(new FakeRun
        {
            Reply = ["Launched a subagent; I will report when it is done."],
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Duration = TimeSpan.FromMilliseconds(300), Reply = ["three files"] },
                new FakeRun { Reply = ["Final summary: three files."] })
        });

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Success);
        result.OutputLines.Should().Equal("Final summary: three files.");
        ctx.Server.Session("ses_child").Running.Should().BeFalse();
        ctx.Server.Session("ses_child").Outcome.Should().Be("succeeded");
        ctx.Server.Session("ses_1").Running.Should().BeFalse("the parent's wake-up round finished too");
        ctx.Server.Session("ses_1").Idle.Should().BeGreaterThan(ctx.Server.Session("ses_child").Idle!.Value);
    }

    [Fact]
    public async Task ChildIdle_ParentNotYetWoken_TheRunningJobKeepsTheCallWaiting()
    {
        // Between the child's end and the parent's wake-up no session runs; only the job (completed after the wake-up
        // is queued) tells that more is coming.
        var ctx = Fake(new FakeRun
        {
            Reply = ["launched"],
            Subagent = new FakeSubagent("ses_child", new FakeRun(), new FakeRun { Reply = ["after the result"] })
            {
                WakeDelay = TimeSpan.FromMilliseconds(400)
            }
        });

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.OutputLines.Should().Equal("after the result");
    }

    [Fact]
    public async Task SubagentOfASubagent_IsWaitedFor_AsIsTheChildItWakes()
    {
        var ctx = Fake(new FakeRun
        {
            Reply = ["launched"],
            Subagent = new FakeSubagent("ses_child",
                new FakeRun
                {
                    Reply = ["child launched its own"],
                    Subagent = new FakeSubagent("ses_grandchild",
                        new FakeRun { Duration = TimeSpan.FromMilliseconds(300) },
                        new FakeRun { Duration = TimeSpan.FromMilliseconds(200), Reply = ["child done"] })
                },
                new FakeRun { Reply = ["parent done"] })
        });

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.OutputLines.Should().Equal("parent done");
        ctx.Server.Session("ses_grandchild").Running.Should().BeFalse();
        ctx.Server.Session("ses_child").Running.Should().BeFalse("the child's round after its own subagent's result is waited for");
    }

    [Fact]
    public async Task PromptThatStartsLate_IsWaitedFor_NotTakenAsDoneBecauseTheSessionWasIdle()
    {
        var ctx = Fake(new FakeRun { StartDelay = TimeSpan.FromMilliseconds(300), Reply = ["late but there"] });

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.OutputLines.Should().Equal("late but there");
    }

    [Fact]
    public async Task ItemStillInTheInbox_IsWaitedFor_AndTheInboxIsReadAgain()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        var inboxReads = 0;
        ctx.Server.Intercept = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/session/ses_1/inbox" && ++inboxReads == 1)
                return FakeOpenCodeServer.Json(new { data = new[] { new { id = "msg_queued" } } });
            // The wait that follows that read: the session takes the queued item up and runs again.
            if (path == "/api/experimental/session/ses_1/wait" && inboxReads == 1)
                ctx.Server.Session("ses_1").Start(new FakeRun { Reply = ["after the inbox item"] });
            return null;
        };

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Success);
        result.OutputLines.Should().Equal("after the inbox item");
        ctx.Server.Requests.Count(r => r.Path == "/api/session/ses_1/inbox")
            .Should().Be(2, "the call ends only after a read that found the inbox empty");
    }

    [Fact]
    public async Task WaitRouteMissing_FallsBackToPollingTheRunningSessions()
    {
        var ctx = Fake(new FakeRun { Duration = TimeSpan.FromMilliseconds(300), Reply = ["done"] });
        ctx.Server.WaitRouteMissing = true;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Success);
        result.OutputLines.Should().Equal("done");
        ctx.Server.Requests.Should().Contain(r => r.Path == "/api/session/active");
    }

    [Fact]
    public async Task ChildSessionsEvents_KeepTheStallClockRunning()
    {
        var ctx = Fake(new FakeRun
        {
            Subagent = new FakeSubagent("ses_child",
                new FakeRun
                {
                    Events = s => [FakeEvents.StepStarted(s, "msg_c1"), FakeEvents.StepStarted(s, "msg_c2"), FakeEvents.StepStarted(s, "msg_c3")],
                    EventGap = TimeSpan.FromMilliseconds(250)
                },
                new FakeRun())
        });
        var call = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Requests.Any(r => r.Path == "/api/experimental/session/ses_child/wait"));
        var whileParentIdle = ctx.Provider.GetHealthStatus().LastOutputTime!.Value;

        // Only the child sends events now; each one moves the clock while the parent is silent.
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Provider.GetHealthStatus().LastOutputTime > whileParentIdle);
        var result = await call;

        result.UsageDetails.Should().BeNull("the child's model calls are not the call's turns");
    }

    [Fact]
    public async Task Timeout_WhileASubagentRuns_CancelsItsJob_AndInterruptsTheSession()
    {
        var gate = new TaskCompletionSource();
        var ctx = Fake(new FakeRun
        {
            Subagent = new FakeSubagent("ses_child", new FakeRun { Gate = gate }, new FakeRun { Reply = ["never"] })
        });

        var result = await ctx.Provider.ExecuteAsync(
            OpenCodeTestHelpers.CreateRequest(timeout: TimeSpan.FromMilliseconds(600)), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Timeout);
        result.OutputLines.Should().Equal("Execution timed out");
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/experimental/job/ses_child/cancel");
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/session/ses_1/interrupt");
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Session("ses_child").Outcome is not null);
        ctx.Server.Session("ses_child").Outcome.Should().Be("interrupted", "the subagent must not go on editing the workspace");
    }
}
