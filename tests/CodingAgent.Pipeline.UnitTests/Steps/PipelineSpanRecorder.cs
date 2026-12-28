using System.Collections.Concurrent;
using System.Diagnostics;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>Records the pipeline spans that end while it lives. Other tests run in parallel, so read by run id.</summary>
internal sealed class PipelineSpanRecorder : IDisposable
{
    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly ActivityListener _listener;

    public PipelineSpanRecorder()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _spans.Enqueue
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>The one span named <paramref name="name"/> of the run <paramref name="runId"/>.</summary>
    public Activity Single(string name, string runId) => _spans.Single(
        span => span.OperationName == name && (string?)span.GetTagItem("pipeline.run_id") == runId);

    public void Dispose() => _listener.Dispose();
}
