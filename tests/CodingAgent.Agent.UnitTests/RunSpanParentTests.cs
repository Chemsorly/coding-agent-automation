using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using KiroCliLib.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// The top span of a run is a child of the worker's active <c>WorkItemAgent.Execute</c> span, although the job carries
/// the trace context the worker's span itself started from. The listener is process-wide, so each test keeps only the
/// spans of its own random trace ID.
/// </summary>
public class RunSpanParentTests
{
    private readonly Mock<IKiroCliOrchestrator> _mockOrchestrator = new();
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();

    [Fact]
    public async Task ExecutePipeline_IsAChildOfTheActiveWorkItemSpan()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, new PipelineConfiguration(),
            Mock.Of<IQualityGateValidator>(), _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var (workItemSpan, runSpan) = await RunUnderWorkItemSpanAsync("ExecutePipeline", async (stored, connection) =>
        {
            await using var batcher = new OutputBatcher();
            var act = () => executor.ExecuteAsync(CreatePipelineJob(stored), connection, batcher, null, CancellationToken.None);

            // The missing repository config ends the run right after its span started, so no agent is needed.
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'repo-1' not found in job assignment*");
        });

        runSpan.ParentSpanId.Should().Be(workItemSpan.SpanId,
            $"the run's span nests under the worker's span, not beside it under the stored span {workItemSpan.ParentSpanId}");
    }

    [Fact]
    public async Task ExecuteConsolidation_IsAChildOfTheActiveWorkItemSpan()
    {
        var executor = new LocalConsolidationExecutor(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _mockLogger.Object);

        var (workItemSpan, runSpan) = await RunUnderWorkItemSpanAsync("ExecuteConsolidation", async (stored, connection) =>
        {
            var job = new ConsolidationJobMessage
            {
                JobId = $"job-brain-{Guid.NewGuid():N}",
                Type = ConsolidationRunType.BrainConsolidation,
                ProviderConfigs = [],
                PipelineConfiguration = new PipelineConfiguration(),
                TraceContext = stored
            };

            var result = await executor.ExecuteAsync(job, connection, CancellationToken.None);

            result.Success.Should().BeFalse("the job has no provider configs");
        });

        runSpan.ParentSpanId.Should().Be(workItemSpan.SpanId,
            $"the run's span nests under the worker's span, not beside it under the stored span {workItemSpan.ParentSpanId}");
    }

    /// <summary>
    /// Starts <c>WorkItemAgent.Execute</c> from a stored trace context, as <see cref="WorkItemAgentService"/> does, and
    /// runs <paramref name="run"/> with the same context while that span is active.
    /// </summary>
    private static async Task<(Activity WorkItemSpan, Activity RunSpan)> RunUnderWorkItemSpanAsync(
        string runSpanName, Func<Dictionary<string, string>, HubConnection, Task> run)
    {
        var traceId = ActivityTraceId.CreateRandom();
        var stored = new Dictionary<string, string> { ["traceparent"] = $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01" };
        var stopped = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.TraceId == traceId) stopped.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);
        // Never started: a run that reports over it gets an exception, which the executor logs.
        await using var connection = new HubConnectionBuilder().WithUrl("http://localhost/hubs/agent").Build();

        using var workItemSpan = PipelineTelemetry.ActivitySource.StartActivity(
            "WorkItemAgent.Execute", ActivityKind.Consumer, PipelineTelemetry.ExtractTraceContext(stored));
        workItemSpan.Should().NotBeNull("a listener is registered");

        await run(stored, connection);

        return (workItemSpan!, stopped.Should().ContainSingle(a => a.DisplayName == runSpanName).Which);
    }

    private static JobAssignmentMessage CreatePipelineJob(Dictionary<string, string> traceContext) => new()
    {
        JobId = $"job-{Guid.NewGuid():N}",
        IssueIdentifier = "owner/repo#1",
        IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Issue", Description = "", Labels = [] },
        ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
        RepoProviderConfigId = "repo-1",
        AgentProviderConfigId = "agent-1",
        PipelineConfiguration = new PipelineConfiguration(),
        ProviderConfigs = [],
        ReviewerConfigs = [],
        QualityGateConfigs = [],
        IssueComments = [],
        InitiatedBy = "test-user",
        TraceContext = traceContext
    };
}
