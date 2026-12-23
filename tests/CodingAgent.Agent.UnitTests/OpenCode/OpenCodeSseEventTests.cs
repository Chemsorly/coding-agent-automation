using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// The provider against OpenCode 2.5.1's event stream (<c>GET /api/event</c> frames <c>{"type": ..., "data": {...}}</c>)
/// and the reply it reads from the session's messages once the run has settled.
/// </summary>
public class OpenCodeSseEventTests
{
    private const string Session = "ses_1"; // the fake's first session

    private static FakeContext Fake(params FakeRun[] runs)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        foreach (var run in runs)
            ctx.Server.EnqueueRun(run);
        return ctx;
    }

    private static async Task<(AgentResult Result, List<string> Lines)> RunAsync(FakeContext ctx, AgentRequest? request = null)
    {
        var lines = new List<string>();
        var result = await ctx.Provider.ExecuteAsync(request ?? OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None, lines.Add);
        return (result, lines);
    }

    // ── Output ───────────────────────────────────────────────────────────

    [Fact]
    public async Task CompletedAssistantText_IsEmittedOnce_ButNotItsDeltas()
    {
        var ctx = Fake(new FakeRun
        {
            AssistantMessageId = "msg_a",
            Reply = ["first line\nsecond line"],
            Events = s =>
            [
                FakeEvents.StepStarted(s, "msg_a"),
                FakeEvents.TextDelta(s, "msg_a", "first"),
                FakeEvents.TextEnded(s, "msg_a", "first line\nsecond line"),
                FakeEvents.TextEnded(s, "msg_a", "first line\nsecond line"), // repeated
            ]
        });

        var (result, lines) = await RunAsync(ctx);

        result.ExitCode.Should().Be(ExitCodes.Success);
        lines.Should().Equal("first line", "second line");
        result.OutputLines.Should().Equal("first line", "second line");
    }

    [Fact]
    public async Task SessionCreated_OfAnotherCallsSubagent_IsNotRecordedInThisCallsTree()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        var state = new SseCallState();
        state.SetRoot(Session);
        using var cts = new CancellationTokenSource();
        var sse = ctx.Provider.ConnectAndProcessSseAsync(Session, null, cts.Token, state);

        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);
        ctx.Server.Emit("session.created", new { sessionID = "ses_foreign", parentID = "ses_other", location = new { directory = "/ws" } });
        ctx.Server.Emit("session.created", new { sessionID = "ses_child", parentID = Session, location = new { directory = "/ws" } });
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => state.ChildSessionIds.ContainsKey("ses_child"));

        cts.Cancel();
        await sse;

        state.ChildSessionIds.Keys.Should().Equal("ses_child");
    }

    [Fact]
    public async Task EventsOfOtherSessions_AreIgnored()
    {
        var ctx = Fake(new FakeRun
        {
            Events = _ =>
            [
                FakeEvents.StepStarted("ses_other", "msg_x"),
                FakeEvents.TextEnded("ses_other", "msg_x", "not ours"),
                .. FakeEvents.Tool("ses_other", "c9", "shell", new { command = "rm -rf /" }),
            ]
        });

        var (result, lines) = await RunAsync(ctx);

        lines.Should().BeEmpty();
        result.UsageDetails.Should().BeNull("no model call of the call's session was seen");
    }

    [Fact]
    public async Task TextTheStreamShowed_IsNotShownAgainFromTheReply()
    {
        var ctx = Fake(new FakeRun
        {
            AssistantMessageId = "msg_a",
            Reply = ["streamed", "final"],
            Events = s => [FakeEvents.TextEnded(s, "msg_a", "streamed", ordinal: 0)]
        });

        var (result, lines) = await RunAsync(ctx);

        result.ExitCode.Should().Be(ExitCodes.Success);
        lines.Should().Equal("streamed", "final");
        result.OutputLines.Should().Equal("streamed", "final");
    }

    [Fact]
    public async Task ToolCall_IsAnnouncedOncePerCall_WithItsArguments_AndItsErrorShown()
    {
        var ctx = Fake(new FakeRun
        {
            Events = s =>
            [
                .. FakeEvents.Tool(s, "c1", "shell", new { command = "dotnet test", workdir = "/ws" }),
                FakeEvents.ToolSucceeded(s, "c1"), // a late repeat
                .. FakeEvents.Tool(s, "c2", "edit", new { path = "a.cs" }, error: "file not found"),
            ]
        });

        var (_, lines) = await RunAsync(ctx);

        lines.Should().Equal("▶ shell: command=dotnet test, workdir=/ws", "▶ edit: path=a.cs", "✖ edit: file not found");
    }

    [Fact]
    public async Task ToolCall_WithoutArguments_ShowsNameOnly()
    {
        var ctx = Fake(new FakeRun { Events = s => FakeEvents.Tool(s, "c1", "github_issue_read", new { }) });

        var (_, lines) = await RunAsync(ctx);

        lines.Should().Equal("▶ github_issue_read");
    }

    [Fact]
    public async Task MalformedEventLines_AreSkipped()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun
        {
            Events = s =>
            {
                ctx.Server.EmitRaw("data: {not json\n\n: heartbeat\n\n");
                return FakeEvents.Tool(s, "c1", "shell", new { command = "ls" });
            }
        });

        var (_, lines) = await RunAsync(ctx);

        lines.Should().Equal("▶ shell: command=ls");
    }

    // ── Requests the agent cannot wait for ──────────────────────────────

    [Fact]
    public async Task PermissionAsked_IsAnsweredAlways_EvenFromASubagentsChildSession()
    {
        var ctx = Fake(new FakeRun { Events = _ => [FakeEvents.PermissionAsked("ses_child", "per_1")] });

        await RunAsync(ctx);

        var reply = ctx.Server.Requests.Should().ContainSingle(r => r.Path == "/api/session/ses_child/permission/per_1/reply").Which;
        reply.Method.Should().Be(HttpMethod.Post);
        JsonDocument.Parse(reply.Body!).RootElement.GetProperty("decision").GetString().Should().Be("always");
    }

    [Fact]
    public async Task Question_IsCancelled_WithAReasonTheAgentReads_SinceNoOneCanAnswerIt()
    {
        var ctx = Fake(new FakeRun { Events = s => [FakeEvents.FormCreated(s, "frm_1")] });

        await RunAsync(ctx);

        var cancel = ctx.Server.Requests.Should().ContainSingle(r => r.Path == "/api/session/ses_1/form/frm_1").Which;
        cancel.Method.Should().Be(HttpMethod.Delete);
        Uri.UnescapeDataString(cancel.RequestUri!.Query).Should().Contain("message=No one can answer questions");
    }

    // ── Outcome ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("provider.rate-limit", 429, AgentErrorCategory.ProviderRateLimit)]
    [InlineData("provider.overloaded", 529, AgentErrorCategory.ProviderOverload)]
    [InlineData("provider.error", 503, AgentErrorCategory.ProviderOverload)]
    [InlineData("provider.auth", 401, AgentErrorCategory.PermanentAuthFailure)]
    [InlineData("unknown", 418, AgentErrorCategory.None)]
    public async Task RunThatFailed_IsAFailure_Classified(string type, int status, AgentErrorCategory expected)
    {
        var ctx = Fake(new FakeRun { Error = FakeEvents.Error(type, "it failed", status) });

        var (result, lines) = await RunAsync(ctx);

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.ErrorCategory.Should().Be(expected);
        result.OutputLines.Should().Contain($"✖ OpenCode {type}: it failed");
        lines.Should().Contain($"✖ OpenCode {type}: it failed", "the reason is shown live too");
    }

    [Fact]
    public async Task RunThatSomeoneElseInterrupted_IsAFailure()
    {
        var gate = new TaskCompletionSource();
        var ctx = Fake(new FakeRun { Gate = gate });
        ctx.Server.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/wait", StringComparison.Ordinal) && ctx.Server.Session("ses_1").Interrupts == 0)
                ctx.Server.Session("ses_1").Interrupt(); // e.g. a server shutdown, not the provider
            return null;
        };

        var (result, _) = await RunAsync(ctx);

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().Contain("✖ OpenCode run was interrupted");
    }

    [Fact]
    public async Task HttpErrorFromThePromptRequest_IsShownLive()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.PromptFailure = (HttpStatusCode.InternalServerError, """{"_tag":"UnknownError","message":"Unexpected server error."}""");

        var (result, lines) = await RunAsync(ctx);

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        lines.Should().ContainSingle().Which.Should().StartWith("HTTP 500: ").And.Contain("Unexpected server error");
    }

    [Theory]
    [InlineData("anthropic/claude-sonnet-4-5", "anthropic", "claude-sonnet-4-5")]
    [InlineData("openrouter/x-ai/grok-4", "openrouter", "x-ai/grok-4")]
    [InlineData("openrouter/qwen/qwen3-coder:free", "openrouter", "qwen/qwen3-coder:free")] // spec 058 req 7.1
    public async Task ConfiguredModel_IsSentAsAModelRef(string model, string providerId, string modelId)
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model);

        await RunAsync(ctx);

        var body = OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/api/session");
        body.GetProperty("model").GetProperty("providerID").GetString().Should().Be(providerId);
        body.GetProperty("model").GetProperty("id").GetString().Should().Be(modelId);
    }

    // Spec 058 req 7.1, DD12: an OpenRouter id with ':' stays one model id in the JSON body.
    [Fact]
    public void ModelRef_OpenRouterIdWithColon_KeepsTheColonInTheModelId_Spec058Req7_1()
    {
        var reference = OpenCodeModelRef.Parse("openrouter/qwen/qwen3-coder:free");

        reference!.ProviderId.Should().Be("openrouter");
        reference.Id.Should().Be("qwen/qwen3-coder:free");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auto")]
    [InlineData("no-provider-prefix")]
    public void ModelRef_WithoutAProvider_LeavesTheModelToTheServer(string? model)
    {
        OpenCodeModelRef.Parse(model).Should().BeNull();
    }

    [Fact]
    public async Task IsolatedCallAfterTheMainSession_DoesNotBecomeWhatUseResumeContinues()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("analysis", useResume: true), CancellationToken.None);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("review", useResume: false), CancellationToken.None);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("codegen", useResume: true), CancellationToken.None);

        ctx.Server.Requests.Where(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal)).Select(r => r.Path)
            .Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_2/prompt", "/api/session/ses_1/prompt");
    }

    [Fact]
    public async Task ResumedCall_ReadsOnlyThisCallsReply_NotAnEarlierOne()
    {
        var ctx = Fake(new FakeRun { Reply = ["first answer"] }, new FakeRun { Error = FakeEvents.Error("provider.auth", "bad key", 401) });

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("one", useResume: true), CancellationToken.None);
        var second = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("two", useResume: true), CancellationToken.None);

        second.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        second.OutputLines.Should().NotContain("first answer", "the failed run wrote no reply of its own");
    }

    [Fact]
    public async Task EventStream_ClosedByServer_IsReopened_AndAnswersLaterPermission()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        var state = new SseCallState();
        state.SetRoot(Session);
        using var cts = new CancellationTokenSource();
        var sse = ctx.Provider.ConnectAndProcessSseAsync(Session, null, cts.Token, state);

        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);
        ctx.Server.CloseStreams();
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Requests.Count(r => r.Path == "/api/event") == 2);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);

        var (type, data) = FakeEvents.PermissionAsked(Session, "per_1");
        ctx.Server.Emit(type, data);
        await OpenCodeSessionStatusTests.WaitUntilAsync(
            () => ctx.Server.Requests.Any(r => r.Path == $"/api/session/{Session}/permission/per_1/reply"));

        cts.Cancel();
        await sse;

        ctx.Server.Requests.Where(r => r.Path == "/api/event").Should().HaveCount(2, "the stream is opened again once");
        ctx.Server.Requests.Should().ContainSingle(r => r.Path == $"/api/session/{Session}/permission/per_1/reply");
    }

    [Fact]
    public async Task EventStream_ReconnectAttempts_AreCappedAtMaxSseReconnects()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        using var cts = new CancellationTokenSource();
        var sse = ctx.Provider.ConnectAndProcessSseAsync(Session, null, cts.Token);

        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);
        for (var reconnect = 0; reconnect <= OpenCodeAgentProvider.MaxSseReconnects; reconnect++)
        {
            ctx.Server.CloseStreams();
            if (reconnect < OpenCodeAgentProvider.MaxSseReconnects)
            {
                await OpenCodeSessionStatusTests.WaitUntilAsync(
                    () => ctx.Server.Requests.Count(r => r.Path == "/api/event") == reconnect + 2);
                await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);
            }
        }

        await sse.WaitAsync(TimeSpan.FromSeconds(5));

        ctx.Server.Requests.Where(r => r.Path == "/api/event").Should()
            .HaveCount(1 + OpenCodeAgentProvider.MaxSseReconnects);
    }

    [Fact]
    public async Task EventStream_FailsMidStream_IsReopened_AndAnswersLaterPermission()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        var state = new SseCallState();
        state.SetRoot(Session);
        var intercepted = 0;
        ctx.Server.Intercept = request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/event" || Interlocked.Exchange(ref intercepted, 1) != 0)
                return null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ThrowingStream()) };
        };
        using var cts = new CancellationTokenSource();
        var sse = ctx.Provider.ConnectAndProcessSseAsync(Session, null, cts.Token, state);

        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Requests.Count(r => r.Path == "/api/event") == 2);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.OpenStreams == 1);

        var (type, data) = FakeEvents.PermissionAsked(Session, "per_1");
        ctx.Server.Emit(type, data);
        await OpenCodeSessionStatusTests.WaitUntilAsync(
            () => ctx.Server.Requests.Any(r => r.Path == $"/api/session/{Session}/permission/per_1/reply"));

        cts.Cancel();
        await sse;

        ctx.Server.Requests.Where(r => r.Path == "/api/event").Should().HaveCount(2, "the stream is opened again once");
        ctx.Server.Requests.Should().ContainSingle(r => r.Path == $"/api/session/{Session}/permission/per_1/reply");
    }

    [Fact]
    public async Task EventStream_Unavailable_IsNotRetried()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EventStreamAvailable = false;
        var sse = ctx.Provider.ConnectAndProcessSseAsync(Session, null, CancellationToken.None);

        await sse.WaitAsync(TimeSpan.FromSeconds(5));

        ctx.Server.Requests.Where(r => r.Path == "/api/event").Should().ContainSingle();
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("stream dropped");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw new IOException("stream dropped");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("stream dropped");
    }
}
