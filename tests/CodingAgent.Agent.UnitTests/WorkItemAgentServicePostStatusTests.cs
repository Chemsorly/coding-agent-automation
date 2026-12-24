using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Tests for <see cref="WorkItemAgentService"/> telemetry flush paths not covered by
/// <see cref="WorkItemAgentServiceOtelFlushTests"/>:
/// - TracerProvider is absent → logs Warning with "TracerProvider"
/// - The service provider has been disposed → ObjectDisposedException is swallowed
/// </summary>
public sealed class WorkItemAgentServicePostStatusTests
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly Mock<IHostApplicationLifetime> _mockLifetime = new();

    private WorkItemAgentService Build(string workItemId, IServiceProvider? sp)
    {
        var handler = new GoneHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new WorkItemHttpClient(http, _mockLogger.Object);

        _mockLifetime.Setup(l => l.StopApplication()); // ensure setup exists

        return new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            WorkItemId: workItemId,
            WorkItemClient: client,
            ConnectionManager: Mock.Of<IAgentConnectionManager>(),
            WorkItemExecutor: Mock.Of<IWorkItemExecutor>(),
            CompletionReporter: Mock.Of<IJobCompletionReporter>(),
            AgentId: new AgentId("test-agent"),
            Lifetime: _mockLifetime.Object,
            Logger: _mockLogger.Object,
            ServiceProvider: sp));
    }

    private async Task RunAsync(WorkItemAgentService service)
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() => stopped.TrySetResult(true));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(cts.Token);
        await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(8)));
        await service.StopAsync(CancellationToken.None);
    }

    // ── FlushTelemetry: TracerProvider absent → logs Warning ──────────────

    [Fact]
    public async Task FlushTelemetry_NoTracerProvider_LogsWarning()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var service = Build("wi-no-meter", sp);

        await RunAsync(service);

        _mockLogger.Verify(l => l.Warning(
            It.Is<string>(m => m.Contains("TracerProvider"))),
            Times.AtLeastOnce,
            "Absent TracerProvider must log a Warning so operators can spot missing OTel config");
    }

    // ── FlushTelemetry: disposed ServiceProvider → ObjectDisposedException swallowed ──

    [Fact]
    public async Task FlushTelemetry_DisposedServiceProvider_DoesNotThrow()
    {
        var services = new ServiceCollection();
        services.AddOpenTelemetry().WithMetrics(m =>
            m.AddMeter(CodingAgent.Pipeline.Telemetry.PipelineTelemetry.SourceName));
        var sp = services.BuildServiceProvider();
        sp.Dispose(); // disposed before service runs

        var service = Build("wi-disposed-sp", sp);

        var act = async () => await RunAsync(service);
        await act.Should().NotThrowAsync(
            "ObjectDisposedException from disposed OTel providers must be swallowed, not propagated");
    }

    // ── FlushTraces: every Warning, the catch and the 2 second budget ────

    [Fact]
    public async Task FlushTelemetry_NoServiceProvider_LogsWarning()
    {
        using var service = Build("wi-null-sp", null);

        await RunAsync(service);

        _mockLogger.Verify(l => l.Warning(
            It.Is<string>(m => m.Contains("ServiceProvider is null — cannot flush OpenTelemetry traces"))),
            Times.Once);
    }

    [Fact]
    public async Task FlushTelemetry_DisposedServiceProvider_LogsWarningAndStopsHost()
    {
        var sp = new ServiceCollection().BuildServiceProvider();
        await sp.DisposeAsync();
        using var service = Build("wi-disposed-sp", sp);

        await RunAsync(service);

        _mockLogger.Verify(l => l.Warning(
            It.IsAny<ObjectDisposedException>(),
            It.Is<string>(m => m.Contains("Failed to flush OpenTelemetry traces"))),
            Times.Once);
        _mockLifetime.Verify(l => l.StopApplication(), Times.Once,
            "a failed flush must not keep the pod from setting its exit code and stopping the host");
    }

    [Fact]
    public async Task FlushTelemetry_TraceFlushDoesNotFinish_AllowsTwoSecondsAndNamesTheWorkItem()
    {
        var spy = new UnfinishedFlushSpy();
        using var tracerProvider = Sdk.CreateTracerProviderBuilder().AddProcessor(spy).Build();
        using var sp = new ServiceCollection().AddSingleton(tracerProvider).BuildServiceProvider();
        using var service = Build("wi-budget", sp);

        await RunAsync(service);

        spy.FlushTimeouts.Should().Equal(2000);
        _mockLogger.Verify(l => l.Warning(
            It.Is<string>(m => m.StartsWith("Trace flush did not finish")), 2000, "wi-budget"),
            Times.Once);
    }

    private sealed class UnfinishedFlushSpy : BaseProcessor<Activity>
    {
        public List<int> FlushTimeouts { get; } = [];

        protected override bool OnForceFlush(int timeoutMilliseconds)
        {
            FlushTimeouts.Add(timeoutMilliseconds);
            return false;
        }
    }

    private sealed class GoneHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Gone)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
