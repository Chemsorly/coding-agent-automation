using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using KiroCliLib.Core;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// In a run's trace, the run's top span is a child of the worker's active <c>WorkItemAgent.Execute</c>
/// span, not its sibling under the trace context stored with the work item.
/// The <see cref="ActivityListener"/> is process-wide, so spans are matched by this test's random trace ID.
/// </summary>
public sealed class RunSpanParentTests : IDisposable
{
    private readonly ActivityTraceId _traceId = ActivityTraceId.CreateRandom();
    private readonly ConcurrentBag<Activity> _spans = [];
    private readonly Dictionary<string, string> _storedContext;
    private readonly ActivityListener _listener;

    public RunSpanParentTests()
    {
        _storedContext = new() { ["traceparent"] = $"00-{_traceId}-{ActivitySpanId.CreateRandom()}-01" };
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { if (a.TraceId == _traceId) _spans.Add(a); },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    [Fact]
    public async Task ExecutePipeline_IsAChildOfTheActiveWorkItemSpan()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            Mock.Of<IKiroCliOrchestrator>(), Mock.Of<IHttpClientFactory>(), new PipelineConfiguration(),
            Mock.Of<IQualityGateValidator>(), Mock.Of<Serilog.ILogger>(), AgentIdentity: new AgentId("test-agent")));
        var job = new JobAssignmentMessage
        {
            JobId = "job-pipeline",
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
            TraceContext = _storedContext
        };
        await using var connection = new RecordingHubConnection();
        await using var batcher = new OutputBatcher();
        using var workItemSpan = StartWorkItemSpan();

        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Repository provider config 'repo-1' not found in job assignment");
        AssertSpanIsChildOf("ExecutePipeline", workItemSpan);
    }

    [Fact]
    public async Task ExecuteConsolidation_IsAChildOfTheActiveWorkItemSpan()
    {
        var executor = new LocalConsolidationExecutor(
            Mock.Of<IKiroCliOrchestrator>(), Mock.Of<IHttpClientFactory>(), Mock.Of<Serilog.ILogger>());
        var job = new ConsolidationJobMessage
        {
            JobId = "job-consolidation",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = [],
            PipelineConfiguration = new PipelineConfiguration(),
            TraceContext = _storedContext
        };
        await using var connection = new RecordingHubConnection();
        using var workItemSpan = StartWorkItemSpan();

        var result = await executor.ExecuteAsync(job, () => connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        AssertSpanIsChildOf("ExecuteConsolidation", workItemSpan);
    }

    /// <summary>The worker's span as <c>WorkItemAgentService</c> starts it: its parent is the stored trace context.</summary>
    private Activity StartWorkItemSpan()
    {
        var span = PipelineTelemetry.ActivitySource.StartActivity(
            "WorkItemAgent.Execute", ActivityKind.Consumer, PipelineTelemetry.ExtractTraceContext(_storedContext));
        span.Should().NotBeNull("the listener samples every span of the source");
        return span!;
    }

    private void AssertSpanIsChildOf(string spanName, Activity parent) =>
        _spans.Should().ContainSingle(a => a.DisplayName == spanName)
            .Which.ParentSpanId.Should().Be(parent.SpanId);
}
