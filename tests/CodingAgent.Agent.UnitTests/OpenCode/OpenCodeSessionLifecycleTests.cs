using System.Net;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "8")]
public class OpenCodeSessionLifecycleTests
{
    private const string WorkspacePath = "/tmp/test-workspace";

    [Fact]
    public async Task EnsureSessionAsync_IsNoOp_MakesNoHttpCalls()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.EnsureSessionAsync(WorkspacePath, CancellationToken.None);

        ctx.Server.Requests.Should().BeEmpty();
        (await ctx.Provider.GetLatestSessionIdAsync(WorkspacePath, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetLatestSessionId_NoExecution_ReturnsNull()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        (await ctx.Provider.GetLatestSessionIdAsync(WorkspacePath, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task DisposeAsync_ClearsState_NoHttpCalls()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        var before = ctx.Server.Requests.Count;

        await ctx.Provider.DisposeAsync();

        (await ctx.Provider.GetLatestSessionIdAsync(Path.GetTempPath(), CancellationToken.None)).Should().BeNull();
        ctx.Server.Requests.Count.Should().Be(before);
    }

    [Fact]
    public async Task ExecuteAsync_ClosesItsEventStream()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test"), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        ctx.Server.OpenStreams.Should().Be(0, "the event reader is torn down when the call ends");
    }

    [Fact]
    public async Task EventStreamUnavailable_CallStillCompletes()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EventStreamAvailable = false;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test"), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        result.OutputLines.Should().Equal("ok");
    }

    [Fact]
    public async Task CallerCancellationWhileTheStreamWithholdsConnected_ClosesTheEventStream_AndDoesNotInterrupt()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.WithholdServerConnected = true;
        // Keep the connect timeout from ending the wait normally before the cancellation does.
        ctx.Provider.SseConnectWait = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource();

        var execution = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), cts.Token);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => execution).Should().ThrowAsync<OperationCanceledException>();
        ctx.Server.OpenStreams.Should().Be(0, "the event reader is torn down even when the call is cancelled before it connects");
        // The connect-window cancel is the one cancel that does not interrupt: no prompt was sent, so the
        // OperationCanceledException arm must not be repurposed to stop the session tree.
        ctx.Server.Requests.Should().NotContain(r => r.Method == HttpMethod.Post && r.Path == "/api/session/ses_1/interrupt");
    }

    [Fact]
    public async Task WaitRouteAnswersHttp500_AfterThePromptWasAccepted_ReturnsGeneralFailure_AndInterruptsTheSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Gate = new TaskCompletionSource() });
        ctx.Server.WaitFailure = HttpStatusCode.InternalServerError;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        ctx.Server.Session("ses_1").Prompts.Should().ContainSingle("the prompt was accepted before the wait failed");
        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().ContainSingle().Which.Should().StartWith("HTTP error: ");
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/session/ses_1/interrupt");
    }

    [Fact]
    public async Task WaitRouteThrowsNonHttpException_AfterThePromptWasAccepted_ReturnsGeneralFailure_AndInterruptsTheSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Gate = new TaskCompletionSource() });
        ctx.Server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/wait", StringComparison.Ordinal)
            ? throw new IOException("The connection was reset")
            : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        ctx.Server.Session("ses_1").Prompts.Should().ContainSingle("the prompt was accepted before the wait failed");
        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().ContainSingle().Which.Should().StartWith("Unexpected error: IOException");
        ctx.Server.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/session/ses_1/interrupt");
    }

    [Fact]
    public void SteeringAndMcpServers_ShareTheConfigFile_InTheParentOfEveryWorkspace()
    {
        // OpenCode v2 reads .opencode directories from a session's directory up to /, and no longer ~/.opencode for a
        // workspace outside the home directory.
        var provider = OpenCodeTestHelpers.CreateFake().Provider;

        provider.McpConfigPath.Should().Be("/app/workspaces/.opencode/opencode.json");
        $"{OpenCodeSteeringFiles.DefaultDirectory}/{OpenCodeSteeringFiles.ConfigFileName}".Should().Be(provider.McpConfigPath);
        CodingAgent.Pipeline.AgentDefaults.ChatWorkspacesRoot.Should().StartWith("/app/workspaces/");
        CodingAgent.Pipeline.AgentDefaults.ChatWorkspacePath.Should().StartWith("/app/workspaces/");
    }

    [Fact]
    public async Task SecondCall_DoesNotRetainFirstCallsState()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Reply = ["first"], Events = s => [FakeEvents.StepStarted(s, "msg_1"), FakeEvents.StepStarted(s, "msg_2")] });
        ctx.Server.EnqueueRun(new FakeRun { Reply = ["second"], Events = s => [FakeEvents.StepStarted(s, "msg_3")] });

        var first = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("first"), CancellationToken.None);
        var second = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("second"), CancellationToken.None);

        first.OutputLines.Should().Equal("first");
        first.UsageDetails!.Turns.Should().Be(2);
        second.OutputLines.Should().Equal("second");
        second.UsageDetails!.Turns.Should().Be(1);
    }

    // ── A resumed session still holds the earlier call's messages ───────

    /// <summary>Two calls in one session: the first replies "old verdict", the resumed second runs <paramref name="second"/>.</summary>
    private static async Task<(FakeContext Ctx, AgentResult Result, List<string> Lines)> ResumedCallAsync(FakeRun second)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Reply = ["old verdict"] });
        ctx.Server.EnqueueRun(second);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("first", useResume: true), CancellationToken.None);

        var lines = new List<string>();
        var result = await ctx.Provider.ExecuteAsync(
            OpenCodeTestHelpers.CreateRequest("second", useResume: true), CancellationToken.None, lines.Add);
        return (ctx, result, lines);
    }

    [Fact]
    public async Task ResumedCall_WithItsOwnMessages_ReturnsItsTextAndSuccess()
    {
        var (ctx, result, lines) = await ResumedCallAsync(new FakeRun { Reply = ["new verdict"] });

        result.ExitCode.Should().Be(ExitCodes.Success);
        result.OutputLines.Should().Equal("new verdict");
        lines.Should().Equal("new verdict");
        ctx.Server.Session("ses_1").Prompts.Should().HaveCount(2, "the second call resumed the first call's session");
    }

    [Fact]
    public async Task ResumedCall_WithoutAnAssistantMessageOfItsOwn_DoesNotReturnTheEarlierText()
    {
        var (ctx, result, lines) = await ResumedCallAsync(new FakeRun { OmitAssistantMessage = true });

        result.ExitCode.Should().Be(ExitCodes.Success);
        result.OutputLines.Should().Equal(string.Empty);
        lines.Should().BeEmpty("the earlier call's text is not shown again either");
        ctx.Server.Session("ses_1").Prompts.Should().HaveCount(2);
    }

    [Fact]
    public async Task ResumedCall_WithoutAnIdleMessageOfItsOwn_DoesNotReportTheEarlierOutcome()
    {
        const string unknownOutcome = "✖ OpenCode run outcome unknown: the session's messages could not be read";

        var (ctx, result, lines) = await ResumedCallAsync(new FakeRun { Reply = ["new text"], OmitIdleMessage = true });

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().Equal("new text", unknownOutcome);
        lines.Should().Equal("new text", unknownOutcome);
        ctx.Server.Session("ses_1").Prompts.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(0, "old verdict")] // stamped as the assistant message
    [InlineData(1, "")]            // stamped as the idle message: the assistant message is older
    public async Task ResumedCall_MessageStampedAtThePromptsTime_CountsAsTheCallsOwn(int messageIndex, string expectedText)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Reply = ["old verdict"] });
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);
        // The next prompt starts no run and is answered with the exact time of one of the session's messages.
        var created = ctx.Server.Session("ses_1").Messages[messageIndex]["time"]!["created"]!.GetValue<long>();
        ctx.Server.Intercept = request => request.RequestUri!.AbsolutePath == "/api/session/ses_1/prompt"
            ? FakeOpenCodeServer.Json(new { data = new { time = new { created } } })
            : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Success);
        result.OutputLines.Should().Equal(expectedText);
    }

    // ── The model switch of a resumed session ───────────────────────────

    private const string ModelSwitchPath = "/api/session/ses_1/model";

    /// <summary>A provider whose main session was created with the light model, so a resumed call has to switch it.</summary>
    private static async Task<FakeContext> SessionOnTheLightModelAsync()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: "anthropic/claude-sonnet-4-5", lightModel: "anthropic/claude-haiku-4-5");
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useLightTier: true), CancellationToken.None);
        return ctx;
    }

    [Theory]
    [InlineData(false, false)] // the server rejects the switch
    [InlineData(true, false)]  // the connection fails
    [InlineData(true, true)]   // the request times out; the caller did not cancel
    public async Task ResumedCall_ModelSwitchFails_StillCompletes_AndTheNextCallSwitchesAgain(bool throws, bool timesOut)
    {
        var ctx = await SessionOnTheLightModelAsync();
        Exception failure = timesOut ? new TaskCanceledException() : new HttpRequestException("The connection was reset");
        var failing = true;
        ctx.Server.Intercept = request =>
        {
            if (!failing || request.RequestUri!.AbsolutePath != ModelSwitchPath)
                return null;
            return throws ? throw failure : new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };
        var resume = OpenCodeTestHelpers.CreateRequest(useResume: true);

        var failed = await ctx.Provider.ExecuteAsync(resume, CancellationToken.None);
        failing = false;
        await ctx.Provider.ExecuteAsync(resume, CancellationToken.None); // switches
        await ctx.Provider.ExecuteAsync(resume, CancellationToken.None); // already on the model

        failed.ExitCode.Should().Be(ExitCodes.Success);
        ctx.Server.Requests.Count(r => r.Path == ModelSwitchPath)
            .Should().Be(2, "a failed switch is tried again and a successful one is remembered");
        ctx.Server.Session("ses_1").Model!["id"]!.GetValue<string>().Should().Be("claude-sonnet-4-5");
        ctx.Server.Session("ses_1").Prompts.Should().HaveCount(4, "the call whose switch failed sent its prompt too");
    }

    [Fact]
    public async Task CallerCancellationDuringTheModelSwitch_EndsTheCall_BeforeItOpensTheEventStream()
    {
        var ctx = await SessionOnTheLightModelAsync();
        using var cts = new CancellationTokenSource();
        ctx.Server.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath != ModelSwitchPath)
                return null;
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await FluentActions
            .Awaiting(() => ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        ctx.Server.Requests.Count(r => r.Path == "/api/event").Should().Be(1, "only the first call opened the stream");
        ctx.Server.Session("ses_1").Prompts.Should().ContainSingle("only the first call sent a prompt");
    }
}
