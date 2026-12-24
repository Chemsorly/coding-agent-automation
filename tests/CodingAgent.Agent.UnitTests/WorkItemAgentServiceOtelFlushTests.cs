using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// The agent pod exports its last spans before it stops the host, and it logs a Warning only when that fails.
/// Agent pods record no metrics (#2980), so a missing MeterProvider is the normal state.
/// </summary>
public class WorkItemAgentServiceOtelFlushTests
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly Mock<IHostApplicationLifetime> _mockLifetime = new();

    [Fact]
    public async Task ExecuteAsync_TracesOnly_FlushesBeforeStoppingTheHostWithoutAWarning()
    {
        var events = new List<string>();

        await RunToTheEndAsync(events, flushSucceeds: true);

        events.Should().Equal("flush", "stop");
        Warnings().Should().BeEmpty("an agent pod without metrics is configured correctly");
    }

    [Fact]
    public async Task ExecuteAsync_TraceFlushDoesNotFinish_LogsAWarning()
    {
        var events = new List<string>();

        await RunToTheEndAsync(events, flushSucceeds: false);

        events.Should().Equal("flush", "stop");
        Warnings().Should().ContainSingle().Which.Should().StartWith("Trace flush did not finish");
    }

    /// <summary>Runs a work item that is already terminal (410 Gone), the shortest path to the end of the service.</summary>
    private async Task RunToTheEndAsync(List<string> events, bool flushSucceeds)
    {
        using var tracerProvider = Sdk.CreateTracerProviderBuilder()
            .AddProcessor(new FlushSpy(() => events.Add("flush"), flushSucceeds))
            .Build();
        using var serviceProvider = new ServiceCollection().AddSingleton(tracerProvider).BuildServiceProvider();
        using var httpClient = new HttpClient(new GoneHandler()) { BaseAddress = new Uri("http://localhost") };
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLifetime.Setup(l => l.StopApplication()).Callback(() =>
        {
            events.Add("stop");
            stopped.TrySetResult();
        });
        using var service = new WorkItemAgentService(new WorkItemAgentServiceDependencies(
            "wi-flush",
            new WorkItemHttpClient(httpClient, _mockLogger.Object),
            Mock.Of<IAgentConnectionManager>(),
            Mock.Of<IWorkItemExecutor>(),
            Mock.Of<IJobCompletionReporter>(),
            new AgentId("test-agent"),
            _mockLifetime.Object,
            _mockLogger.Object,
            ServiceProvider: serviceProvider));

        await service.StartAsync(CancellationToken.None);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await service.StopAsync(CancellationToken.None);
    }

    /// <summary>Message templates of all Warnings, whichever overload logged them.</summary>
    private List<string> Warnings() => _mockLogger.Invocations
        .Where(i => i.Method.Name == nameof(Serilog.ILogger.Warning))
        .Select(i => i.Arguments.OfType<string>().First())
        .ToList();

    private sealed class FlushSpy(Action onFlush, bool succeeds) : BaseProcessor<Activity>
    {
        protected override bool OnForceFlush(int timeoutMilliseconds)
        {
            onFlush();
            return succeeds;
        }
    }

    private sealed class GoneHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Gone) { Content = new StringContent("{}") });
    }
}
