using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Orchestration.Health;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.UnitTests.Health;

/// <summary>
/// Unit tests for <see cref="ModelFetchService"/>. Spec 058 removed the cache and <c>FetchModelsAsync(ct)</c> (F3, DD6);
/// every fetch goes through <see cref="ModelFetchService.WaitAndFetchAsync(string, string, int, int, CancellationToken)"/>, and a result counts only when the agent
/// the request was sent to reports it (req 10.1 T5).
/// </summary>
public class ModelFetchServiceTests
{
    private const string Tool = "kiro";
    private const string IgnoredTemplate = "Ignored FetchModelsResponse for request {RequestId} from agent {AgentId}: sent to {ExpectedAgentId}";

    private readonly AgentRegistryService _registry;
    private readonly Mock<IAgentCommunication> _mockComm;
    private readonly Mock<ILogger> _mockLogger;
    private readonly ModelFetchService _service;

    public ModelFetchServiceTests()
    {
        _mockLogger = new Mock<ILogger>();
        _registry = new AgentRegistryService(_mockLogger.Object);
        _mockComm = new Mock<IAgentCommunication>();
        _service = new ModelFetchService(_registry, _mockComm.Object, _mockLogger.Object);
    }

    private void Register(string agentId, string connectionId) =>
        _registry.Register(new AgentRegistrationMessage { AgentId = agentId, Hostname = "h", Labels = [] }, connectionId);

    private async Task<FetchModelsRequest> CaptureSentRequestAsync(
        string agentId, string connectionId, string tool, string? authMode)
    {
        Register(agentId, connectionId);
        FetchModelsRequest? sent = null;
        _mockComm.Setup(c => c.RequestFetchModelsAsync(connectionId, It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                sent = req;
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [] }, agentId);
            });

        if (authMode is null)
            await _service.WaitAndFetchAsync(agentId, tool, 5, 50, CancellationToken.None);
        else
            await _service.WaitAndFetchAsync(agentId, tool, authMode, 5, 50, CancellationToken.None);

        return sent!;
    }

    [Fact]
    public async Task CompleteRequestAsync_UnknownRequestId_NoRedis_LogsWarning()
    {
        await _service.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = "unknown-id",
            Models = []
        }, "caa-models-1");

        // Without Redis, an unknown request ID must log a warning.
        // Serilog's ILogger.Warning has a generic<T> overload used with a single property value.
        // TODO: [WARNING] The It.IsAny<string>() matcher for both arguments is too broad — it would match
        // any Warning call with a single string property (e.g. from registry internals). Tighten to also
        // verify the message template contains "FetchModelsResponse" or "unknown request" to lock in the
        // contract.
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task CompleteRequestAsync_NullResponse_ThrowsArgumentNullException()
    {
        var act = async () => await _service.CompleteRequestAsync(null!, "caa-models-1");

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_NullRegistry_ThrowsArgumentNullException()
    {
        var act = () => new ModelFetchService(null!, _mockComm.Object, _mockLogger.Object);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_NullAgentComm_ThrowsArgumentNullException()
    {
        var act = () => new ModelFetchService(_registry, null!, _mockLogger.Object);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_NullLogger_ThrowsArgumentNullException()
    {
        var act = () => new ModelFetchService(_registry, _mockComm.Object, null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // WaitAndFetchAsync — unit tests
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task WaitAndFetchAsync_AgentWithMatchingPrefix_Found_ReturnsModels()
    {
        // Register an agent whose ID starts with the expected prefix.
        const string prefix = "caa-models-abc123";
        const string podName = "caa-models-abc123-xyz";
        Register(podName, "conn-pod");
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-pod", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = "m1" }] }, podName);
            });

        var (models, error, failure) = await _service.WaitAndFetchAsync(prefix, Tool, 5, 50, CancellationToken.None);

        error.Should().BeNull();
        failure.Should().Be(ModelFetchFailure.None);
        models.Should().HaveCount(1);
        models[0].ModelId.Should().Be("m1");
    }

    // Spec 058 req 2.4, DD5: the request names the tool.
    [Theory]
    [InlineData("kiro")]
    [InlineData("claude")]
    [InlineData("opencode")]
    public async Task WaitAndFetchAsync_SendsTheTool_Spec058Req2_4(string tool)
    {
        Register("caa-models-tool", "conn-tool");
        FetchModelsRequest? sent = null;
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-tool", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                sent = req;
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [] }, "caa-models-tool");
            });

        await _service.WaitAndFetchAsync("caa-models-tool", tool, 5, 50, CancellationToken.None);

        sent!.Tool.Should().Be(tool);
    }

    // Spec 061 req 6.2: the request names the Claude auth mode when given.
    [Fact]
    public async Task WaitAndFetchAsync_SendsTheAuthMode_Spec061Req6_2()
    {
        var sent = await CaptureSentRequestAsync("caa-models-auth", "conn-auth", "claude", "apiKey");

        sent.AuthMode.Should().Be("apiKey");
    }

    // Spec 061 req 6.2: the 5-parameter overload sends no auth mode.
    [Fact]
    public async Task WaitAndFetchAsync_WithoutAuthMode_SendsNone_Spec061Req6_2()
    {
        var sent = await CaptureSentRequestAsync("caa-models-none", "conn-none", "claude", null);

        sent.AuthMode.Should().BeNull();
    }

    // Spec 058 F3, req 1.4: nothing is cached; a second fetch sends a second request.
    [Fact]
    public async Task WaitAndFetchAsync_TwoFetches_SendTwoRequests_NoCache_Spec058Req1_4()
    {
        Register("caa-models-twice", "conn-twice");
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-twice", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = req.RequestId }] }, "caa-models-twice");
            });

        var first = await _service.WaitAndFetchAsync("caa-models-twice", Tool, 5, 50, CancellationToken.None);
        var second = await _service.WaitAndFetchAsync("caa-models-twice", Tool, 5, 50, CancellationToken.None);

        first.Models[0].ModelId.Should().NotBe(second.Models[0].ModelId);
        _mockComm.Verify(c => c.RequestFetchModelsAsync("conn-twice", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // Spec 058 req 10.1 T5, DD6: another agent's report is ignored (logged), the request keeps waiting for its own.
    [Fact]
    public async Task CompleteRequestAsync_FromAnotherAgent_IsIgnored_AndTheRightAgentStillCompletes_Spec058T5()
    {
        Register("caa-models-own", "conn-own");
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-own", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = "forged" }] }, "caa-other-agent");
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [], Error = "forged error" }, null);
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = "own" }] }, "caa-models-own");
            });

        var (models, error, _) = await _service.WaitAndFetchAsync("caa-models-own", Tool, 5, 50, CancellationToken.None);

        error.Should().BeNull();
        models.Select(m => m.ModelId).Should().Equal("own");
        _mockLogger.Verify(l => l.Warning(IgnoredTemplate, It.IsAny<string>(), "caa-other-agent", "caa-models-own"), Times.Once);
        _mockLogger.Verify(l => l.Warning(IgnoredTemplate, It.IsAny<string>(), "unknown", "caa-models-own"), Times.Once);
    }

    [Fact]
    public async Task CompleteRequestAsync_OnlyFromAnotherAgent_TheRequestTimesOut_Spec058T5()
    {
        var service = new ModelFetchService(_registry, _mockComm.Object, _mockLogger.Object, responseTimeout: TimeSpan.FromMilliseconds(300));
        Register("caa-models-alone", "conn-alone");
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-alone", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                await service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = "forged" }] }, "caa-other-agent");
            });

        var (models, _, failure) = await service.WaitAndFetchAsync("caa-models-alone", Tool, 5, 50, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        failure.Should().Be(ModelFetchFailure.NoAnswer);
        models.Should().BeEmpty();
    }

    [Fact]
    public async Task WaitAndFetchAsync_AgentWithWrongPrefix_NotMatched_Timeout()
    {
        // An agent with a different job name prefix must NOT be picked up.
        Register("caa-models-OTHER-xyz", "conn-other");

        var (models, error, failure) = await _service.WaitAndFetchAsync("caa-models-TARGET", Tool, 1, 50, CancellationToken.None);

        error.Should().Contain("connect", "wrong-prefix agent must not match; timeout must fire");
        failure.Should().Be(ModelFetchFailure.NotConnected); // spec 058 DD6
        models.Should().BeEmpty();
    }

    [Fact]
    public async Task WaitAndFetchAsync_AgentConnectsAfterDelay_StillFound()
    {
        // Agent registers after a delay (simulates pod startup time).
        // Mock must be configured BEFORE Register to avoid a race: once the service
        // sees the agent in the registry it immediately calls RequestFetchModelsAsync,
        // so the setup must already be in place at that point.
        const string prefix = "caa-models-delayed";
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-late", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = "late-model" }] }, $"{prefix}-pod");
            });
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);
            Register($"{prefix}-pod", "conn-late");
        });

        var (models, error, _) = await _service.WaitAndFetchAsync(prefix, Tool, 30, 50, CancellationToken.None);

        error.Should().BeNull();
        models.Should().HaveCount(1);
        models[0].ModelId.Should().Be("late-model");
    }

    [Fact]
    public async Task WaitAndFetchAsync_AgentRespondsWithError_ReturnsError()
    {
        const string prefix = "caa-models-err";
        Register($"{prefix}-pod", "conn-err");
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-err", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [], Error = "kiro-cli not found" }, $"{prefix}-pod");
            });

        var (models, error, failure) = await _service.WaitAndFetchAsync(prefix, Tool, 5, 50, CancellationToken.None);

        error.Should().Be("kiro-cli not found");
        failure.Should().Be(ModelFetchFailure.ToolError); // spec 058 DD6
        models.Should().BeEmpty();
    }

    [Fact]
    public async Task WaitAndFetchAsync_Timeout_ReturnsTimeoutError()
    {
        // No agent registers — must time out within the specified seconds.
        var (models, error, failure) = await _service.WaitAndFetchAsync("caa-models-noshow", Tool, 1, 50, CancellationToken.None);

        error.Should().Contain("did not connect within 1s");
        failure.Should().Be(ModelFetchFailure.NotConnected); // spec 058 DD6
        models.Should().BeEmpty();
    }

    [Fact]
    public async Task WaitAndFetchAsync_Cancelled_ReturnsCancelledError()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var (models, error, failure) = await _service.WaitAndFetchAsync("caa-models-x", Tool, 10, 50, cts.Token);

        error.Should().Contain("cancelled");
        failure.Should().Be(ModelFetchFailure.Cancelled); // spec 058 DD6
        models.Should().BeEmpty();
    }

    // PR review: the caller cancels after the request reached the agent, while waiting for its answer → Cancelled
    // (the update stores nothing), not NoAnswer (which would store a failure).
    [Fact]
    public async Task WaitAndFetchAsync_CancelledWhileWaitingForTheAnswer_IsCancelled_Spec058S2()
    {
        const string prefix = "caa-models-cancel-wait";
        Register($"{prefix}-pod", "conn-cancel-wait");
        using var cts = new CancellationTokenSource();
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-cancel-wait", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() => { cts.CancelAfter(50); return Task.CompletedTask; });

        var (models, error, failure) = await _service.WaitAndFetchAsync(prefix, Tool, 10, 50, cts.Token);

        failure.Should().Be(ModelFetchFailure.Cancelled);
        error.Should().Be("Fetch models was cancelled.");
        models.Should().BeEmpty();
    }

    // The agent got the request but never answered within the response timeout → NoAnswer.
    [Fact]
    public async Task WaitAndFetchAsync_NoAnswerWithinTheResponseTimeout_IsNoAnswer_Spec058DD6()
    {
        const string prefix = "caa-models-silent";
        Register($"{prefix}-pod", "conn-silent");
        _mockComm.Setup(c => c.RequestFetchModelsAsync("conn-silent", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new ModelFetchService(_registry, _mockComm.Object, _mockLogger.Object, responseTimeout: TimeSpan.FromMilliseconds(100));

        var (_, error, failure) = await service.WaitAndFetchAsync(prefix, Tool, 10, 50, CancellationToken.None);

        failure.Should().Be(ModelFetchFailure.NoAnswer);
        error.Should().Be("Request timed out — the agent did not respond in time.");
    }

    [Fact]
    public async Task WaitAndFetchAsync_MultipleAgentsWithPrefix_PicksFirstConnected()
    {
        // When multiple pods from the same job connect (shouldn't happen in practice,
        // but must be handled), the first one in the registry is used.
        const string prefix = "caa-models-multi";
        Register($"{prefix}-pod1", "conn-1");
        Register($"{prefix}-pod2", "conn-2");

        // Both connections will handle the request — only one completes
        foreach (var (conn, agent) in new[] { ("conn-1", $"{prefix}-pod1"), ("conn-2", $"{prefix}-pod2") })
        {
            var c = conn;
            var a = agent;
            _mockComm.Setup(x => x.RequestFetchModelsAsync(c, It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
                {
                    await _service.CompleteRequestAsync(new FetchModelsResponse { RequestId = req.RequestId, Models = [new AgentModelInfo { ModelId = $"model-from-{c}" }] }, a);
                });
        }

        var (models, error, _) = await _service.WaitAndFetchAsync(prefix, Tool, 5, 50, CancellationToken.None);

        error.Should().BeNull("at least one agent responded");
        models.Should().HaveCount(1, "exactly one agent should respond");
    }

    [Fact]
    public async Task WaitAndFetchAsync_DisconnectedAgentWithPrefix_IsNotMatched()
    {
        // A Disconnected agent must not be selected — it's not reachable.
        const string prefix = "caa-models-dc";
        Register($"{prefix}-pod", "conn-dc");
        _registry.TransitionStatus($"{prefix}-pod", AgentStatus.Disconnected);

        var (models, error, failure) = await _service.WaitAndFetchAsync(prefix, Tool, 1, 50, CancellationToken.None);

        error.Should().Contain("connect", "disconnected agent must not be matched");
        failure.Should().Be(ModelFetchFailure.NotConnected); // spec 058 DD6
        models.Should().BeEmpty();
    }

    // ── CancelAsync deadlock regression (issue #3794) ────────────────────────────

    /// <summary>
    /// Regression test for issue #3794 (SonarQube S6966).
    ///
    /// <para>
    /// Registers a blocking callback directly on <c>timeoutCts.Token</c> via the
    /// <c>timeoutCtsFactory</c> constructor parameter, then exercises the production code
    /// path in <see cref="ModelFetchService"/> where
    /// <c>await timeoutCts.CancelAsync().ConfigureAwait(false)</c> is called.
    /// </para>
    ///
    /// <para>
    /// The blocking callback simulates an infrastructure callback (e.g. registered by
    /// SignalR or ASP.NET Core) that performs blocking-async work when the token is
    /// cancelled. With <c>CancelAsync()</c>, the callback is dispatched to the thread
    /// pool so the calling thread is never blocked. The <c>WaitAsync(5 s)</c> guard
    /// ensures the test fails rather than hanging if <c>CancelAsync()</c> is ever
    /// regressed to synchronous <c>Cancel()</c> in an environment where thread starvation
    /// causes the blocking callback to deadlock.
    /// </para>
    /// </summary>
    [Fact]
    public async Task SendFetchRequestAsync_WithBlockingCallbackOnTimeoutCts_CancelAsync_CompletesWithoutDeadlock()
    {
        var fakeRedis = new FakeRedisStore();
        var logger = new Mock<ILogger>();
        var registry = new AgentRegistryService(logger.Object);
        var capturedRequestId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockComm = new Mock<IAgentCommunication>();

        // Semaphores used by the factory callback to simulate a blocking "awaiting" operation.
        var callbackEntered = new SemaphoreSlim(0, 1);
        var callbackCanProceed = new SemaphoreSlim(0, 1);

        // Factory that creates a linked CTS with a blocking callback pre-registered.
        // The callback simulates infrastructure code that awaits (blocks) when the token
        // is cancelled — the scenario flagged by SonarQube S6966.
        Func<CancellationToken, CancellationTokenSource> blockingFactory = ct =>
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.Token.Register(() =>
            {
                callbackEntered.Release();
                callbackCanProceed.Wait(); // blocks the thread invoking the callback
            });
            return cts;
        };

        // Background task: unblocks the callback as soon as it starts running.
        // This prevents the test from hanging in environments with sufficient thread-pool
        // threads (normal CI conditions), while still exercising the blocking path.
        _ = Task.Run(async () =>
        {
            await callbackEntered.WaitAsync();
            callbackCanProceed.Release();
        });

        var serviceA = new ModelFetchService(
            registry, mockComm.Object, logger.Object,
            redis: fakeRedis,
            responseTimeout: TimeSpan.FromSeconds(10),
            timeoutCtsFactory: blockingFactory);

        var serviceB = new ModelFetchService(
            registry, new Mock<IAgentCommunication>().Object, logger.Object,
            redis: fakeRedis,
            responseTimeout: TimeSpan.FromSeconds(10));

        registry.Register(new AgentRegistrationMessage
        {
            AgentId = "pod-blocking-callback",
            Hostname = "h",
            Labels = []
        }, "conn-bc");

        // serviceA's mock captures the requestId but does NOT complete the TCS locally,
        // forcing the cross-replica (Redis poll) path so that pollTask wins WhenAny and
        // timeoutCts.CancelAsync() (the fixed line) is called with the blocking callback
        // registered on timeoutCts.Token.
        mockComm.Setup(c => c.RequestFetchModelsAsync(
                "conn-bc", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>((_, req, _) =>
            {
                capturedRequestId.TrySetResult(req.RequestId);
                return Task.CompletedTask;
            });

        var fetchTask = serviceA.WaitAndFetchAsync("pod-blocking-callback", Tool, 10, 50, CancellationToken.None);
        var requestId = await capturedRequestId.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Complete via serviceB (cross-replica): pollTask wins WhenAny; then
        // timeoutCts.CancelAsync() fires the blocking callback registered above.
        await serviceB.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "blocking-callback-result" }]
        }, "pod-blocking-callback");

        // WaitAsync(5 s) ensures the test fails (rather than hanging indefinitely)
        // if the blocking callback ever deadlocks the method.
        var (models, error, _) = await fetchTask.WaitAsync(TimeSpan.FromSeconds(5));

        error.Should().BeNull("CancelAsync with a blocking callback must not deadlock");
        models.Should().HaveCount(1);
        models[0].ModelId.Should().Be("blocking-callback-result");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Cross-replica Redis tests
    // ═══════════════════════════════════════════════════════════════════════

    private sealed record Replicas(
        ModelFetchService A, ModelFetchService B, FakeRedisStore Redis, TaskCompletionSource<string> RequestId);

    // Service A sends the request to agentId and waits; the result is reported to B (sharing Redis).
    private static Replicas CrossReplica(string agentId, string connectionId, TimeSpan? responseTimeout = null)
    {
        var fakeRedis = new FakeRedisStore();
        var logger = new Mock<ILogger>();
        var registry = new AgentRegistryService(logger.Object);
        var capturedRequestId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockCommA = new Mock<IAgentCommunication>();
        var serviceA = new ModelFetchService(
            registry, mockCommA.Object, logger.Object, redis: fakeRedis, responseTimeout: responseTimeout ?? TimeSpan.FromSeconds(10));
        var serviceB = new ModelFetchService(
            registry, new Mock<IAgentCommunication>().Object, logger.Object, redis: fakeRedis, responseTimeout: TimeSpan.FromSeconds(10));
        registry.Register(new AgentRegistrationMessage { AgentId = agentId, Hostname = "h", Labels = [] }, connectionId);
        mockCommA.Setup(c => c.RequestFetchModelsAsync(connectionId, It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>((_, req, _) =>
            {
                capturedRequestId.TrySetResult(req.RequestId);
                return Task.CompletedTask; // deliberately does NOT call CompleteRequestAsync
            });
        return new Replicas(serviceA, serviceB, fakeRedis, capturedRequestId);
    }

    /// <summary>
    /// Test 1 (TDD anchor) — A fetch started on service A returns models when the
    /// result is reported to service B (which shares the same FakeRedisStore).
    /// </summary>
    [Fact]
    public async Task CrossReplica_ResultReportedToOtherInstance_FetchCompletes()
    {
        var r = CrossReplica("fetch-pod-1", "conn-pod-1");

        // Start the fetch on serviceA in the background.
        var fetchTask = r.A.WaitAndFetchAsync("fetch-pod-1", Tool, 10, 50, CancellationToken.None);

        // Wait until serviceA has registered its pending entry (i.e. the comm mock was called).
        var requestId = await r.RequestId.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Deliver the result via serviceB — simulating the cross-replica path.
        await r.B.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "cross-replica-model" }]
        }, "fetch-pod-1");

        // serviceA must return the models (not time out).
        var (models, error, _) = await fetchTask.WaitAsync(TimeSpan.FromSeconds(15));

        error.Should().BeNull("cross-replica delivery must succeed");
        models.Should().HaveCount(1);
        models[0].ModelId.Should().Be("cross-replica-model");
    }

    /// <summary>
    /// Test 2 — Same-replica completion still works when Redis is configured.
    /// The Redis key must NOT be set (fast path via TCS).
    /// </summary>
    [Fact]
    public async Task SameReplica_WithRedis_CompletesViaLocalTcs_NoRedisKeyWritten()
    {
        var fakeRedis = new FakeRedisStore();
        var logger = new Mock<ILogger>();
        var registry = new AgentRegistryService(logger.Object);

        string? capturedRequestId = null;
        var mockComm = new Mock<IAgentCommunication>();
        var service = new ModelFetchService(
            registry, mockComm.Object, logger.Object,
            redis: fakeRedis,
            responseTimeout: TimeSpan.FromSeconds(10));

        registry.Register(new AgentRegistrationMessage { AgentId = "agent-same-1", Hostname = "h", Labels = [] }, "conn-same-1");

        // The mock calls CompleteRequestAsync on the SAME service instance — same-replica path.
        mockComm.Setup(c => c.RequestFetchModelsAsync("conn-same-1", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>(async (_, req, _) =>
            {
                capturedRequestId = req.RequestId;
                await service.CompleteRequestAsync(new FetchModelsResponse
                {
                    RequestId = req.RequestId,
                    Models = [new AgentModelInfo { ModelId = "same-replica-model" }]
                }, "agent-same-1");
            });

        var (models, error, _) = await service.WaitAndFetchAsync("agent-same-1", Tool, 10, 50, CancellationToken.None);

        error.Should().BeNull();
        models.Should().HaveCount(1);
        models[0].ModelId.Should().Be("same-replica-model");

        // Redis key must NOT have been set — the TCS path completed before any Redis write.
        (await fakeRedis.ExistsAsync($"fetch-models:result:v2:{capturedRequestId}")).Should().BeFalse(
            "same-replica path must complete via TCS without writing to Redis");
    }

    /// <summary>
    /// Test 3 — Without Redis, a result reported to B logs a warning on B and A times out.
    /// This verifies the existing no-Redis behavior is unchanged.
    /// </summary>
    [Fact]
    public async Task NoRedis_ResultReportedToOtherInstance_ATimesOutAndBLogsWarning()
    {
        var loggerA = new Mock<ILogger>();
        var loggerB = new Mock<ILogger>();
        var registry = new AgentRegistryService(loggerA.Object);

        var capturedRequestId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockCommA = new Mock<IAgentCommunication>();
        var serviceA = new ModelFetchService(
            registry, mockCommA.Object, loggerA.Object,
            redis: null,
            responseTimeout: TimeSpan.FromMilliseconds(300));

        var mockCommB = new Mock<IAgentCommunication>();
        var serviceB = new ModelFetchService(
            registry, mockCommB.Object, loggerB.Object,
            redis: null,
            responseTimeout: TimeSpan.FromMilliseconds(300));

        registry.Register(new AgentRegistrationMessage { AgentId = "agent-norx-1", Hostname = "h", Labels = [] }, "conn-norx-1");

        mockCommA.Setup(c => c.RequestFetchModelsAsync("conn-norx-1", It.IsAny<FetchModelsRequest>(), It.IsAny<CancellationToken>()))
            .Returns<string, FetchModelsRequest, CancellationToken>((_, req, _) =>
            {
                capturedRequestId.TrySetResult(req.RequestId);
                return Task.CompletedTask; // does NOT complete — simulates cross-replica scenario
            });

        var fetchTask = serviceA.WaitAndFetchAsync("agent-norx-1", Tool, 10, 50, CancellationToken.None);

        var requestId = await capturedRequestId.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Deliver result to B (no Redis — B will log a warning and drop it).
        await serviceB.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "dropped-model" }]
        }, "agent-norx-1");

        // serviceA must time out (no Redis to relay the result).
        var (models, error, failure) = await fetchTask.WaitAsync(TimeSpan.FromSeconds(5));

        error.Should().Be("Request timed out — the agent did not respond in time.", "without Redis, A cannot receive B's result");
        failure.Should().Be(ModelFetchFailure.NoAnswer); // spec 058 DD6
        models.Should().BeEmpty();

        // serviceB must have logged the warning for the unknown request.
        loggerB.Verify(l => l.Warning(It.IsAny<string>(), It.IsAny<string>()), Times.Once,
            "serviceB must log a warning for the unknown request ID when Redis is not configured");
    }

    /// <summary>
    /// Test 4 — After A reads the cross-replica result, the Redis key is deleted.
    /// </summary>
    [Fact]
    public async Task CrossReplica_AfterFetchCompletes_RedisKeyIsDeleted()
    {
        var r = CrossReplica("fetch-pod-cleanup", "conn-pod-cleanup");

        var fetchTask = r.A.WaitAndFetchAsync("fetch-pod-cleanup", Tool, 10, 50, CancellationToken.None);

        var requestId = await r.RequestId.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await r.B.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "cleanup-model" }]
        }, "fetch-pod-cleanup");

        var (models, error, _) = await fetchTask.WaitAsync(TimeSpan.FromSeconds(15));

        error.Should().BeNull("cross-replica fetch must succeed");
        models[0].ModelId.Should().Be("cleanup-model");

        // The Redis key must have been deleted after A read the result.
        (await r.Redis.GetAsync($"fetch-models:result:v2:{requestId}")).Should().BeNull(
            "the result key must be deleted after the waiting replica reads it");
    }

    /// <summary>
    /// Spec 058 req 10.1 T5, DD6: a result another agent reported to replica B is deleted from Redis and A keeps polling,
    /// so the right agent's later result still completes the fetch.
    /// </summary>
    [Fact]
    public async Task CrossReplica_ResultFromAnotherAgent_IsDeleted_AndPollingContinues_Spec058T5()
    {
        var r = CrossReplica("fetch-pod-own", "conn-pod-own");
        var fetchTask = r.A.WaitAndFetchAsync("fetch-pod-own", Tool, 10, 50, CancellationToken.None);
        var requestId = await r.RequestId.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var key = $"fetch-models:result:v2:{requestId}";

        await r.B.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "forged" }]
        }, "another-agent");
        await WaitUntilAsync(async () => await r.Redis.GetAsync(key) is null);

        fetchTask.IsCompleted.Should().BeFalse("A ignores the other agent's result and keeps waiting");
        await r.B.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "own" }]
        }, "fetch-pod-own");

        var (models, error, _) = await fetchTask.WaitAsync(TimeSpan.FromSeconds(15));
        error.Should().BeNull();
        models.Select(m => m.ModelId).Should().Equal("own");
    }

    /// <summary>Spec 058 DD6: a Redis envelope without a response counts as a mismatch: deleted, polling continues.</summary>
    [Fact]
    public async Task CrossReplica_EnvelopeWithoutAResponse_IsDeleted_AndPollingContinues_Spec058DD6()
    {
        var r = CrossReplica("fetch-pod-null", "conn-pod-null");
        var fetchTask = r.A.WaitAndFetchAsync("fetch-pod-null", Tool, 10, 50, CancellationToken.None);
        var requestId = await r.RequestId.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var key = $"fetch-models:result:v2:{requestId}";

        await r.Redis.SetAsync(key, JsonSerializer.Serialize(new FetchModelsResult("fetch-pod-null", null), PipelineJsonOptions.Default));
        await WaitUntilAsync(async () => await r.Redis.GetAsync(key) is null);

        fetchTask.IsCompleted.Should().BeFalse();
        await r.B.CompleteRequestAsync(new FetchModelsResponse
        {
            RequestId = requestId,
            Models = [new AgentModelInfo { ModelId = "after-null" }]
        }, "fetch-pod-null");

        var (models, _, _) = await fetchTask.WaitAsync(TimeSpan.FromSeconds(15));
        models.Select(m => m.ModelId).Should().Equal("after-null");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition did not become true within 10 s");
            await Task.Delay(50);
        }
    }
}
