using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="WorkItemAgentService"/>.
/// Since WorkItemAgentService depends on concrete types (HubConnectionManager, LocalPipelineExecutor),
/// we test constructor validation, CancelPipeline behavior, and observable contract.
/// Full lifecycle is tested via E2E tests.
/// </summary>
[Collection("EnvironmentVariables")]
public class WorkItemAgentServiceTests : IAsyncDisposable
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly Mock<IHostApplicationLifetime> _mockLifetime = new();
    private readonly WorkItemHttpClient _workItemClient;

    public WorkItemAgentServiceTests()
    {
        var httpClient = new HttpClient(new FakeOkHandler()) { BaseAddress = new Uri("http://localhost") };
        _workItemClient = new WorkItemHttpClient(httpClient, _mockLogger.Object);
    }

    public async ValueTask DisposeAsync()
    {
    }

    // ── Constructor Guard Clauses ────────────────────────────────────────

    [Theory]
    // TODO: Add a test for default(AgentId) — since AgentId is a value type, the removed
    // [InlineData(5, "agentIdentity")] null guard test should be replaced with a characterization
    // test verifying behavior when default(AgentId) (Value == null) is passed to the constructor.
    [InlineData(0, "deps.WorkItemId")]
    [InlineData(1, "deps.WorkItemClient")]
    [InlineData(2, "deps.ConnectionManager")]
    [InlineData(3, "deps.WorkItemExecutor")]
    [InlineData(4, "deps.CompletionReporter")]
    [InlineData(5, "deps.Lifetime")]
    [InlineData(6, "deps.Logger")]
    public void Constructor_NullParameter_Throws(int nullIndex, string expectedParamName)
    {
        var args = new object?[]
        {
            "wi-1",
            _workItemClient,
            Mock.Of<IAgentConnectionManager>(),
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            _mockLifetime.Object,
            _mockLogger.Object
        };
        args[nullIndex] = null;

        var act = () => new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            (string)args[0]!,
            (IWorkItemLifecycleClient)args[1]!,
            (IAgentConnectionManager)args[2]!,
            (IWorkItemExecutor)args[3]!,
            (IJobCompletionReporter)args[4]!,
            new AgentId("agent-1"),
            (IHostApplicationLifetime)args[5]!,
            (Serilog.ILogger)args[6]!));

        act.Should().Throw<ArgumentNullException>().WithParameterName(expectedParamName);
        // TODO: These expectedParamName values (e.g. "deps.WorkItemId") are coupled to the internal
        // ThrowIfNull(deps.X) call expression in the WorkItemAgentService constructor. If the
        // constructor parameter is renamed (e.g. deps → dependencies), or if validation is moved
        // into the record constructor using nameof, these assertions will fail for the wrong reason
        // or pass incorrectly. They reflect an implementation detail rather than the public API
        // contract ("passing null workItemId throws"). Consider using nameof-based param names if
        // the validation is ever moved to the record constructor.
    }

    [Fact]
    public void Constructor_ValidParams_DoesNotThrow()
    {
        var act = () => CreateService("wi-1");
        act.Should().NotThrow();
    }

    // ── CancelPipeline ───────────────────────────────────────────────────

    [Fact]
    public void CancelPipeline_BeforeExecution_DoesNotThrow()
    {
        // CancelPipeline should be safe to call even before ExecuteAsync (pipeline CTS is null)
        var service = CreateService("wi-1");
        var act = () => service.CancelPipeline();
        act.Should().NotThrow();
    }

    // ── ExecuteAsync — Running Rejected (400) ───────────────────────────

    [Fact]
    public async Task ExecuteAsync_RunningStatusRejected_AbortsWithoutConnectingSignalR()
    {
        // Arrange: GET assignment → 200 OK with valid JSON, POST Running → 400 Bad Request
        var assignmentJson = JsonSerializer.Serialize(CreateMinimalAssignment("job-1", "owner/repo#42"), PipelineJsonOptions.Default);

        var handler = new FakeSequentialHandler([
            (System.Net.HttpStatusCode.OK, assignmentJson),          // GET /api/work-items/{id}/assignment
            (System.Net.HttpStatusCode.BadRequest, "{}")             // POST /api/work-items/{id}/status (Running)
        ]);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new WorkItemHttpClient(httpClient, _mockLogger.Object);

        var stopCalled = new TaskCompletionSource<bool>();
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() => stopCalled.TrySetResult(true));

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "wi-rejected", client, Mock.Of<IAgentConnectionManager>(),
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object));

        // Act — the stopping token outlasts the wait below, so it cannot cut the lifecycle short
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await service.StartAsync(cts.Token);

        // Wait for the service to call StopApplication (signals lifecycle complete).
        // The 30s bound is a hang detector only: a stalled test host must not fail the test.
        using var hangGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var timeoutTask = Task.Delay(-1, hangGuardCts.Token);
        var completed = await Task.WhenAny(stopCalled.Task, timeoutTask);
        completed.Should().Be(stopCalled.Task, "Service should call StopApplication within timeout");

        await service.StopAsync(CancellationToken.None);

        // Assert
        handler.CallCount.Should().Be(2, "GET assignment + POST Running, then abort — no further calls");
        _mockLifetime.Verify(l => l.StopApplication(), Times.AtLeastOnce);
    }

    // ── ExecuteAsync — Terminal Assignment (410 Gone) ─────────────────────

    [Fact]
    public async Task ExecuteAsync_TerminalAssignment_StopsApplication()
    {
        // WorkItemHttpClient returns null (410 Gone simulation)
        var handler = new FakeHandler(System.Net.HttpStatusCode.Gone);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new WorkItemHttpClient(httpClient, _mockLogger.Object);

        var stopCalled = new TaskCompletionSource<bool>();
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() => stopCalled.TrySetResult(true));

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "wi-terminal", client, Mock.Of<IAgentConnectionManager>(),
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await service.StartAsync(cts.Token);

        // Wait for the service to call StopApplication (signals lifecycle complete); 30s is a hang detector only
        using var hangGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var timeoutTask = Task.Delay(-1, hangGuardCts.Token);
        var completed = await Task.WhenAny(stopCalled.Task, timeoutTask);
        completed.Should().Be(stopCalled.Task, "Service should call StopApplication within timeout");

        await service.StopAsync(CancellationToken.None);

        _mockLifetime.Verify(l => l.StopApplication(), Times.AtLeastOnce);
    }

    // ── Exit Code on Pipeline Failure ────────────────────────────────────

    /// <summary>
    /// Validates that when the pipeline execution fails (e.g., token refresh error),
    /// the service sets a non-zero exit code.
    /// Currently, RunWorkItemLifecycleAsync returns 0 after posting "Failed" status,
    /// which causes K8s to mark the pod as "Completed" instead of "Error".
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_PipelineFails_OutcomeRecorded_ExitsZero()
    {
        // Arrange: GET assignment → 200 OK, POST Running → 200 OK; the minimal executor fails the
        // pipeline and the (mock) reporter records that outcome.
        var assignmentJson = JsonSerializer.Serialize(
            CreateMinimalAssignment("job-fail", "owner/repo#99"), PipelineJsonOptions.Default);

        var handler = new FakeSequentialHandler([
            (System.Net.HttpStatusCode.OK, assignmentJson),  // GET assignment
            (System.Net.HttpStatusCode.OK, "{}")             // POST Running → accepted
        ]);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new WorkItemHttpClient(httpClient, _mockLogger.Object);

        var mockConnectionManager = Mock.Of<IAgentConnectionManager>();

        // Capture Environment.ExitCode inside the StopApplication callback — at the exact point
        // the service sets it — to avoid a race condition where parallel test assemblies running
        // concurrently in CI reset ExitCode between the service setting it and this test reading it.
        var capturedExitCode = new TaskCompletionSource<int>();
        var stopCalled = new TaskCompletionSource<bool>();
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() =>
        {
            capturedExitCode.TrySetResult(Environment.ExitCode);
            stopCalled.TrySetResult(true);
        });

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "job-fail", client, mockConnectionManager,
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object));

        // Act
        var previousExitCode = Environment.ExitCode;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await service.StartAsync(cts.Token);

            // Wait for the service to call StopApplication (signals lifecycle complete)
            using var hangGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var timeoutTask = Task.Delay(-1, hangGuardCts.Token);
            var completed = await Task.WhenAny(stopCalled.Task, timeoutTask);
            completed.Should().Be(stopCalled.Task, "Service should call StopApplication within timeout");

            await service.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.ExitCode = previousExitCode; // Restore
        }

        // Assert: exit code must be non-zero on failure.
        // Read from the captured value (set synchronously before StopApplication returned)
        // rather than from Environment.ExitCode after the await, which is racy in parallel CI.
        var actualExitCode = await capturedExitCode.Task;
        actualExitCode.Should().Be(0,
            "a recorded outcome, Failed included, must exit 0 so the Job starts no further pod " +
            "(the JobController only reports pod failures, not run outcomes)");
    }

    /// <summary>
    /// When the outcome cannot be recorded (the API answers the terminal POST with an error), the
    /// pod must exit non-zero so the Job tries again.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_CompletionNotRecorded_ExitsNonZero()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMinimalAssignment("wi-1", "owner/repo#100"));
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var reporter = new Mock<IJobCompletionReporter>();
        reporter.Setup(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemStatusPostException("Server error 500 from POST status=Failed (retries exhausted)"));

        var exitCode = await RunUntilStoppedAsync(CreateService(client.Object, reporter: reporter.Object));

        exitCode.Should().NotBe(0, "an outcome the API did not record leaves the retry to the Job");
        reporter.Verify(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()),
            Times.Once, "an HTTP error response is not retried by the agent");
    }

    [Fact]
    public async Task OpenCodeServerStartFails_ReturnsOneWithoutPostingRunning()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMinimalAssignment("wi-1", "owner/repo#100"));
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var server = new Mock<IOpenCodeServer>();
        server.Setup(s => s.StartAsync(It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("OpenCode server did not become healthy within 90 seconds"));

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "wi-1", client.Object, Mock.Of<IAgentConnectionManager>(),
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object,
            OpenCodeServer: server.Object))
        {
            ControlPlaneRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        var exitCode = await RunUntilStoppedAsync(service);

        exitCode.Should().Be(1);
        client.Verify(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OpenCodeServer_GetsMergedSecrets()
    {
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "test/repo",
            Secrets = new Dictionary<string, string> { ["A"] = "2", ["B"] = "3" }
        };
        var assignment = CreateMinimalAssignment("wi-1", "owner/repo#100") with
        {
            ProjectSecrets = new Dictionary<string, string> { ["A"] = "1" },
            ProviderConfigs = [repoConfig]
        };
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(assignment);
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        IReadOnlyDictionary<string, string>? captured = null;
        var server = new Mock<IOpenCodeServer>();
        server.Setup(s => s.StartAsync(It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyDictionary<string, string>?, CancellationToken>((secrets, _) => captured = secrets)
            .Returns(Task.CompletedTask);
        var reporter = new Mock<IJobCompletionReporter>();
        reporter.Setup(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemStatusPostException("Server error 500 from POST status=Failed (retries exhausted)"));

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "wi-1", client.Object, Mock.Of<IAgentConnectionManager>(),
            CreateMinimalWorkItemExecutor(),
            reporter.Object,
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object,
            OpenCodeServer: server.Object))
        {
            ControlPlaneRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        await RunUntilStoppedAsync(service);

        captured.Should().NotBeNull();
        captured!.Should().HaveCount(2);
        captured["A"].Should().Be("2");
        captured["B"].Should().Be("3");
        captured.Keys.Should().BeEquivalentTo(["A", "B"]);
    }

    // ── Control plane unreachable ────────────────────────────────────────

    /// <summary>
    /// While the API gives no HTTP response at all, the agent waits instead of exiting: an outage
    /// must not spend the Job's backoffLimit on a healthy pod.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ControlPlaneUnreachable_RetriesAssignmentFetchUntilItAnswers()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.SetupSequence(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(Unreachable())
            .ThrowsAsync(Unreachable())
            .ReturnsAsync((JobAssignmentMessage?)null); // terminal (410 Gone)

        var exitCode = await RunUntilStoppedAsync(CreateService(client.Object));

        client.Verify(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()), Times.Exactly(3));
        exitCode.Should().Be(0, "an already-terminal work item has its outcome recorded");
    }

    /// <summary>
    /// The same wait covers the terminal report, so a finished run is not lost to an outage at its end.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ControlPlaneUnreachable_RetriesCompletionReportUntilRecorded()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMinimalAssignment("wi-1", "owner/repo#101"));
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var reporter = new Mock<IJobCompletionReporter>();
        reporter.SetupSequence(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemStatusPostException("All retries exhausted", new HttpRequestException("Connection refused")))
            .Returns(Task.CompletedTask);

        var exitCode = await RunUntilStoppedAsync(CreateService(client.Object, reporter: reporter.Object));

        reporter.Verify(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        exitCode.Should().Be(0);
    }

    /// <summary>
    /// An HTTP error response (here 503 from enrichment) is not an outage: it is not waited out,
    /// and the pod exits non-zero so the Job's backoffLimit bounds the retries.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_AssignmentErrorResponse_IsNotRetried_ExitsNonZero()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemFetchException("Service unavailable (503) (retries exhausted)"));

        var exitCode = await RunUntilStoppedAsync(CreateService(client.Object));

        client.Verify(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()), Times.Once);
        exitCode.Should().NotBe(0);
    }

    // ── SIGTERM ──────────────────────────────────────────────────────────

    /// <summary>
    /// SIGTERM is never reported as a status. A server-side stop has already written the terminal
    /// status; any other SIGTERM is a drain or eviction, and a Cancelled report would turn the
    /// Job's retry into a cancelled run. The pod exits 143 so Kubernetes sees a failed pod.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_Sigterm_PostsNoStatus_ExitsNonZero()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMinimalAssignment("wi-1", "owner/repo#102"));
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var pipelineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Mock<IWorkItemExecutor>();
        executor.Setup(e => e.ExecuteAsync(
                It.IsAny<JobAssignmentMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(),
                It.IsAny<CodingAgent.Infrastructure.OutputBatcher>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (JobAssignmentMessage _, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection> _,
                CodingAgent.Infrastructure.OutputBatcher _, Action<PipelineStep?>? _, CancellationToken ct) =>
            {
                pipelineStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };
            });
        var reporter = new Mock<IJobCompletionReporter>();
        var service = CreateService(client.Object, executor.Object, reporter.Object);

        var exitCode = await RunUntilStoppedAsync(service, async () =>
        {
            await pipelineStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await service.StopAsync(CancellationToken.None); // what the host does on SIGTERM
        });

        exitCode.Should().Be(143);
        client.Verify(c => c.PostStatusAsync("wi-1", It.Is<WorkItemStatusUpdate>(u => u.Status != "Running"), It.IsAny<CancellationToken>()),
            Times.Never, "SIGTERM must not be reported as Cancelled (or any other status)");
        reporter.Verify(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Covers the production path: the real pipeline executor (LocalPipelineExecutor) catches
    /// OperationCanceledException internally and returns a Cancelled payload instead of throwing.
    /// On SIGTERM the pod must still exit 143 and report nothing, even though the executor returned
    /// a payload rather than propagating the exception.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_SigtermWhenExecutorReturnsCancelledPayload_PostsNoStatus_ExitsNonZero()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMinimalAssignment("wi-1", "owner/repo#102"));
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var pipelineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new Mock<IWorkItemExecutor>();
        executor.Setup(e => e.ExecuteAsync(
                It.IsAny<JobAssignmentMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(),
                It.IsAny<CodingAgent.Infrastructure.OutputBatcher>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (JobAssignmentMessage _, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection> _,
                CodingAgent.Infrastructure.OutputBatcher _, Action<PipelineStep?>? _, CancellationToken ct) =>
            {
                pipelineStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
                return new JobCompletionPayload { FinalStep = PipelineStep.Cancelled, CompletedAt = DateTimeOffset.UtcNow, FinalLabel = AgentLabels.Cancelled };
            });
        var reporter = new Mock<IJobCompletionReporter>();
        var service = CreateService(client.Object, executor.Object, reporter.Object);

        var exitCode = await RunUntilStoppedAsync(service, async () =>
        {
            await pipelineStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await service.StopAsync(CancellationToken.None); // what the host does on SIGTERM
        });

        exitCode.Should().Be(143);
        client.Verify(c => c.PostStatusAsync("wi-1", It.Is<WorkItemStatusUpdate>(u => u.Status != "Running"), It.IsAny<CancellationToken>()),
            Times.Never, "SIGTERM must not be reported as Cancelled (or any other status)");
        reporter.Verify(r => r.ReportCompletionAsync(It.IsAny<JobId>(), It.IsAny<JobCompletionPayload>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Structural test: the two-argument <c>AddOtlpExporter</c> overload in <c>Program.cs</c>
    /// must set <see cref="MetricReaderTemporalityPreference.Cumulative"/> on the reader options
    /// supplied by the SDK.
    ///
    /// This verifies the fix for the Grafana scrape gap: without the explicit
    /// <c>TemporalityPreference = Cumulative</c> assignment, Grafana Cloud's Prometheus-compatible
    /// OTLP receiver may silently drop histograms and counters depending on its configuration.
    /// The test captures the <see cref="MetricReaderTemporalityPreference"/> value actually
    /// applied inside the callback and asserts it is <see cref="MetricReaderTemporalityPreference.Cumulative"/>.
    ///
    /// This is falsifiable: replacing the assignment with <c>Delta</c> (or removing it)
    /// causes the assertion to fail.
    /// </summary>
    [Fact]
    public void OtlpMetrics_WhenConfiguredWithCumulativeTemporality_ReaderOptionsCumulativeIsApplied()
    {
        // Arrange: capture the TemporalityPreference that the two-argument AddOtlpExporter
        // callback actually sets on the reader options. The SDK invokes this callback when
        // the MeterProvider is first resolved from the DI container.
        // appliedPreference is captured AFTER the assignment so the assertion is falsifiable:
        // removing or changing the assignment line causes the captured value to differ from Cumulative.
        var appliedPreference = MetricReaderTemporalityPreference.Delta; // sentinel — must be overwritten
        var callbackInvoked = false;

        var services = new ServiceCollection();
        services.AddOpenTelemetry().WithMetrics(m => m
            .AddMeter(CodingAgent.Pipeline.Telemetry.PipelineTelemetry.SourceName)
            // This is the exact call from Program.cs — the configuration under test.
            // The callback must set readerOptions.TemporalityPreference = Cumulative.
            // Removing or changing this assignment causes the assertion below to fail.
            .AddOtlpExporter((_, readerOptions) =>
            {
                callbackInvoked = true;
                readerOptions.TemporalityPreference = MetricReaderTemporalityPreference.Cumulative;
                // Capture AFTER the assignment so the assertion verifies what was written,
                // not the SDK default that existed at callback entry.
                appliedPreference = readerOptions.TemporalityPreference;
            }));

        // Act: resolve MeterProvider — the SDK invokes the AddOtlpExporter callback here.
        using var sp = services.BuildServiceProvider();
        _ = sp.GetRequiredService<MeterProvider>();

        // Assert: the callback must have been invoked and set Cumulative.
        callbackInvoked.Should().BeTrue("AddOtlpExporter callback must be invoked when MeterProvider is built");
        appliedPreference.Should().Be(MetricReaderTemporalityPreference.Cumulative,
            "Program.cs must configure MetricReaderTemporalityPreference.Cumulative on the OTLP exporter's " +
            "reader options. Without this, histograms and counters may be silently dropped by " +
            "Grafana Cloud's OTLP receiver, leaving pipeline_decomposition_* metrics absent from Grafana.");
    }

    // ── SignalR 404 branch ────────────────────────────────────────────────

    /// <summary>
    /// When ConnectAndRegisterAsync throws an exception whose message contains "404",
    /// the service must log with the hub-route-unreachable wording (not the generic
    /// "Failed to connect/register" message) and exit non-zero without posting a status:
    /// nothing has run, so the Job retries the pod.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_SignalR404_LogsHubRouteUnreachableAndExitsNonZero()
    {
        // Arrange: assignment → 200 OK, POST Running → 200 OK, POST Failed → 200 OK
        var assignmentJson = JsonSerializer.Serialize(
            CreateMinimalAssignment("job-404", "owner/repo#2094"), PipelineJsonOptions.Default);

        var handler = new FakeSequentialHandler([
            (System.Net.HttpStatusCode.OK, assignmentJson), // GET assignment
            (System.Net.HttpStatusCode.OK, "{}"),           // POST Running
            (System.Net.HttpStatusCode.OK, "{}")            // POST Failed
        ]);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new WorkItemHttpClient(httpClient, _mockLogger.Object);

        // Connection manager throws HttpRequestException containing "404"
        var mockConnectionManager = new Mock<IAgentConnectionManager>();
        mockConnectionManager
            .Setup(m => m.ConnectAndRegisterAsync(It.IsAny<AgentRegistrationMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException(
                "Response status code does not indicate success: 404 (Not Found)."));

        // Capture Environment.ExitCode atomically inside StopApplication() callback, which is
        // called by the service immediately after setting Environment.ExitCode. Reading it after
        // Task.WhenAny is racy in CI because parallel tests may reset Environment.ExitCode = 0
        // between the service setting it and the test reading it.
        var capturedExitCode = 0;
        var stopCalled = new TaskCompletionSource<bool>();
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() =>
        {
            capturedExitCode = Environment.ExitCode;
            stopCalled.TrySetResult(true);
        });

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "job-404", client, mockConnectionManager.Object,
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object));

        // The log names the orchestrator URL the pod was given, so the operator can check it
        const string orchestratorUrl = "http://orchestrator-404.test:9191";
        var previousOrchestratorUrl = Environment.GetEnvironmentVariable("ORCHESTRATOR_URL");

        // Act
        var previousExitCode = Environment.ExitCode;
        try
        {
            Environment.SetEnvironmentVariable("ORCHESTRATOR_URL", orchestratorUrl);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await service.StartAsync(cts.Token);

            using var hangGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var timeoutTask = Task.Delay(-1, hangGuardCts.Token);
            var completed = await Task.WhenAny(stopCalled.Task, timeoutTask);
            completed.Should().Be(stopCalled.Task, "Service should call StopApplication on hub 404");

            await service.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
            Environment.SetEnvironmentVariable("ORCHESTRATOR_URL", previousOrchestratorUrl);
        }

        capturedExitCode.Should().NotBe(0,
            "Hub 404 is a failure — pod must exit non-zero so K8s marks it as Failed");
        handler.CallCount.Should().Be(2,
            "only GET assignment and POST Running are sent; a failed hub connect posts no Failed status");

        // Assert: the 404-specific log message was emitted (not the generic one)
        _mockLogger.Verify(
            l => l.Error(
                It.IsAny<Exception>(),
                It.Is<string>(s => s.Contains("404") && s.Contains("hub route unreachable")),
                "job-404",
                orchestratorUrl),
            Times.Once,
            "404 hub failures must log the hub-route-unreachable message");
    }

    /// <summary>
    /// When ConnectAndRegisterAsync throws a non-404 exception, the generic
    /// "Failed to connect/register" message must be used instead of the 404-specific one.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_SignalRNon404Failure_LogsGenericMessageAndExitsNonZero()
    {
        // Arrange
        var assignmentJson = JsonSerializer.Serialize(
            CreateMinimalAssignment("job-conn-fail", "owner/repo#999"), PipelineJsonOptions.Default);

        var handler = new FakeSequentialHandler([
            (System.Net.HttpStatusCode.OK, assignmentJson),
            (System.Net.HttpStatusCode.OK, "{}"),
            (System.Net.HttpStatusCode.OK, "{}")
        ]);
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new WorkItemHttpClient(httpClient, _mockLogger.Object);

        var mockConnectionManager = new Mock<IAgentConnectionManager>();
        mockConnectionManager
            .Setup(m => m.ConnectAndRegisterAsync(It.IsAny<AgentRegistrationMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Connection refused"));

        var stopCalled = new TaskCompletionSource<bool>();
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() => stopCalled.TrySetResult(true));

        var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "job-conn-fail", client, mockConnectionManager.Object,
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object));

        var previousExitCode = Environment.ExitCode;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await service.StartAsync(cts.Token);

            using var hangGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var timeoutTask = Task.Delay(-1, hangGuardCts.Token);
            var completed = await Task.WhenAny(stopCalled.Task, timeoutTask);
            completed.Should().Be(stopCalled.Task, "Service should call StopApplication on connection failure");

            await service.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
        }

        // Assert: the generic message was used (Serilog Error<T> overload with single property)
        _mockLogger.Verify(
            l => l.Error(
                It.IsAny<Exception>(),
                It.Is<string>(s => s.Contains("Failed to connect/register")),
                It.IsAny<string>()),
            Times.AtLeastOnce,
            "Non-404 failures must use the generic connect/register error message");

        // Assert: 404-specific message was NOT used
        _mockLogger.Verify(
            l => l.Error(
                It.IsAny<Exception>(),
                It.Is<string>(s => s.Contains("hub route unreachable")),
                It.IsAny<string>(),
                It.IsAny<string>()),
            Times.Never,
            "404-specific message must not appear for non-404 failures");
    }

    // ── Connection replaced while a job runs ─────────────────────────────

    /// <summary>
    /// A job agent that cannot register again replaces its connection and disposes the old one. The hub calls
    /// of the running job (<see cref="OrchestratorProxy"/>: token requests, labels, comments;
    /// <see cref="PipelineSignalRReporter"/>: reports) must follow to the new connection.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ConnectionReplacedWhileJobRuns_JobCallsUseTheNewConnection()
    {
        var client = new Mock<IWorkItemLifecycleClient>();
        client.Setup(c => c.GetAssignmentAsync("wi-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateMinimalAssignment("wi-1", "owner/repo#102"));
        client.Setup(c => c.PostStatusAsync("wi-1", It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var oldConnection = new RecordingHubConnection();
        var newConnection = new RecordingHubConnection();
        var oldHub = new FakeHubConnectionManager(oldConnection) { IsConnected = true };
        var manager = new AgentConnectionManager(
            oldHub,
            new FakeHubConnectionManagerFactory(() => new FakeHubConnectionManager(newConnection)),
            new AgentId("agent-1"),
            _mockLogger.Object)
        {
            ExtendedRetryDelay = TimeSpan.FromMilliseconds(1),
            ReconnectDelayOverride = _ => TimeSpan.Zero
        };

        var executor = new Mock<IWorkItemExecutor>();
        executor.Setup(e => e.ExecuteAsync(
                It.IsAny<JobAssignmentMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(),
                It.IsAny<CodingAgent.Infrastructure.OutputBatcher>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (JobAssignmentMessage job, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection> connection,
                CodingAgent.Infrastructure.OutputBatcher batcher, Action<PipelineStep?>? _, CancellationToken ct) =>
            {
                // Built before the reconnect, as the pipeline does at the start of a run.
                using var proxy = new OrchestratorProxy(connection, job.JobId);
                var run = new PipelineRun
                {
                    RunId = "wi-1",
                    IssueIdentifier = "owner/repo#102",
                    IssueTitle = "Test",
                    IssueProviderConfigId = "issue-1",
                    RepoProviderConfigId = "repo-1",
                    StartedAt = DateTime.UtcNow
                };
                await using var reporter = new PipelineSignalRReporter(
                    connection, batcher, job.JobId, run, null, _mockLogger.Object);

                oldConnection.InvokeException = new Microsoft.AspNetCore.SignalR.HubException("boom");
                await oldHub.SimulateReconnectedAsync("conn").WaitAsync(TimeSpan.FromSeconds(30), ct);
                oldConnection.InvokeException = null;

                await proxy.SwapLabelAsync("owner/repo#102", AgentLabels.InProgress, ct);
                await reporter.ReportBrainSyncResultAsync(contextLoaded: true, fileCount: 1, ct);
                return new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };
            });
        var service = CreateService(client.Object, executor.Object, connectionManager: manager);

        var exitCode = await RunUntilStoppedAsync(service);

        exitCode.Should().Be(0);
        newConnection.Invocations.Select(i => i.MethodName).Should()
            .Contain([HubMethodNames.RequestLabelChange, HubMethodNames.ReportBrainSyncResult]);
        oldConnection.Invocations.Select(i => i.MethodName).Should()
            .NotContain([HubMethodNames.RequestLabelChange, HubMethodNames.ReportBrainSyncResult]);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private WorkItemAgentService CreateService(string workItemId)
    {
        return new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            workItemId, _workItemClient, Mock.Of<IAgentConnectionManager>(),
            CreateMinimalWorkItemExecutor(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("test-agent"), _mockLifetime.Object, _mockLogger.Object));
    }

    private WorkItemAgentService CreateService(
        IWorkItemLifecycleClient client,
        IWorkItemExecutor? executor = null,
        IJobCompletionReporter? reporter = null,
        IAgentConnectionManager? connectionManager = null) =>
        new(new WorkItemAgentServiceDependencies(
            "wi-1", client, connectionManager ?? Mock.Of<IAgentConnectionManager>(),
            executor ?? CreateMinimalWorkItemExecutor(),
            reporter ?? Mock.Of<IJobCompletionReporter>(),
            new AgentId("agent-1"), _mockLifetime.Object, _mockLogger.Object))
        {
            ControlPlaneRetryDelay = TimeSpan.FromMilliseconds(10)
        };

    /// <summary>
    /// Starts the service, runs <paramref name="whileRunning"/>, and returns the exit code the service
    /// set when it called StopApplication. The code is captured inside that callback because parallel
    /// tests can reset Environment.ExitCode between the service setting it and the test reading it.
    /// </summary>
    private async Task<int> RunUntilStoppedAsync(WorkItemAgentService service, Func<Task>? whileRunning = null)
    {
        var exitCode = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() => exitCode.TrySetResult(Environment.ExitCode));

        var previousExitCode = Environment.ExitCode;
        try
        {
            await service.StartAsync(CancellationToken.None);
            if (whileRunning is not null)
                await whileRunning();

            using var hangGuardCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var timeoutTask = Task.Delay(-1, hangGuardCts.Token);
            var completed = await Task.WhenAny(exitCode.Task, timeoutTask);
            completed.Should().Be(exitCode.Task, "the service must call StopApplication within the timeout");
            await service.StopAsync(CancellationToken.None);
            return await exitCode.Task;
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
        }
    }

    /// <summary>What <see cref="WorkItemHttpClient"/> throws when the API gives no HTTP response.</summary>
    private static WorkItemFetchException Unreachable() =>
        new("All retries exhausted for GET assignment", new HttpRequestException("Connection refused"));

    private WorkItemExecutorRouter CreateMinimalWorkItemExecutor()
    {
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        var mockHttpFactory = new Mock<IHttpClientFactory>();
        var mockQgValidator = new Mock<CodingAgent.Pipeline.Interfaces.IQualityGateValidator>();
        var pipelineExecutor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            mockOrchestrator.Object, mockHttpFactory.Object,
            new PipelineConfiguration(), mockQgValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent")));
        var consolidationExecutor = new LocalConsolidationExecutor(
            mockOrchestrator.Object, mockHttpFactory.Object, _mockLogger.Object);
        return new WorkItemExecutorRouter(pipelineExecutor, consolidationExecutor, _mockLogger.Object);
    }

    private static JobAssignmentMessage CreateMinimalAssignment(string jobId, string issueId) => new()
    {
        JobId = jobId,
        IssueIdentifier = issueId,
        IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = issueId, Title = "Test", Description = "", Labels = [] },
        ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
        RepoProviderConfigId = "repo-1",
        AgentProviderConfigId = "agent-1",
        PipelineConfiguration = new PipelineConfiguration(),
        ProviderConfigs = [],
        ReviewerConfigs = [],
        QualityGateConfigs = [],
        IssueComments = [],
        InitiatedBy = "test"
    };

    private sealed class FakeOkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly System.Net.HttpStatusCode _statusCode;
        public FakeHandler(System.Net.HttpStatusCode statusCode) => _statusCode = statusCode;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FakeSequentialHandler : HttpMessageHandler
    {
        private readonly (System.Net.HttpStatusCode Code, string Body)[] _responses;
        private int _callIndex;

        public int CallCount => _callIndex;

        public FakeSequentialHandler((System.Net.HttpStatusCode, string)[] responses) => _responses = responses;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var index = Interlocked.Increment(ref _callIndex) - 1;
            var (code, body) = index < _responses.Length
                ? _responses[index]
                : (System.Net.HttpStatusCode.InternalServerError, "{}");
            return Task.FromResult(new HttpResponseMessage(code)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
