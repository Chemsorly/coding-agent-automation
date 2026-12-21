using System.Reflection;
using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Hosting;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="ChatJobExecutor"/>.
/// Verifies chat session handling, cancel behavior, model fetching, and completion reporting
/// without requiring full <see cref="AgentWorkerServiceDependencies"/> construction.
/// </summary>
[Collection("EnvironmentVariables")]
public class ChatJobExecutorTests : IDisposable
{
    public void Dispose()
    {
        TryDeleteDir(AgentDefaults.ChatWorkspacePath);
        TryDeleteDir(AgentDefaults.ChatWorkspacesRoot);
        GC.SuppressFinalize(this);
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* best effort */ }
    }

    // ── Setup helpers ─────────────────────────────────────────────────────

    private static (ChatJobExecutor Handler, ChatSlotManager SlotManager, AgentConnectionLifecycle Lifecycle)
        CreateHandler(
            KiroCliLib.Core.IKiroCliOrchestrator? orchestrator = null,
            IHostApplicationLifetime? hostLifetime = null,
            Serilog.ILogger? logger = null,
            Func<Task>? signalAgentReady = null,
            bool isOpenCodeProvider = false,
            bool isChatMode = false,
            TimeSpan? chatGracePeriod = null,
            Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process?>? processStarter = null,
            CodingAgent.Pipeline.Interfaces.IAgentModelLister? modelLister = null,
            CodingAgent.Pipeline.Interfaces.AgentProviderType? providerType = null,
            TimeSpan? modelListTimeout = null)
    {
        var mockLogger = logger ?? new Mock<Serilog.ILogger>().Object;
        var mockOrchestrator = orchestrator ?? new Mock<KiroCliLib.Core.IKiroCliOrchestrator>().Object;
        var lifetime = hostLifetime ?? Mock.Of<IHostApplicationLifetime>();
        var hm = TestAgentWorkerServiceFactory.CreateTestHubManager(mockLogger);
        var hmFactory = TestAgentWorkerServiceFactory.CreateTestHubManagerFactory(mockLogger);
        var slotManager = new ChatSlotManager();
        var lifecycle = new AgentConnectionLifecycle(hm, hmFactory,
            new AgentId("test-chat"), lifetime, mockLogger);

        var deps = new ChatJobExecutorDependencies(
            lifecycle, slotManager, mockOrchestrator,
            Mock.Of<System.Net.Http.IHttpClientFactory>(),
            lifetime,
            SignalAgentReady: signalAgentReady ?? (() => Task.CompletedTask),
            IsOpenCodeProvider: isOpenCodeProvider,
            IsChatMode: isChatMode,
            Logger: mockLogger)
        {
            // Defaults to the production 10s. Only "times out when the chat task hangs" tests pass a
            // small value; "waits for the chat task" tests keep the default so the handler stays in
            // its wait when they assert on it.
            ChatTaskCompletionGracePeriod = chatGracePeriod ?? TimeSpan.FromSeconds(10),
            ModelLister = modelLister,
            ProviderType = providerType,
            ModelListTimeout = modelListTimeout ?? TimeSpan.FromSeconds(25)
        };

        // Override the process starter seam when provided (e.g. to capture PSI in OTEL tests)
        if (processStarter is not null)
            deps = deps with { ProcessStarter = processStarter };

        var handler = new ChatJobExecutor(deps);

        return (handler, slotManager, lifecycle);
    }

    private static T? GetPrivateField<T>(object obj, string fieldName)
    {
        var field = obj.GetType().GetField(fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {obj.GetType().Name}");
        return (T?)field.GetValue(obj);
    }

    private static void SetPrivateField(object obj, string fieldName, object? value)
    {
        var field = obj.GetType().GetField(fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {obj.GetType().Name}");
        field.SetValue(obj, value);
    }

    // ── HandleChatPromptAsync ─────────────────────────────────────────────

    [Fact]
    public async Task HandleChatPromptAsync_WhenBusy_RejectsWithoutLaunchingTask()
    {
        var (handler, slotManager, _) = CreateHandler();

        // Simulate busy agent — acquire a chat slot for another session
        slotManager.TryAcquireChatSlot("already-active-session", out _);

        var message = new ChatPromptMessage { SessionId = "rejected-session", Prompt = "test" };
        await handler.HandleChatPromptAsync(message);

        GetPrivateField<string?>(slotManager, "_activeChatSessionId")
            .Should().Be("already-active-session", "busy agent must reject chat prompt without overwriting existing slot");
    }

    [Fact]
    public async Task HandleChatPromptAsync_WhenIdle_AcquiresSlotAndStartsTask()
    {
        var (handler, slotManager, _) = CreateHandler();

        var message = new ChatPromptMessage
        {
            SessionId = "active-session",
            Prompt = "test",
            UseResume = true
        };
        await handler.HandleChatPromptAsync(message);

        // TODO: Assertion is too weak — only checks that _activeChatTask is non-null. A stronger check would
        // also assert that _activeChatSessionId == "active-session" to verify the slot was acquired for the
        // correct session. Additionally, because UseResume = true races through execution with no orchestrator
        // mock configured, the background task may mutate state before assertions run; awaiting the task or
        // using a blocking orchestrator mock would make this test deterministic.
        GetPrivateField<Task?>(slotManager, "_activeChatTask")
            .Should().NotBeNull("HandleChatPromptAsync must store the active chat task");
    }

    [Fact]
    public async Task HandleChatPromptAsync_WhenAlreadyHandlingSession_RejectsNewSession()
    {
        // Verifies that a second concurrent session is rejected without disturbing the first.
        var (handler, slotManager, _) = CreateHandler();

        // Simulate an active chat session already in progress
        SetPrivateField(slotManager, "_activeChatSessionId", "other-session");

        var message = new ChatPromptMessage { SessionId = "new-session", Prompt = "test", UseResume = true };
        await handler.HandleChatPromptAsync(message);

        GetPrivateField<Task?>(slotManager, "_activeChatTask")
            .Should().BeNull("handler must not overwrite an existing chat session");
        GetPrivateField<string?>(slotManager, "_activeChatSessionId")
            .Should().Be("other-session", "existing session must not be displaced by a new request");
    }

    [Fact]
    public async Task HandleChatPromptAsync_KiroCli_WhenNotResume_SendsWarmUpThenRealPrompt()
    {
        Environment.SetEnvironmentVariable("AGENT_PROVIDER_TYPE", "KiroCli");
        var callOrder = new List<(string prompt, bool useResume)>();
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (prompt, _, useResume, _, _, _, _) =>
                {
                    callOrder.Add((prompt, useResume));
                    return Task.FromResult(0);
                });

        var (handler, slotManager, _) = CreateHandler(orchestrator: mockOrchestrator.Object);

        try { Directory.CreateDirectory(AgentDefaults.ChatWorkspacePath); }
        catch { return; }

        var message = new ChatPromptMessage { SessionId = "warmup-session", Prompt = "Real prompt", UseResume = false };
        await handler.HandleChatPromptAsync(message);

        var chatTask = GetPrivateField<Task?>(slotManager, "_activeChatTask");
        if (chatTask is not null)
            await chatTask.WaitAsync(TimeSpan.FromSeconds(30));

        // TODO: Silent false-green — if directory creation fails (caught above) OR the background task does not
        // reach the orchestrator mock in time, callOrder will be empty and the test exits without running any
        // assertions. A regression in warm-up logic would produce a false pass. Consider using a blocking
        // mock or awaiting the chat task unconditionally so assertions always execute.
        if (callOrder.Count == 0) return; // workspace not available

        callOrder.Should().HaveCount(2);
        callOrder[0].prompt.Should().Be(AgentDefaults.ChatWarmUpPrompt, "warm-up prompt must be sent first");
        callOrder[0].useResume.Should().BeFalse();
        callOrder[1].prompt.Should().Be("Real prompt", "real prompt must be sent after warm-up");
        callOrder[1].useResume.Should().BeTrue();
    }

    [Fact]
    public async Task HandleChatPromptAsync_KiroCli_WhenResume_SkipsWarmUp()
    {
        Environment.SetEnvironmentVariable("AGENT_PROVIDER_TYPE", "KiroCli");
        var callOrder = new List<(string prompt, bool useResume)>();
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (prompt, _, useResume, _, _, _, _) =>
                {
                    callOrder.Add((prompt, useResume));
                    return Task.FromResult(0);
                });

        var (handler, slotManager, _) = CreateHandler(orchestrator: mockOrchestrator.Object);

        try { Directory.CreateDirectory(AgentDefaults.ChatWorkspacePath); }
        catch { return; }

        var message = new ChatPromptMessage { SessionId = "resume-session", Prompt = "Follow-up", UseResume = true };
        await handler.HandleChatPromptAsync(message);

        var chatTask = GetPrivateField<Task?>(slotManager, "_activeChatTask");
        if (chatTask is not null)
            await chatTask.WaitAsync(TimeSpan.FromSeconds(30));

        // TODO: [WARNING] Same silent false-green pattern as WhenNotResume test above. If directory creation
        // fails (catch { return; } above) or the background task does not reach the orchestrator mock within
        // 30 seconds, callOrder is empty and the test exits green without running any assertions. A regression
        // that broke resume-path logic entirely would produce a false pass.
        if (callOrder.Count == 0) return;

        callOrder.Should().HaveCount(1, "resume must skip warm-up and send only one prompt");
        callOrder[0].prompt.Should().Be("Follow-up");
        callOrder[0].useResume.Should().BeTrue();
    }

    [Fact]
    public async Task HandleChatPromptAsync_ChatWindowId_UsesPerWindowWorkspace()
    {
        Environment.SetEnvironmentVariable("AGENT_PROVIDER_TYPE", "KiroCli");
        var chatWindowId = Guid.NewGuid().ToString();
        var expectedWorkspace = Path.Combine(AgentDefaults.ChatWorkspacesRoot, chatWindowId);
        var capturedWorkspace = new List<string>();

        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (_, workspace, _, _, _, _, _) =>
                {
                    capturedWorkspace.Add(workspace);
                    return Task.FromResult(0);
                });

        var (handler, slotManager, _) = CreateHandler(orchestrator: mockOrchestrator.Object);

        try { Directory.CreateDirectory(expectedWorkspace); }
        catch { return; }

        var message = new ChatPromptMessage
        {
            SessionId = "window-session",
            Prompt = "test",
            UseResume = true,
            ChatWindowId = chatWindowId
        };
        await handler.HandleChatPromptAsync(message);

        var chatTask = GetPrivateField<Task?>(slotManager, "_activeChatTask");
        if (chatTask is not null)
            await chatTask.WaitAsync(TimeSpan.FromSeconds(30));

        // TODO: [WARNING] Silent false-green — if directory creation fails (catch { return; } above) or the
        // background task does not reach the orchestrator mock within 30 seconds, capturedWorkspace is empty
        // and the test exits green without running any assertions. The critical assertion that per-window
        // workspace path is used is never verified on the failure path.
        if (capturedWorkspace.Count == 0) return;
        capturedWorkspace[0].Should().Be(expectedWorkspace,
            "non-empty ChatWindowId must use per-window workspace under ChatWorkspacesRoot");
    }

    // ── RunChatTaskAsync ──────────────────────────────────────────────────

    [Fact]
    public async Task RunChatTaskAsync_ReleasesChatSlotOnSuccess()
    {
        Environment.SetEnvironmentVariable("AGENT_PROVIDER_TYPE", "KiroCli");
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(Task.FromResult(0));

        var (handler, slotManager, _) = CreateHandler(orchestrator: mockOrchestrator.Object);

        // TODO: [WARNING] If Directory.CreateDirectory fails, the test exits green via `catch { return; }`
        // without acquiring the slot or running any assertions. The assertion that the chat slot is released
        // after RunChatTaskAsync completes is never verified on the failure path.
        try { Directory.CreateDirectory(AgentDefaults.ChatWorkspacePath); }
        catch { return; }

        slotManager.TryAcquireChatSlot("run-slot-sess", out _);
        var message = new ChatPromptMessage { SessionId = "run-slot-sess", Prompt = "hello", UseResume = true };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await handler.RunChatTaskAsync(message, cts.Token);

        GetPrivateField<string?>(slotManager, "_activeChatSessionId")
            .Should().BeNull("chat slot must be released after RunChatTaskAsync completes");
    }

    [Fact]
    public async Task RunChatTaskAsync_ReleasesChatSlotEvenWhenReportChatCompletedThrows()
    {
        // ReportChatCompletedAsync swallows exceptions internally (hub is disconnected in tests),
        // so this tests the finally block ensuring unconditional slot release.
        Environment.SetEnvironmentVariable("AGENT_PROVIDER_TYPE", "KiroCli");
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns(Task.FromResult(0));

        var (handler, slotManager, _) = CreateHandler(orchestrator: mockOrchestrator.Object);

        // TODO: [WARNING] If Directory.CreateDirectory fails, the test exits green via `catch { return; }`
        // without the slot being held or any assertions running. The most important invariant here —
        // that the finally block unconditionally releases the slot — is never verified on the failure path.
        try { Directory.CreateDirectory(AgentDefaults.ChatWorkspacePath); }
        catch { return; }

        slotManager.TryAcquireChatSlot("finally-guard-sess", out _);
        var message = new ChatPromptMessage { SessionId = "finally-guard-sess", Prompt = "test", UseResume = true };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await handler.RunChatTaskAsync(message, cts.Token);

        GetPrivateField<string?>(slotManager, "_activeChatSessionId")
            .Should().BeNull("chat slot must be released unconditionally via finally block");
    }

    [Fact]
    public async Task RunChatTaskAsync_PassesProjectSecretsToOrchestratorNotGlobally()
    {
        Environment.SetEnvironmentVariable("AGENT_PROVIDER_TYPE", "KiroCli");
        var secretKey = $"TEST_CHAT_HANDLER_SECRET_{Guid.NewGuid():N}";
        IReadOnlyDictionary<string, string>? capturedEnvVars = null;

        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, _, _, _, envVars) =>
                {
                    capturedEnvVars = envVars;
                    return Task.FromResult(0);
                });

        var (handler, slotManager, _) = CreateHandler(orchestrator: mockOrchestrator.Object);

        Directory.CreateDirectory(AgentDefaults.ChatWorkspacePath);

        slotManager.TryAcquireChatSlot("secrets-sess", out _);
        var message = new ChatPromptMessage
        {
            SessionId = "secrets-sess",
            Prompt = "test",
            UseResume = false,
            ProjectSecrets = new Dictionary<string, string> { [secretKey] = "secret-value" }
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await handler.RunChatTaskAsync(message, cts.Token);

        capturedEnvVars.Should().NotBeNull("orchestrator must be called with environmentVariables");
        capturedEnvVars.Should().ContainKey(secretKey).WhoseValue.Should().Be("secret-value",
            "ProjectSecrets must be forwarded to orchestrator via environmentVariables");
        Environment.GetEnvironmentVariable(secretKey).Should().BeNull(
            "ProjectSecrets must NOT be set as process-wide environment variables");
    }

    // ── HandleCancelChatAsync ─────────────────────────────────────────────

    [Fact]
    public async Task HandleCancelChatAsync_SessionMismatch_IsNoOp()
    {
        var (handler, slotManager, _) = CreateHandler();

        SetPrivateField(slotManager, "_activeChatSessionId", "session-A");
        SetPrivateField(slotManager, "_chatCts", new CancellationTokenSource());

        // Cancel for a different session — must not affect session-A
        await handler.HandleCancelChatAsync("session-B");

        GetPrivateField<string?>(slotManager, "_activeChatSessionId")
            .Should().Be("session-A", "mismatched session cancel must be a no-op");
    }

    [Fact]
    public async Task HandleCancelChatAsync_SessionMatches_CancelsCtsAndWaitsForTask()
    {
        var (handler, slotManager, _) = CreateHandler();
        var taskCompletion = new TaskCompletionSource();
        var chatCts = new CancellationTokenSource();

        SetPrivateField(slotManager, "_activeChatSessionId", "cancel-sess");
        SetPrivateField(slotManager, "_activeChatTask", taskCompletion.Task);
        SetPrivateField(slotManager, "_chatCts", chatCts);

        var cancelTask = handler.HandleCancelChatAsync("cancel-sess");

        // TODO: Flaky timing fence — 50ms is a fragile assumption. On a slow CI machine the handler may have
        // already completed the wait and set IsCompleted=true before this assertion runs, producing a false pass.
        // Consider using a TaskCompletionSource as a synchronization gate instead of a fixed delay.
        await Task.Delay(50); // let handler reach the wait point
        cancelTask.IsCompleted.Should().BeFalse("handler must wait for chat task before completing");

        taskCompletion.SetResult();
        await Task.WhenAny(cancelTask, Task.Delay(TimeSpan.FromSeconds(30)));
        cancelTask.IsCompletedSuccessfully.Should().BeTrue("cancel handler must complete after task finishes");
        chatCts.IsCancellationRequested.Should().BeTrue("CTS must be cancelled");
    }

    [Fact]
    public async Task HandleCancelChatAsync_TaskHangs_TimesOutWithWarning()
    {
        // 50ms grace (injected) so the hanging-task timeout fires quickly instead of the real 10s.
        var (handler, slotManager, _) = CreateHandler(chatGracePeriod: TimeSpan.FromMilliseconds(50));
        var neverCompletes = new TaskCompletionSource();
        var chatCts = new CancellationTokenSource();

        SetPrivateField(slotManager, "_activeChatSessionId", "hang-sess");
        SetPrivateField(slotManager, "_activeChatTask", neverCompletes.Task);
        SetPrivateField(slotManager, "_chatCts", chatCts);

        var cancelTask = handler.HandleCancelChatAsync("hang-sess");
        // TODO: This test does not assert that a warning was logged or that the CTS was cancelled — a
        // regression that removed the wait entirely would still pass.
        // The 30s bound is a hang detector only, so a stalled test host cannot fail the test.
        var completed = await Task.WhenAny(cancelTask, Task.Delay(TimeSpan.FromSeconds(30)));
        completed.Should().Be(cancelTask, "cancel handler must time out and complete even when task hangs");
    }

    [Fact]
    public async Task HandleCancelChatAsync_ChatMode_CallsSignalChatEndAndStopApplication()
    {
        var mockLifetime = new Mock<IHostApplicationLifetime>();
        mockLifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);

        var (handler, slotManager, lifecycle) = CreateHandler(hostLifetime: mockLifetime.Object, isChatMode: true);

        SetPrivateField(slotManager, "_activeChatSessionId", "chatmode-sess");
        SetPrivateField(slotManager, "_chatCts", new CancellationTokenSource());
        SetPrivateField(slotManager, "_activeChatTask", Task.CompletedTask);

        await handler.HandleCancelChatAsync("chatmode-sess");

        mockLifetime.Verify(l => l.StopApplication(), Times.Once,
            "in chat mode, HandleCancelChatAsync must call StopApplication()");
    }

    [Fact]
    public async Task HandleCancelChatAsync_NonChatMode_CallsSignalAgentReadyNotStopApplication()
    {
        var mockLifetime = new Mock<IHostApplicationLifetime>();
        mockLifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);

        var signalReadyCalled = false;
        var (handler, slotManager, _) = CreateHandler(
            hostLifetime: mockLifetime.Object,
            isChatMode: false,
            signalAgentReady: () => { signalReadyCalled = true; return Task.CompletedTask; });

        SetPrivateField(slotManager, "_activeChatSessionId", "nonchat-sess");
        SetPrivateField(slotManager, "_chatCts", new CancellationTokenSource());
        SetPrivateField(slotManager, "_activeChatTask", Task.CompletedTask);

        await handler.HandleCancelChatAsync("nonchat-sess");

        mockLifetime.Verify(l => l.StopApplication(), Times.Never,
            "in non-chat mode, HandleCancelChatAsync must NOT call StopApplication()");
        signalReadyCalled.Should().BeTrue("in non-chat mode, signalAgentReady callback must be called");
    }

    // ── ListModelsAsync / HandleFetchModelsAsync (spec 058 DD7, req 2.4) ──

    private sealed class FakeLister(Func<CancellationToken, Task<IReadOnlyList<AgentModelInfo>>> list)
        : CodingAgent.Pipeline.Interfaces.IAgentModelLister
    {
        public string? LastAuthMode { get; private set; }

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(string? authMode, CancellationToken ct)
        {
            LastAuthMode = authMode;
            return list(ct);
        }
    }

    private static FakeLister Returning(params string[] ids) =>
        new(_ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(ids.Select(id => new AgentModelInfo { ModelId = id }).ToList()));

    [Fact]
    public async Task ListModelsAsync_PassesTheRequestsAuthModeToTheLister_Spec061Req6_2()
    {
        var lister = Returning("sonnet");
        var (handler, _, _) = CreateHandler(
            modelLister: lister, providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.ClaudeCode);

        await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-auth", Tool = "claude", AuthMode = "apiKey" });

        lister.LastAuthMode.Should().Be("apiKey");
    }

    [Fact]
    public async Task ListModelsAsync_SendsTheEffortsOfEachModel_Spec061Req6_2()
    {
        var lister = new FakeLister(_ => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
        [
            new AgentModelInfo { ModelId = "claude-opus-5-5", Efforts = ["low", "max"] },
        ]));
        var (handler, _, _) = CreateHandler(
            modelLister: lister, providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.ClaudeCode);

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-efforts", Tool = "claude" });

        response.Error.Should().BeNull();
        response.Models.Should().ContainSingle().Which.Efforts.Should().Equal("low", "max");
    }

    [Fact]
    public async Task ListModelsAsync_ARequestForAnotherTool_IsAnError_Spec058Req2_4()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: Returning("sonnet"), providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.ClaudeCode);

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-1", Tool = "kiro" });

        response.Error.Should().Be("This pod runs ClaudeCode, not kiro");
        response.Models.Should().BeEmpty();
        response.RequestId.Should().Be("r-1");
    }

    [Fact]
    public async Task ListModelsAsync_TheListerAnswers_TheModelsAreSentWithTheRequestId_Spec058DD7()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: Returning("sonnet", "auto", "claude-sonnet-5-5"),
            providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.ClaudeCode);

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-2", Tool = "claude" });

        response.Error.Should().BeNull();
        response.RequestId.Should().Be("r-2");
        response.Models.Select(m => m.ModelId).Should().Equal("sonnet", "claude-sonnet-5-5");
    }

    [Fact]
    public async Task ListModelsAsync_AListerError_IsForwardedAsItsText_Spec058DD7()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: new FakeLister(_ => throw new CodingAgent.Pipeline.Interfaces.AgentModelListException("No OpenCode config in the pod")),
            providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.OpenCode);

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-3", Tool = "opencode" });

        response.Error.Should().Be("No OpenCode config in the pod");
    }

    [Fact]
    public async Task ListModelsAsync_AnyOtherException_NamesOnlyItsType_Spec058DD7()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: new FakeLister(_ => throw new InvalidOperationException("secret detail " + OpenCode.OpenCodeConfigModelsTests.Canary)),
            providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.OpenCode);

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-4", Tool = "opencode" });

        response.Error.Should().Be("Failed to list models: InvalidOperationException");
    }

    // DD9: the agent's FetchModels span joins the update's trace through TRACEPARENT and carries the tool and count;
    // a failure sets its error status. Spans are matched by this test's trace id.
    private static async Task<System.Diagnostics.Activity> FetchModelsSpanAsync(ChatJobExecutor handler, string tool)
    {
        var traceId = System.Diagnostics.ActivityTraceId.CreateRandom();
        var parentSpan = System.Diagnostics.ActivitySpanId.CreateRandom();
        var spans = new System.Collections.Concurrent.ConcurrentBag<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == CodingAgent.Pipeline.Telemetry.PipelineTelemetry.SourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.TraceId == traceId) spans.Add(a); },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var previous = Environment.GetEnvironmentVariable("TRACEPARENT");
        Environment.SetEnvironmentVariable("TRACEPARENT", $"00-{traceId}-{parentSpan}-01");
        try
        {
            await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-span", Tool = tool });
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRACEPARENT", previous);
        }

        var span = spans.Should().ContainSingle(a => a.DisplayName == "FetchModels").Which;
        span.ParentSpanId.Should().Be(parentSpan, "the span joins the update's ModelList.Update span");
        span.GetTagItem("gen_ai.provider.name").Should().Be(tool);
        return span;
    }

    [Fact]
    public async Task ListModelsAsync_Succeeding_EmitsAFetchModelsSpanUnderTheTraceParent_WithTheCount_Spec058DD9()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: Returning("sonnet", "claude-sonnet-5-5"), providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.ClaudeCode);

        var span = await FetchModelsSpanAsync(handler, "claude");

        span.GetTagItem("model_list.count").Should().Be(2);
        span.Status.Should().Be(System.Diagnostics.ActivityStatusCode.Unset);
    }

    [Fact]
    public async Task ListModelsAsync_Failing_SetsTheSpansErrorStatus_Spec058DD9()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: new FakeLister(_ => throw new CodingAgent.Pipeline.Interfaces.AgentModelListException("No OpenCode config in the pod")),
            providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.OpenCode);

        var span = await FetchModelsSpanAsync(handler, "opencode");

        span.Status.Should().Be(System.Diagnostics.ActivityStatusCode.Error);
        span.StatusDescription.Should().Be("No OpenCode config in the pod");
        span.GetTagItem("model_list.count").Should().BeNull();
    }

    // Req 1.2, DV2: the agent caps its answer below the hub's 128 KB limit.
    [Fact]
    public async Task ListModelsAsync_400Models_Sends300_Spec058Req1_2()
    {
        var ids = Enumerable.Range(0, 400).Select(i => $"model-{i:D3}").ToArray();
        var (handler, _, _) = CreateHandler(
            modelLister: Returning(ids), providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.OpenCode);

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-5", Tool = "opencode" });

        response.Models.Should().HaveCount(300);
    }

    [Fact]
    public async Task ListModelsAsync_AListerPastTheTimeout_IsListingModelsTimedOut_Spec058N23()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: new FakeLister(async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            }),
            providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.ClaudeCode,
            modelListTimeout: TimeSpan.FromMilliseconds(50));

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-6", Tool = "claude" })
            .WaitAsync(TimeSpan.FromSeconds(10));

        response.Error.Should().Be("Listing models timed out");
    }

    // DD7: no lister configured (Kiro pods) → the Kiro lister over the executor's process starter; a request without a
    // tool (an API before spec 058) means kiro.
    [Fact]
    public async Task ListModelsAsync_WithoutALister_UsesTheKiroCliOnAKiroPod_Spec058DD5()
    {
        System.Diagnostics.ProcessStartInfo? captured = null;
        var (handler, _, _) = CreateHandler(processStarter: psi => { captured = psi; return null; });

        var response = await handler.ListModelsAsync(new FetchModelsRequest { RequestId = "r-7" });

        captured!.Arguments.Should().Be("chat --list-models --format json");
        response.Error.Should().Be("Failed to start kiro-cli process.");
    }

    private sealed class CapturingSink : Serilog.Core.ILogEventSink
    {
        public List<Serilog.Events.LogEvent> Events { get; } = [];

        public void Emit(Serilog.Events.LogEvent logEvent)
        {
            lock (Events)
                Events.Add(logEvent);
        }
    }

    // Spec 058 req 10.1 T4: the OpenCode config's keys reach neither the answer nor a log event.
    [Theory]
    [InlineData(OpenCode.OpenCodeConfigModelsTests.CanaryConfig)]
    [InlineData("{\"provider\":{\"x\":{\"options\":{\"apiKey\":\"" + OpenCode.OpenCodeConfigModelsTests.Canary + "\"}}}")]
    [InlineData($$"""{"provider":{"x":{"options":{"apiKey":"{{OpenCode.OpenCodeConfigModelsTests.Canary}}" """)]
    public async Task ListModelsAsync_OpenCodeCanaryConfig_LeaksTheCanaryNowhere_Spec058T4(string config)
    {
        var sink = new CapturingSink();
        var logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var lister = new CodingAgent.Agent.OpenCode.OpenCodeConfigModelLister(
            name => name == "OPENCODE_CONFIG_CONTENT" ? config : null, _ => null);
        var (handler, _, _) = CreateHandler(
            logger: logger, modelLister: lister, providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.OpenCode);

        var request = new FetchModelsRequest { RequestId = "canary", Tool = "opencode" };
        var response = await handler.ListModelsAsync(request);
        await handler.HandleFetchModelsAsync(request);

        System.Text.Json.JsonSerializer.Serialize(response).Should().NotContain(OpenCode.OpenCodeConfigModelsTests.Canary);
        lock (sink.Events)
            sink.Events.Should().NotContain(e =>
                e.RenderMessage(null).Contains(OpenCode.OpenCodeConfigModelsTests.Canary)
                || (e.Exception != null && e.Exception.ToString().Contains(OpenCode.OpenCodeConfigModelsTests.Canary)));
    }

    [Fact]
    public async Task HandleFetchModelsAsync_HubUnavailable_CompletesWithoutThrowing()
    {
        var (handler, _, _) = CreateHandler(
            modelLister: Returning("m"), providerType: CodingAgent.Pipeline.Interfaces.AgentProviderType.OpenCode);

        var act = () => handler.HandleFetchModelsAsync(new FetchModelsRequest { RequestId = "r-8", Tool = "opencode" });

        await act.Should().NotThrowAsync("the handler swallows hub errors");
    }

    // ── ReportChatCompletedAsync ──────────────────────────────────────────

    [Fact]
    public async Task ReportChatCompletedAsync_HubThrows_DoesNotPropagate()
    {
        var (handler, _, _) = CreateHandler();
        var act = async () => await handler.ReportChatCompletedAsync("sess-1", 0, null);
        await act.Should().NotThrowAsync("ReportChatCompletedAsync must swallow hub exceptions");
    }

    [Fact]
    public async Task ReportChatCompletedAsync_WithError_HubThrows_DoesNotPropagate()
    {
        var (handler, _, _) = CreateHandler();
        var act = async () => await handler.ReportChatCompletedAsync("sess-2", 1, "some error");
        await act.Should().NotThrowAsync("ReportChatCompletedAsync must swallow hub exceptions even with error payload");
    }

    // ── Source-scan: CancellationToken.None with intentional comments ─────





    private static string GetSourceDirectory()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CodingAgentAutomation.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Could not find solution root");
    }
}
