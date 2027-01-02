using AwesomeAssertions;
using Moq;
using KiroCliLib.Core;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Agent;
using CodingAgent.Agent.KiroCli;
using System.Diagnostics;
using System.Globalization;

namespace CodingAgent.Agent.UnitTests;

public class KiroCliAgentProviderTests
{
    private readonly Mock<IKiroCliOrchestrator> _mockOrchestrator;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly Mock<IProcessStarter> _mockProcessStarter;
    private readonly KiroCliAgentProvider _provider;

    public KiroCliAgentProviderTests()
    {
        _mockOrchestrator = new Mock<IKiroCliOrchestrator>();
        _mockLogger = new Mock<Serilog.ILogger>();
        _mockProcessStarter = new Mock<IProcessStarter>();
        // Mock the process starter to return null (simulates "process didn't start" gracefully handled)
        _mockProcessStarter.Setup(p => p.Start(It.IsAny<ProcessStartInfo>())).Returns((Process?)null);
        _provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null,
            "/usr/bin/fake-kiro-cli", AgentEffortLevel.High, _mockProcessStarter.Object);
    }

    // --- EnsureSessionAsync tests ---

    [Fact]
    public async Task EnsureSessionAsync_FirstCall_SendsWarmUpPrompt()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                KiroCliAgentProvider.WarmUpPrompt,
                It.IsAny<string>(), false,
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            KiroCliAgentProvider.WarmUpPrompt,
            "/workspace", false,
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task EnsureSessionAsync_SubsequentCallSamePath_NoOps()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);
        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task EnsureSessionAsync_DifferentPaths_CallsForEach()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        await _provider.EnsureSessionAsync("/workspace-a", CancellationToken.None);
        await _provider.EnsureSessionAsync("/workspace-b", CancellationToken.None);

        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Exactly(2));
    }

    [Fact]
    public async Task EnsureSessionAsync_Failure_LogsWarningAndDoesNotThrow()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("agent crashed"));

        var act = () => _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        await act.Should().NotThrowAsync();
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.IsAny<string>(),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task EnsureSessionAsync_Failure_DoesNotMarkSessionEstablished()
    {
        _mockOrchestrator
            .SetupSequence(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("agent crashed"))
            .ReturnsAsync(0);

        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);
        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Exactly(2));
    }

    [Fact]
    public async Task EnsureSessionAsync_OperationCanceled_Rethrows()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ThrowsAsync(new OperationCanceledException());

        var act = () => _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // --- ExecuteAsync tests ---

    [Fact]
    public async Task ExecuteAsync_DefaultUseResume_UsesEphemeralOrchestrator()
    {
        // When UseResume=false (default), an ephemeral orchestrator is used for parallel safety.
        // The shared orchestrator should NOT be called.
        // The ephemeral orchestrator may fail (no kiro-cli installed in test env) — that's fine,
        // we're only verifying the routing decision (shared mock must NOT be invoked).
        var tempWorkspace = Path.Combine(Path.GetTempPath(), $"kiro-ephemeral-test-{Guid.NewGuid():N}");
        try
        {
            var request = new AgentRequest { Prompt = "test prompt", WorkspacePath = tempWorkspace };
            try
            {
                await _provider.ExecuteAsync(request, CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                // Expected in CI: ephemeral orchestrator can't find kiro-cli binary
            }

            // Ephemeral orchestrator runs independently — shared mock not invoked
            _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Never);
        }
        finally
        {
            try { if (Directory.Exists(tempWorkspace)) Directory.Delete(tempWorkspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExecuteAsync_UseResumeWithoutAMainSession_StartsAFreshSessionOnTheSharedOrchestrator()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        var request = new AgentRequest { Prompt = "follow up", WorkspacePath = "/workspace", UseResume = true };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None);

        result.ExitCode.Should().Be(0);
        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            "follow up", "/workspace", false,
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), null), Times.Once);
    }

    [Fact]
    public async Task EnsureSessionAsync_ConfigurationRefused_ThrowsProviderMisconfigured()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Callback<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, _, onOutput, _, _) =>
                {
                    onOutput?.Invoke("Error: failed to set agent 'x': Internal error (code -32603): Mode 'x' not found");
                })
            .ReturnsAsync(4);
        _mockOrchestrator.Setup(o => o.LastRunRejectedConfiguration).Returns(true);

        var act = () => _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ProviderUnavailableException>();
        ex.Which.Category.Should().Be(AgentErrorCategory.ProviderMisconfigured);
        ex.Which.Message.Should().Contain("Mode 'x' not found");
    }

    [Fact]
    public async Task EnsureSessionAsync_NonZeroWarmUpExit_DoesNotMarkSessionEstablished()
    {
        _mockOrchestrator
            .SetupSequence(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(1)
            .ReturnsAsync(0);

        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);
        await _provider.EnsureSessionAsync("/workspace", CancellationToken.None);

        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Exactly(2));
    }

    [Fact]
    public async Task IsolatedCall_IsCoveredByHealthAndKill_WhileItRuns()
    {
        var ephemeral = new Mock<IKiroCliOrchestrator>();
        var started = new TaskCompletionSource();
        var lastOutput = new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc);
        ephemeral.Setup(o => o.IsExecuting).Returns(true);
        ephemeral.Setup(o => o.LastOutputTime).Returns(lastOutput);
        ephemeral.Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                async (_, _, _, ct, _, _, _) =>
                {
                    started.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                });
        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null, "/usr/bin/fake-kiro-cli", AgentEffortLevel.High,
            _mockProcessStarter.Object)
        { CreateEphemeralOrchestratorWith = _ => ephemeral.Object };
        using var cts = new CancellationTokenSource();

        var run = provider.ExecuteAsync(
            new AgentRequest { Prompt = "review", WorkspacePath = "/workspace", Timeout = TimeSpan.FromMinutes(1) }, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        provider.GetHealthStatus().LastOutputTime.Should().Be(lastOutput);
        await provider.KillAsync();
        ephemeral.Verify(o => o.Kill(), Times.Once);

        await cts.CancelAsync();
        await run.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetHealthStatus_ParallelCalls_ReportsALiveProcessOverOneThatJustExited()
    {
        // The finishing reviewer still counts as executing for a moment, with the newest output.
        var alive = HangingEphemeral(alive: true, lastOutput: new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc), out var aliveStarted);
        var exiting = HangingEphemeral(alive: false, lastOutput: new DateTime(2026, 10, 10, 12, 5, 0, DateTimeKind.Utc), out var exitingStarted);
        var ephemerals = new Queue<IKiroCliOrchestrator>([alive.Object, exiting.Object]);
        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null, "/usr/bin/fake-kiro-cli", AgentEffortLevel.High,
            _mockProcessStarter.Object)
        { CreateEphemeralOrchestratorWith = _ => ephemerals.Dequeue() };
        using var cts = new CancellationTokenSource();
        var review = new AgentRequest { Prompt = "review", WorkspacePath = "/workspace", Timeout = TimeSpan.FromMinutes(1) };

        var runs = new[] { provider.ExecuteAsync(review, cts.Token), provider.ExecuteAsync(review, cts.Token) };
        await Task.WhenAll(aliveStarted, exitingStarted).WaitAsync(TimeSpan.FromSeconds(10));

        var health = provider.GetHealthStatus();
        health.IsProcessAlive.Should().BeTrue();
        health.LastOutputTime.Should().Be(new DateTime(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc));

        await cts.CancelAsync();
        foreach (var run in runs)
            await run.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
    }

    private static Mock<IKiroCliOrchestrator> HangingEphemeral(bool alive, DateTime lastOutput, out Task started)
    {
        var orchestrator = new Mock<IKiroCliOrchestrator>();
        var startedSource = new TaskCompletionSource();
        orchestrator.Setup(o => o.IsExecuting).Returns(true);
        orchestrator.Setup(o => o.IsActiveProcessAlive).Returns(alive);
        orchestrator.Setup(o => o.LastOutputTime).Returns(lastOutput);
        orchestrator.Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                async (_, _, _, ct, _, _, _) =>
                {
                    startedSource.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                });
        started = startedSource.Task;
        return orchestrator;
    }

    [Fact]
    public async Task ExecuteAsync_WithResumeSessionId_PassesToOrchestrator()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        var request = new AgentRequest { Prompt = "fix", WorkspacePath = "/workspace", UseResume = false, ResumeSessionId = "session-abc" };
        await _provider.ExecuteAsync(request, CancellationToken.None);

        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            "fix", "/workspace", false,
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), "session-abc"), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyResumeSessionIdWithNoResume_RunsAsAnIsolatedCall()
    {
        // An empty ID names no session to resume, so the call must run isolated like a null one.
        var ephemeral = new Mock<IKiroCliOrchestrator>();
        ephemeral
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);
        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null,
            "/usr/bin/fake-kiro-cli", AgentEffortLevel.High, _mockProcessStarter.Object)
        {
            CreateEphemeralOrchestratorWith = _ => ephemeral.Object
        };

        var request = new AgentRequest
        {
            Prompt = "review",
            WorkspacePath = "/workspace",
            UseResume = false,
            ResumeSessionId = ""
        };
        await provider.ExecuteAsync(request, CancellationToken.None);

        ephemeral.Verify(o => o.ExecutePromptAsync(
            "review", "/workspace", false,
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), null), Times.Once);
        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_CapturesOutputLines()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Callback<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, _, onOutput, _, _) =>
                {
                    onOutput?.Invoke("line 1");
                    onOutput?.Invoke("line 2");
                    onOutput?.Invoke("line 3");
                })
            .ReturnsAsync(0);

        var externalLines = new List<string>();
        var request = new AgentRequest { Prompt = "test", WorkspacePath = "/ws", UseResume = true };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None, line => externalLines.Add(line));

        result.OutputLines.Should().BeEquivalentTo(["line 1", "line 2", "line 3"]);
        externalLines.Should().BeEquivalentTo(["line 1", "line 2", "line 3"]);
    }

    [Fact]
    public async Task ExecuteAsync_NonZeroExitCode_ReportsCorrectly()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(1);

        var request = new AgentRequest { Prompt = "fail", WorkspacePath = "/ws", UseResume = true };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None);

        result.ExitCode.Should().Be(1);
        result.Success.Should().BeFalse();
    }

    // --- KillAsync tests ---

    [Fact]
    public async Task KillAsync_DelegatesToOrchestrator()
    {
        await _provider.KillAsync();

        _mockOrchestrator.Verify(o => o.Kill(), Times.Once);
    }

    [Fact]
    public async Task KillAsync_NoOpWhenNoProcess()
    {
        var act = () => _provider.KillAsync();
        await act.Should().NotThrowAsync();
    }

    // --- Model configuration tests ---

    [Fact]
    public void Model_WhenNotProvided_ReturnsNull()
    {
        _provider.Model.Should().BeNull();
    }

    [Fact]
    public void Model_WhenProvided_ReturnsConfiguredValue()
    {
        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, model: "claude-sonnet-4.6",
            "/usr/bin/fake-kiro-cli", AgentEffortLevel.High, _mockProcessStarter.Object);
        provider.Model.Should().Be("claude-sonnet-4.6");
    }

    [Theory]
    [InlineData(AgentEffortLevel.Auto, null)]
    [InlineData(AgentEffortLevel.Low, "low")]
    [InlineData(AgentEffortLevel.Medium, "medium")]
    [InlineData(AgentEffortLevel.High, "high")]
    [InlineData(AgentEffortLevel.XHigh, "high")] // kiro-cli 2.29 has no xhigh
    [InlineData(AgentEffortLevel.Max, "max")]
    public void CreateRunConfiguration_PassesTheEffortKiroAccepts(AgentEffortLevel effort, string? expected)
    {
        KiroCliAgentProvider.CreateRunConfiguration("/usr/bin/fake-kiro-cli", "claude-sonnet-4.6", null, effort)
            .Effort.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("auto", null)]
    [InlineData("AUTO", null)]
    [InlineData(" auto ", null)]
    [InlineData(" claude-sonnet-4.6 ", "claude-sonnet-4.6")]
    public void CreateRunConfiguration_PassesOnlyAModelTheOperatorChose(string? model, string? expected)
    {
        KiroCliAgentProvider.CreateRunConfiguration("/usr/bin/fake-kiro-cli", model, null)
            .Model.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("default", null)] // the provider form's old pre-fill: kiro-cli 2.29 knows no such agent
    [InlineData(" Default ", null)]
    [InlineData(" reviewer ", "reviewer")]
    public void CreateRunConfiguration_PassesOnlyAnAgentTheOperatorChose(string? agentName, string? expected)
    {
        KiroCliAgentProvider.CreateRunConfiguration("/usr/bin/fake-kiro-cli", null, agentName)
            .AgentName.Should().Be(expected);
    }

    [Fact]
    public async Task ExecuteAsync_WithEffortOverride_EphemeralOrchestratorUsesOverrideEffort()
    {
        // Provider is configured with Max; Phase 2 request carries EffortOverride = High.
        // The ephemeral orchestrator must be constructed with High, not Max.
        KiroCliLib.Configuration.Configuration? capturedConfig = null;
        var ephemeralMock = new Mock<IKiroCliOrchestrator>();
        ephemeralMock
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        var providerWithMax = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null,
            "/usr/bin/fake-kiro-cli", AgentEffortLevel.Max, _mockProcessStarter.Object)
        {
            CreateEphemeralOrchestratorWith = config =>
            {
                capturedConfig = config;
                return ephemeralMock.Object;
            }
        };

        var tempWorkspace = Path.Combine(Path.GetTempPath(), $"kiro-effort-override-{Guid.NewGuid():N}");
        try
        {
            var request = new AgentRequest
            {
                Prompt = "aggregate",
                WorkspacePath = tempWorkspace,
                EffortOverride = AgentEffortLevel.High
            };
            await providerWithMax.ExecuteAsync(request, CancellationToken.None);
        }
        finally
        {
            try { if (Directory.Exists(tempWorkspace)) Directory.Delete(tempWorkspace, recursive: true); } catch { }
        }

        capturedConfig.Should().NotBeNull("ephemeral orchestrator must be created for an isolated call");
        capturedConfig!.Effort.Should().Be("high",
            "EffortOverride = High must override the provider's Max effort for this call");
    }

    // --- ExecuteAsync: light tier ---

    /// <summary>
    /// Runs <paramref name="request"/> on a provider configured with the route's model and effort and the given light
    /// values, and returns the configuration of the ephemeral orchestrator the call created, or null when it created none.
    /// </summary>
    private async Task<KiroCliLib.Configuration.Configuration?> ExecuteAndCaptureEphemeralConfigAsync(
        AgentRequest request,
        string? lightModel = null,
        AgentEffortLevel? lightEffort = null,
        string? routeModel = "route-model",
        AgentEffortLevel routeEffort = AgentEffortLevel.High)
    {
        KiroCliLib.Configuration.Configuration? capturedConfig = null;
        var ephemeralMock = new Mock<IKiroCliOrchestrator>();
        ephemeralMock
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);

        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, routeModel,
            "/usr/bin/fake-kiro-cli", routeEffort, _mockProcessStarter.Object,
            lightModel: lightModel, lightEffort: lightEffort)
        {
            CreateEphemeralOrchestratorWith = config =>
            {
                capturedConfig = config;
                return ephemeralMock.Object;
            }
        };

        await provider.ExecuteAsync(request, CancellationToken.None);
        return capturedConfig;
    }

    private static AgentRequest LightRequest(
        bool useLightTier = true, bool useResume = false, string? resumeSessionId = null, AgentEffortLevel? effortOverride = null) => new()
        {
            Prompt = "describe the change",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"kiro-light-{Guid.NewGuid():N}"),
            UseLightTier = useLightTier,
            UseResume = useResume,
            ResumeSessionId = resumeSessionId,
            EffortOverride = effortOverride,
        };

    [Fact]
    public async Task LightCall_UsesLightModelAndEffort()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(LightRequest(), lightModel: "haiku", lightEffort: AgentEffortLevel.Low);

        config.Should().NotBeNull();
        config!.Model.Should().Be("haiku");
        config.Effort.Should().Be("low");
    }

    [Fact]
    public async Task LightFlagOnResumedCall_IsIgnored()
    {
        var resumed = await ExecuteAndCaptureEphemeralConfigAsync(
            LightRequest(useResume: true), lightModel: "haiku", lightEffort: AgentEffortLevel.Low);
        var byId = await ExecuteAndCaptureEphemeralConfigAsync(
            LightRequest(resumeSessionId: "session-1"), lightModel: "haiku", lightEffort: AgentEffortLevel.Low);

        resumed.Should().BeNull("a resumed call runs on the shared orchestrator, which keeps the route's model and effort");
        byId.Should().BeNull();
        _mockOrchestrator.Verify(o => o.ExecutePromptAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()), Times.Exactly(2));
    }

    [Fact]
    public async Task LightCall_EffortOverrideWins()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(
            LightRequest(effortOverride: AgentEffortLevel.Max), lightModel: "haiku", lightEffort: AgentEffortLevel.Low);

        config!.Effort.Should().Be("max");
        config.Model.Should().Be("haiku");
    }

    [Fact]
    public async Task LightCall_UnsetValues_UseTheRoutes()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(LightRequest());

        config!.Model.Should().Be("route-model");
        config.Effort.Should().Be("high");
    }

    [Fact]
    public async Task LightCall_OnlyTheLightModelSet_KeepsTheRoutesEffort()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(LightRequest(), lightModel: "haiku");

        config!.Model.Should().Be("haiku");
        config.Effort.Should().Be("high");
    }

    [Fact]
    public async Task LightCall_OnlyTheLightEffortSet_KeepsTheRoutesModel()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(LightRequest(), lightEffort: AgentEffortLevel.Medium);

        config!.Model.Should().Be("route-model");
        config.Effort.Should().Be("medium");
    }

    [Fact]
    public async Task LightCall_LightEffortAuto_LeavesTheEffortToTheCli_NotTheRoutes()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(LightRequest(), lightEffort: AgentEffortLevel.Auto);

        config!.Effort.Should().BeNull();
    }

    [Fact]
    public async Task LightCall_LightEffortXHigh_RunsAtHigh_BecauseKiroHasNoXHigh()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(
            LightRequest(), lightEffort: AgentEffortLevel.XHigh, routeEffort: AgentEffortLevel.Low);

        config!.Effort.Should().Be("high");
    }

    [Fact]
    public async Task LightCall_LightModelAuto_LeavesTheModelToTheCli_NotTheRoutes()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(LightRequest(), lightModel: "auto");

        config!.Model.Should().BeNull();
    }

    [Fact]
    public async Task NoLightFlag_IgnoresTheLightValues()
    {
        var config = await ExecuteAndCaptureEphemeralConfigAsync(
            LightRequest(useLightTier: false), lightModel: "haiku", lightEffort: AgentEffortLevel.Low);

        config!.Model.Should().Be("route-model");
        config.Effort.Should().Be("high");
    }

    [Fact]
    public void LightProperties_DescribeTheLightTier_AndAreNullWhenUnset()
    {
        var light = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, "route-model", "/usr/bin/fake-kiro-cli", AgentEffortLevel.High,
            _mockProcessStarter.Object, lightModel: "haiku", lightEffort: AgentEffortLevel.Low);
        var publicCtor = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, "route-model", "/usr/bin/fake-kiro-cli", AgentEffortLevel.High,
            lightModel: "haiku", lightEffort: AgentEffortLevel.Low);

        light.LightModel.Should().Be("haiku");
        light.LightEffort.Should().Be(AgentEffortLevel.Low);
        light.Model.Should().Be("route-model", "the route's model is unchanged");
        publicCtor.LightModel.Should().Be("haiku");
        publicCtor.LightEffort.Should().Be(AgentEffortLevel.Low);
        _provider.LightModel.Should().BeNull();
        _provider.LightEffort.Should().BeNull();
    }

    // --- ExecuteAsync: configuration the CLI refuses ---

    [Theory]
    [InlineData(true, AgentErrorCategory.ProviderMisconfigured)]
    [InlineData(false, AgentErrorCategory.None)]
    public async Task ExecuteAsync_ReportsAConfigurationTheCliRefused(bool rejected, AgentErrorCategory expected)
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(4);
        _mockOrchestrator.Setup(o => o.LastRunRejectedConfiguration).Returns(rejected);

        var result = await _provider.ExecuteAsync(
            new AgentRequest { Prompt = "analyse", WorkspacePath = "/ws", Timeout = TimeSpan.FromMinutes(1), UseResume = true },
            CancellationToken.None);

        result.ExitCode.Should().Be(4);
        result.ErrorCategory.Should().Be(expected);
    }

    // Spec 056 req 5.2 (task 3.1): the monthly usage limit pauses Kiro; throttling is transient.
    [Theory]
    [InlineData("error: The monthly usage limit has been reached", false, AgentErrorCategory.ProviderQuotaExhausted)]
    [InlineData(null, true, AgentErrorCategory.ProviderRateLimit)]
    [InlineData(null, false, AgentErrorCategory.None)]
    public async Task ExecuteAsync_MapsTheQuotaLineAndThrottling(string? quotaLine, bool throttled, AgentErrorCategory expected)
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(1);
        _mockOrchestrator.Setup(o => o.LastRunQuotaExhausted).Returns(quotaLine);
        _mockOrchestrator.Setup(o => o.LastRunRateLimited).Returns(throttled);

        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null, "/usr/bin/fake-kiro-cli", AgentEffortLevel.High, _mockProcessStarter.Object)
        {
            Time = new FixedTime(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero))
        };

        var result = await provider.ExecuteAsync(
            new AgentRequest { Prompt = "analyse", WorkspacePath = "/ws", Timeout = TimeSpan.FromMinutes(1), UseResume = true },
            CancellationToken.None);

        result.ErrorCategory.Should().Be(expected);
        if (quotaLine is null)
            result.ProviderFailure.Should().BeNull();
        else
            result.ProviderFailure.Should().Be(new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), quotaLine));
    }

    [Theory]
    [InlineData("2026-12-18T09:00:00Z", "2027-01-01T00:00:00Z")]
    [InlineData("2026-01-31T23:59:59Z", "2026-02-01T00:00:00Z")]
    [InlineData("2026-12-01T00:00:00Z", "2027-01-01T00:00:00Z")]
    [InlineData("2026-03-01T00:30:00+02:00", "2026-03-01T00:00:00Z")]
    public void NextMonthlyReset_IsTheFirstOfTheNextMonthAtMidnightUtc(string now, string expected)
    {
        var result = KiroCliAgentProvider.NextMonthlyReset(
            DateTimeOffset.Parse(now, CultureInfo.InvariantCulture));

        result.Should().Be(DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture));
    }

    // --- ExecuteAsync timeout tests ---

    [Fact]
    public async Task ExecuteAsync_Timeout_ReturnsExitCode124()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                async (_, _, _, ct, _, _, _) =>
                {
                    // Simulate a long-running operation that exceeds the timeout
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0; // Never reached
                });

        var request = new AgentRequest
        {
            Prompt = "slow prompt",
            WorkspacePath = "/ws",
            Timeout = TimeSpan.FromMilliseconds(50),
            UseResume = true // Use shared orchestrator path so mock handles the call
        };

        var result = await _provider.ExecuteAsync(request, CancellationToken.None);

        result.ExitCode.Should().Be(124);
        result.Success.Should().BeFalse();
    }

    // --- ExecuteAsync ANSI stripping tests ---

    [Fact]
    public async Task ExecuteAsync_StripsAnsiEscapeSequences_FromOutputLines()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Callback<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                (_, _, _, _, onOutput, _, _) =>
                {
                    onOutput?.Invoke("\x1b[31mError:\x1b[0m something failed");
                    onOutput?.Invoke("\x1b[1;32mSuccess\x1b[0m");
                    onOutput?.Invoke("plain text no ansi");
                })
            .ReturnsAsync(0);

        var externalLines = new List<string>();
        var request = new AgentRequest { Prompt = "test", WorkspacePath = "/ws", UseResume = true };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None, line => externalLines.Add(line));

        result.OutputLines.Should().BeEquivalentTo(["Error: something failed", "Success", "plain text no ansi"]);
        externalLines.Should().BeEquivalentTo(["Error: something failed", "Success", "plain text no ansi"]);
        // Verify no ANSI sequences remain
        foreach (var line in result.OutputLines)
        {
            line.Should().NotContain("\x1b[");
        }
    }

    // --- Context peak from the session file ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_WhenTheCallWritesASessionFile_ShouldReportItsContextPeakAndWindow(bool useResume)
    {
        var sessions = Path.Combine(Path.GetTempPath(), "kiro-sessions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessions);
        // Runs pass a relative workspace (./workspaces/<runId>); kiro-cli records its absolute working directory.
        const string relativeWorkspace = "./workspaces/run-1";
        try
        {
            _mockOrchestrator
                .Setup(o => o.ExecutePromptAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                    It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
                .Callback(() => File.WriteAllText(Path.Combine(sessions, "s1.json"),
                    KiroSessionContextTests.Session(Path.GetFullPath(relativeWorkspace), 200_000, "s1",
                        KiroSessionContextTests.Turn(DateTimeOffset.UtcNow.AddSeconds(1), 40))))
                .ReturnsAsync(0);
            var provider = new KiroCliAgentProvider(
                _mockOrchestrator.Object, _mockLogger.Object, null,
                "/usr/bin/fake-kiro-cli", AgentEffortLevel.High, _mockProcessStarter.Object)
            {
                SessionsDirectory = sessions,
                CreateEphemeralOrchestratorWith = _ => _mockOrchestrator.Object
            };

            var result = await provider.ExecuteAsync(
                new AgentRequest { Prompt = "test", WorkspacePath = relativeWorkspace, UseResume = useResume },
                CancellationToken.None);

            result.UsageDetails.Should().NotBeNull();
            result.UsageDetails!.PeakContextTokens.Should().Be(80_000);
            result.UsageDetails.ContextWindowTokens.Should().Be(200_000);
            result.Usage.Should().BeNull("kiro-cli reports no token counts");
        }
        finally
        {
            Directory.Delete(sessions, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WithoutSessionFiles_ShouldReportNoUsageDetails()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);
        var provider = new KiroCliAgentProvider(
            _mockOrchestrator.Object, _mockLogger.Object, null,
            "/usr/bin/fake-kiro-cli", AgentEffortLevel.High, _mockProcessStarter.Object)
        {
            SessionsDirectory = Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N"))
        };

        var result = await provider.ExecuteAsync(
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws", UseResume = true }, CancellationToken.None);

        result.UsageDetails.Should().BeNull();
    }

    // --- ToolCalls mapping tests ---

    [Fact]
    public async Task ExecuteAsync_ToolCalls_MapsFailedToFailedUnknown()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);
        _mockOrchestrator
            .Setup(o => o.LastRunToolCalls)
            .Returns(new Dictionary<string, KiroToolCallCount> { ["sonarqube/get_issues"] = new KiroToolCallCount(3, 1) });

        var request = new AgentRequest { Prompt = "test", WorkspacePath = "/ws", UseResume = true };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None);

        result.ToolCalls.Should().NotBeNull();
        result.ToolCalls!.Should().ContainKey("sonarqube/get_issues");
        result.ToolCalls["sonarqube/get_issues"].Calls.Should().Be(3);
        result.ToolCalls["sonarqube/get_issues"].FailedUnknown.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_ToolCalls_IsNullWhenCounterIsEmpty()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);
        _mockOrchestrator
            .Setup(o => o.LastRunToolCalls)
            .Returns(new Dictionary<string, KiroToolCallCount>());

        var request = new AgentRequest { Prompt = "test", WorkspacePath = "/ws", UseResume = true };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None);

        result.ToolCalls.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_LogsMcpCallFailedWarning_OncePerFailedCall()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .ReturnsAsync(0);
        // Calls=3, Failed=2 → expect exactly 2 Warning log entries for MCP failure.
        _mockOrchestrator
            .Setup(o => o.LastRunToolCalls)
            .Returns(new Dictionary<string, KiroToolCallCount> { ["sonarqube/get_issues"] = new KiroToolCallCount(3, 2) });

        var request = new AgentRequest { Prompt = "test", WorkspacePath = "/ws", UseResume = true };
        await _provider.ExecuteAsync(request, CancellationToken.None);

        // Verify the correct server ("sonarqube") and tool ("get_issues") are passed, not just the count.
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<string>(),
            It.Is<object>(v => v.Equals("sonarqube")),
            It.Is<object>(v => v.Equals("get_issues")),
            It.IsAny<object>(), It.IsAny<object>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ExecuteAsync_Timeout_ToolCallsIsSetFromOrchestratorAtTimeoutTime()
    {
        _mockOrchestrator
            .Setup(o => o.ExecutePromptAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<Func<string, Task>?>(), It.IsAny<string?>()))
            .Returns<string, string, bool, CancellationToken, Func<string, Task>?, string?, IReadOnlyDictionary<string, string>?>(
                async (_, _, _, ct, _, _, _) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                });
        _mockOrchestrator
            .Setup(o => o.LastRunToolCalls)
            .Returns(new Dictionary<string, KiroToolCallCount> { ["sonarqube/a"] = new KiroToolCallCount(1, 0) });

        var request = new AgentRequest
        {
            Prompt = "slow",
            WorkspacePath = "/ws",
            Timeout = TimeSpan.FromMilliseconds(50),
            UseResume = true
        };
        var result = await _provider.ExecuteAsync(request, CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Timeout);
        result.ToolCalls.Should().NotBeNull();
        result.ToolCalls!.Should().ContainKey("sonarqube/a");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
