using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="PipelineCleanup"/>.
/// Validates cleanup logic: CTS disposal, secret clearing, workspace deletion, reporter disposal.
/// </summary>
public class PipelineCleanupTests : IAsyncDisposable
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly HubConnection _connection;
    private readonly OutputBatcher _batcher = new();

    public PipelineCleanupTests()
    {
        _connection = CreateDisconnectedHubConnection();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await _batcher.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private PipelineSignalRReporter CreateReporter(PipelineRun run)
    {
        return new PipelineReporterFactory(_mockLogger.Object)
            .Create(() => _connection, _batcher, run.RunId, run, null);
    }

    private static PipelineRun CreateRun(PipelineStep currentStep = PipelineStep.Created)
    {
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = "test-run",
            IssueIdentifier = "test/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            AgentId = "test-agent"
        });
        run.CurrentStep = currentStep;
        return run;
    }

    [Fact]
    public async Task RunAsync_DisposesLocalCts()
    {
        var run = CreateRun();
        var reporter = CreateReporter(run);
        using var cts = new CancellationTokenSource();

        await PipelineCleanup.RunAsync(cts, null, run, reporter, _mockLogger.Object);

        // After disposal, accessing the Token should throw ObjectDisposedException
        var act = () => cts.Token;
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task RunAsync_NullCts_DoesNotThrow()
    {
        var run = CreateRun();
        var reporter = CreateReporter(run);

        var act = () => PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RunAsync_WithInjectedSecrets_DoesNotModifyProcessEnvironment()
    {
        // After issue #1913, PipelineCleanup no longer clears environment variables.
        // Secrets are passed per-process via ProcessStartInfo.Environment and are
        // never set on the parent process environment. This test verifies that:
        // 1. PipelineCleanup.RunAsync completes without throwing.
        // 2. A sentinel env var is NOT touched by the cleanup (no longer cleared).
        var run = CreateRun();
        var reporter = CreateReporter(run);
        var uniqueKey = $"TEST_SENTINEL_{Guid.NewGuid():N}";

        // Set a sentinel env var to verify cleanup does NOT touch it
        Environment.SetEnvironmentVariable(uniqueKey, "sentinel-value");

        var stepContext = new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration(),
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = Mock.Of<IPipelineCallbacks>(),
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_mockLogger.Object),
            Logger = _mockLogger.Object
        };
        // InjectedSecrets is for masking only — no env var side effects
        stepContext.InjectedSecrets = new Dictionary<string, string> { [uniqueKey] = "sentinel-value" };

        try
        {
            await PipelineCleanup.RunAsync(null, stepContext, run, reporter, _mockLogger.Object);

            // The sentinel env var should still be set — cleanup no longer clears it
            Environment.GetEnvironmentVariable(uniqueKey).Should().Be("sentinel-value");
        }
        finally
        {
            Environment.SetEnvironmentVariable(uniqueKey, null);
        }
    }

    [Fact]
    public async Task RunAsync_NullStepContext_DoesNotThrow()
    {
        var run = CreateRun();
        var reporter = CreateReporter(run);

        var act = () => PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(PipelineStep.Completed)]
    [InlineData(PipelineStep.Failed)]
    [InlineData(PipelineStep.Cancelled)]
    public async Task RunAsync_TerminalStep_DeletesWorkspaceDirectory(PipelineStep step)
    {
        var run = CreateRun(step);
        var tempDir = Path.Combine(Path.GetTempPath(), $"cleanup-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        run.WorkspacePath = tempDir;

        var reporter = CreateReporter(run);

        await PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        Directory.Exists(tempDir).Should().BeFalse();
    }

    [Theory]
    [InlineData(PipelineStep.Created)]
    [InlineData(PipelineStep.AnalyzingCode)]
    [InlineData(PipelineStep.GeneratingCode)]
    public async Task RunAsync_NonTerminalStep_DoesNotDeleteWorkspace(PipelineStep step)
    {
        var run = CreateRun(step);
        var tempDir = Path.Combine(Path.GetTempPath(), $"cleanup-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        run.WorkspacePath = tempDir;

        var reporter = CreateReporter(run);

        try
        {
            await PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

            Directory.Exists(tempDir).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WorkspaceDeletionFails_LogsWarningAndContinues()
    {
        // TODO: This test does not exercise the deletion failure path. The workspace path
        // doesn't exist so Directory.Exists() returns false and deletion is never attempted.
        // Use a real temp directory with locked files or mock the filesystem to test the catch block.
        var run = CreateRun(PipelineStep.Completed);
        run.WorkspacePath = "/nonexistent/path/that/does/not/exist";

        var reporter = CreateReporter(run);

        // Should not throw — workspace path doesn't exist, so the condition short-circuits
        var act = () => PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RunAsync_DisposesReporter()
    {
        var run = CreateRun();
        var reporter = CreateReporter(run);

        await PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        // Verify DisposeAsync() was called: _disposed is set to 1 via Interlocked.Exchange in DisposeAsync().
        // A second DisposeAsync() call returns early when _disposed == 1, so this round-trip
        // confirms the first disposal already happened.
        var disposedField = typeof(PipelineSignalRReporter)
            .GetField("_disposed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        disposedField.Should().NotBeNull("_disposed field must exist on PipelineSignalRReporter");
        var disposedValue = (int)disposedField!.GetValue(reporter)!;
        disposedValue.Should().Be(1, "DisposeAsync() sets _disposed to 1 via Interlocked.Exchange");
    }

    [Fact]
    public async Task RunAsync_EmptyWorkspacePath_DoesNotAttemptDeletion()
    {
        var run = CreateRun(PipelineStep.Completed);
        run.WorkspacePath = "";

        var reporter = CreateReporter(run);

        var act = () => PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RunAsync_EmitsPrePrCleanupSpan()
    {
        // Verify that PipelineCleanup.RunAsync emits a PrePrCleanup span nested under any ambient span.
        var activities = new List<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == CodingAgent.Pipeline.Telemetry.PipelineTelemetry.SourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => activities.Add(a)
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        var run = CreateRun();
        var reporter = CreateReporter(run);

        // Start a parent span to simulate the ExecutePipeline context.
        using var execSpan = CodingAgent.Pipeline.Telemetry.PipelineTelemetry.ActivitySource
            .StartActivity("ExecutePipeline");

        await PipelineCleanup.RunAsync(null, null, run, reporter, _mockLogger.Object);

        activities.Should().Contain(a => a.DisplayName == "PrePrCleanup",
            "PipelineCleanup.RunAsync must emit a PrePrCleanup span");
        var cleanupSpan = activities.First(a => a.DisplayName == "PrePrCleanup");
        cleanupSpan.GetTagItem("pipeline.run_id").Should().Be(run.RunId);
    }

    private static HubConnection CreateDisconnectedHubConnection()
    {
        return new HubConnectionBuilder()
            .WithUrl($"http://localhost{HubRoutes.Agent}", options =>
            {
                options.HttpMessageHandlerFactory = _ => new NoOpHandler();
            })
            .Build();
    }

    private sealed class NoOpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }
}
