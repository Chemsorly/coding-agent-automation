using AwesomeAssertions;
using CodingAgent.Agent.Executors;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Agent.UnitTests.Executors;

/// <summary>
/// Unit tests for <see cref="ConsolidationExecutorBase"/> helper methods.
/// </summary>
public class ConsolidationExecutorBaseTests
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();

    private TestableExecutor CreateExecutor() => new(_mockLogger.Object);

    private static ConsolidationJobMessage CreateJob(string? jobId = null, string workspaceBaseDirectory = "/workspaces") => new()
    {
        JobId = jobId ?? Guid.NewGuid().ToString(),
        Type = ConsolidationRunType.BrainConsolidation,
        TemplateId = "template-1",
        TemplateName = "Test Template",
        ProviderConfigs = [],
        PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = workspaceBaseDirectory }
    };

    [Fact]
    public void Constructor_NullLogger_ThrowsArgumentNullException()
    {
        var act = () => new TestableExecutor(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [Fact]
    public void ValidateJobId_ValidGuid_ReturnsNull()
    {
        var executor = CreateExecutor();
        var job = CreateJob(Guid.NewGuid().ToString());

        var result = executor.InvokeValidateJobId(job);

        result.Should().BeNull();
    }

    [Fact]
    public void ValidateJobId_InvalidGuid_ReturnsFailureResult()
    {
        var executor = CreateExecutor();
        var job = CreateJob("not-a-guid");

        var result = executor.InvokeValidateJobId(job);

        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
        result.JobId.Should().Be("not-a-guid");
        result.ErrorMessage.Should().Be("Invalid JobId format");
    }

    [Fact]
    public void ValidateJobId_EmptyString_ReturnsFailureResult()
    {
        var executor = CreateExecutor();
        var job = CreateJob("");

        var result = executor.InvokeValidateJobId(job);

        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Invalid JobId format");
    }

    [Fact]
    public void ResolveWorkspacePath_IsTheJobsDirectoryUnderTheWorkspaceBaseDirectory()
    {
        var jobId = Guid.NewGuid().ToString();
        var job = CreateJob(jobId: jobId, workspaceBaseDirectory: "/workspaces");

        var result = TestableExecutor.InvokeResolveWorkspacePath(job);

        result.Should().Be(Path.Combine("/workspaces", jobId),
            "the agent chooses the workspace itself, as a pipeline run works in {WorkspaceBaseDirectory}/{RunId}");
    }

    [Fact]
    public void CreateFailureResult_SetsFieldsCorrectly()
    {
        var result = TestableExecutor.InvokeCreateFailureResult("job-123", "something went wrong");

        result.JobId.Should().Be("job-123");
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("something went wrong");
    }

    [Fact]
    public void CreateCancelledResult_SetsFieldsCorrectly()
    {
        var result = TestableExecutor.InvokeCreateCancelledResult("job-456");

        result.JobId.Should().Be("job-456");
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("Consolidation run was cancelled");
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_Success_ReturnsResultWithNullFailure()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["done"] });

        var (result, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-1", CancellationToken.None);

        failure.Should().BeNull();
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_Failure_ReturnsFailureResult()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [] });

        var (result, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-1", CancellationToken.None);

        failure.Should().NotBeNull();
        failure!.Success.Should().BeFalse();
        failure.JobId.Should().Be("job-1");
        failure.ErrorMessage.Should().Contain("1");
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_NonZeroExitCode_SetsExitCodeFailureReason()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult { ExitCode = 130, OutputLines = [] });

        var (result, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-sigint", CancellationToken.None);

        failure.Should().NotBeNull();
        failure!.FailureCategory.Should().Be(FailureReason.ExitCodeFailure);
        failure.ErrorMessage.Should().Contain("130");
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_ProviderRateLimit_IsRetried()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.SetupSequence(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderRateLimit })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["done"] });
        var lines = new List<string>();

        var (result, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-1", CancellationToken.None,
            onOutputLine: lines.Add, providerRetryDelay: TimeSpan.Zero);

        mockAgent.Verify(
            x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(2));
        failure.Should().BeNull();
        result.Success.Should().BeTrue();
        lines.Should().ContainSingle(l => l.StartsWith("⏳ Model provider busy (ProviderRateLimit)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_ProviderOverloadOnAResumedRequest_IsRetriedWithTheRetryNote()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.SetupSequence(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderOverload })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var (_, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp", UseResume = true }, "job-1",
            CancellationToken.None, providerRetryDelay: TimeSpan.Zero);

        failure.Should().BeNull();
        var prompts = mockAgent.Invocations
            .Where(i => i.Method.Name == nameof(IAgentProvider.ExecuteAsync))
            .Select(i => ((AgentRequest)i.Arguments[0]).Prompt)
            .ToList();
        prompts.Should().Equal("test", ProviderBusyRetry.RetryNote + "test");
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_ProviderRateLimit_LogsAWarningWithTheExecutorAndRun()
    {
        var sink = new CapturingSink();
        using var logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var executor = new TestableExecutor(logger);
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.SetupSequence(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderRateLimit })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-7", CancellationToken.None,
            providerRetryDelay: TimeSpan.Zero);

        var warning = sink.Events.Should().ContainSingle(e => e.MessageTemplate.Text.Contains("model provider busy")).Which;
        warning.Level.Should().Be(LogEventLevel.Warning);
        ScalarValueOf(warning, "ExecutorName").Should().Be("Test executor");
        ScalarValueOf(warning, "RunId").Should().Be("job-7");
        ScalarValueOf(warning, "ErrorCategory").Should().Be(AgentErrorCategory.ProviderRateLimit);
        ScalarValueOf(warning, "Attempt").Should().Be(1);
        ScalarValueOf(warning, "MaxRetries").Should().Be(ProviderBusyRetry.MaxConsecutiveRetries);
        ScalarValueOf(warning, "DelaySeconds").Should().Be(0);
        ScalarValueOf(warning, "TotalRetries").Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAgentAndCheckAsync_ProviderStaysBusy_FailsWithTheExitCodeAfterTheRetriesAreUsedUp()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderRateLimit });

        var (result, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-1", CancellationToken.None,
            providerRetryDelay: TimeSpan.Zero);

        mockAgent.Verify(
            x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(ProviderBusyRetry.MaxConsecutiveRetries + 1));
        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderRateLimit);
        failure.Should().NotBeNull();
        failure!.FailureCategory.Should().Be(FailureReason.ExitCodeFailure);
        failure.ErrorMessage.Should().Be("Agent exited with code 1");
    }

    [Theory]
    [InlineData(AgentErrorCategory.None)]
    [InlineData(AgentErrorCategory.ProviderQuotaExhausted)]
    [InlineData(AgentErrorCategory.PermanentAuthFailure)]
    public async Task ExecuteAgentAndCheckAsync_OtherFailureCategories_AreNotRetried(AgentErrorCategory category)
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = category });

        var (_, failure) = await executor.InvokeExecuteAgentAndCheckAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, "job-1", CancellationToken.None,
            providerRetryDelay: TimeSpan.Zero);

        mockAgent.Verify(
            x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Once);
        failure.Should().NotBeNull();
    }

    [Fact]
    public async Task ExecuteWithProviderRetryAsync_ProviderOverload_IsRetriedAndReturnsTheSuccess()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        var success = new AgentResult { ExitCode = 0, OutputLines = ["done"] };
        mockAgent.SetupSequence(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderOverload })
            .ReturnsAsync(success);
        var lines = new List<string>();

        var result = await executor.InvokeExecuteWithProviderRetryAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, TimeSpan.Zero, "job-1",
            lines.Add, CancellationToken.None);

        result.Should().BeSameAs(success);
        lines.Should().ContainSingle(l => l == "⏳ Model provider busy (ProviderOverload), retrying in 0 s (1/10)");
    }

    [Fact]
    public async Task ExecuteWithProviderRetryAsync_CancelDuringTheWait_Throws()
    {
        var executor = CreateExecutor();
        var mockAgent = new Mock<IAgentProvider>();
        using var cts = new CancellationTokenSource();
        mockAgent.Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderRateLimit });

        var act = () => executor.InvokeExecuteWithProviderRetryAsync(
            mockAgent.Object, new AgentRequest { Prompt = "test", WorkspacePath = "/tmp" }, TimeSpan.FromMinutes(5), "job-1",
            line =>
            {
                // The busy line is written just before the wait, so cancelling here ends the call at the wait.
                if (line.StartsWith("⏳", StringComparison.Ordinal)) cts.Cancel();
            }, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        mockAgent.Verify(
            x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Once);
    }

    [Fact]
    public async Task WrapWithCancellationHandlingAsync_Success_ReturnsActionResult()
    {
        var executor = CreateExecutor();
        var expected = new ConsolidationJobResult { JobId = "job-1", Success = true, Summary = "ok" };

        var result = await executor.InvokeWrapWithCancellationHandlingAsync(
            "job-1", () => Task.FromResult(expected), CancellationToken.None);

        result.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task WrapWithCancellationHandlingAsync_Cancelled_ReturnsCancelledResult()
    {
        var executor = CreateExecutor();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await executor.InvokeWrapWithCancellationHandlingAsync(
            "job-1",
            () => throw new OperationCanceledException(),
            cts.Token);

        result.Success.Should().BeFalse();
        result.JobId.Should().Be("job-1");
        result.ErrorMessage.Should().Contain("cancelled");
    }

    [Fact]
    public async Task WrapWithCancellationHandlingAsync_Exception_ReturnsFailureResult()
    {
        var executor = CreateExecutor();

        var result = await executor.InvokeWrapWithCancellationHandlingAsync(
            "job-1",
            () => throw new InvalidOperationException("boom"),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.JobId.Should().Be("job-1");
        result.ErrorMessage.Should().Be("boom");
    }

    [Fact]
    public async Task RunWithTracingAsync_Success_ReturnsValue()
    {
        var executor = CreateExecutor();

        var result = await executor.InvokeRunWithTracingAsync("Test.Step", "job-1", async _ =>
        {
            await Task.CompletedTask;
            return 42;
        });

        result.Should().Be(42);
    }

    [Fact]
    public async Task RunWithTracingAsync_NonOceException_RethrowsException()
    {
        var executor = CreateExecutor();

        var act = () => executor.InvokeRunWithTracingAsync<int>("Test.Step", "job-1", _ =>
        {
            throw new InvalidOperationException("test error");
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("test error");
    }

    [Fact]
    public async Task RunWithTracingAsync_OperationCanceledException_PropagatesWithoutErrorStatus()
    {
        var executor = CreateExecutor();

        var act = () => executor.InvokeRunWithTracingAsync<int>("Test.Step", "job-1", _ =>
        {
            throw new OperationCanceledException();
        });

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RunWithTracingAsync_VoidOverload_CompletesSuccessfully()
    {
        var executor = CreateExecutor();
        var executed = false;

        await executor.InvokeRunWithTracingAsync("Test.Step", "job-1", async _ =>
        {
            await Task.CompletedTask;
            executed = true;
        });

        executed.Should().BeTrue();
    }

    [Fact]
    public async Task RunWithTracingAsync_VoidOverload_NonOceException_Rethrows()
    {
        var executor = CreateExecutor();

        var act = () => executor.InvokeRunWithTracingAsync("Test.Step", "job-1", async _ =>
        {
            await Task.CompletedTask;
            throw new InvalidOperationException("void error");
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("void error");
    }

    [Fact]
    public void WriteSteeringAndReport_Cancelled_Rethrows()
    {
        var executor = CreateExecutor();

        var act = () => executor.InvokeWriteSteeringAndReport(
            () => throw new OperationCanceledException("cancelled"), "job-1");

        act.Should().Throw<OperationCanceledException>().WithMessage("cancelled");
        _mockLogger.Invocations.Should().BeEmpty("a cancellation is not a failed write");
    }

    private static object? ScalarValueOf(LogEvent logEvent, string propertyName) =>
        ((ScalarValue)logEvent.Properties[propertyName]).Value;

    /// <summary>Collects the events of a real Serilog logger, so a test can read the properties of a log entry.</summary>
    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    /// <summary>
    /// Concrete test subclass to expose protected members for testing.
    /// </summary>
    private sealed class TestableExecutor : ConsolidationExecutorBase
    {
        protected override string ExecutorName => "Test executor";

        public TestableExecutor(Serilog.ILogger logger) : base(logger) { }

        public ConsolidationJobResult? InvokeValidateJobId(ConsolidationJobMessage job) => ValidateJobId(job);
        public static string InvokeResolveWorkspacePath(ConsolidationJobMessage job) => ResolveWorkspacePath(job);
        public static ConsolidationJobResult InvokeCreateFailureResult(string jobId, string msg) => CreateFailureResult(jobId, msg);
        public static ConsolidationJobResult InvokeCreateCancelledResult(string jobId) => CreateCancelledResult(jobId);

        public void InvokeWriteSteeringAndReport(Func<IReadOnlyList<string>> write, string jobId)
            => WriteSteeringAndReport(write, AgentProviderType.KiroCli, null, null, jobId, onOutputLine: null);

        public Task<(AgentResult Result, ConsolidationJobResult? Failure)> InvokeExecuteAgentAndCheckAsync(
            IAgentProvider agentProvider, AgentRequest request, string jobId, CancellationToken ct,
            Action<string>? onOutputLine = null, TimeSpan? providerRetryDelay = null)
            => ExecuteAgentAndCheckAsync(agentProvider, request, Job(jobId, providerRetryDelay), onOutputLine, ct: ct);

        public Task<AgentResult> InvokeExecuteWithProviderRetryAsync(
            IAgentProvider agentProvider, AgentRequest request, TimeSpan retryDelay, string jobId,
            Action<string>? onOutputLine, CancellationToken ct)
            => ExecuteWithProviderRetryAsync(agentProvider, request, Job(jobId, retryDelay), onOutputLine, ct);

        private static ConsolidationJobMessage Job(string jobId, TimeSpan? retryDelay) => new()
        {
            JobId = jobId,
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = [],
            PipelineConfiguration = new PipelineConfiguration { TransientRetryDelay = retryDelay ?? TimeSpan.FromSeconds(30) }
        };

        public Task<ConsolidationJobResult> InvokeWrapWithCancellationHandlingAsync(
            string jobId, Func<Task<ConsolidationJobResult>> action, CancellationToken ct)
            => WrapWithCancellationHandlingAsync(jobId, action, ct);

        public Task<T> InvokeRunWithTracingAsync<T>(string activityName, string jobId, Func<System.Diagnostics.Activity?, Task<T>> action)
            => RunWithTracingAsync(activityName, jobId, action);

        public Task InvokeRunWithTracingAsync(string activityName, string jobId, Func<System.Diagnostics.Activity?, Task> action)
            => RunWithTracingAsync(activityName, jobId, action);
    }
}
