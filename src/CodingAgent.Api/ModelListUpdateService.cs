using System.Diagnostics;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Api;

/// <summary>Spec 058 DD3: the result of one model list update.</summary>
/// <param name="List">The stored list after a successful update; null otherwise.</param>
/// <param name="Error">The reason of a failed update; null otherwise.</param>
/// <param name="Busy">Another update of the same list is running (409).</param>
internal sealed record ModelListUpdateResult(AgentModelList? List, string? Error, bool Busy)
{
    public static ModelListUpdateResult Running { get; } = new(null, null, true);
}

/// <summary>
/// Spec 058 D1, D11, DD3, req 2.8, 2.9, 8.1–8.3: updates one credential's stored model list from a model-fetch Job. One
/// update per list key at a time (advisory lock <c>agent-models:&lt;list key&gt;</c>, 1 s, else 409); a failure keeps the
/// previous list and records the error; a cancelled update stores nothing (review-1 S2). Store writes use
/// <see cref="CancellationToken.None"/>, so a late cancel cannot lose a result already fetched.
/// </summary>
internal sealed class ModelListUpdateService(
    ModelFetchJobService fetch,
    AgentModelListStore store,
    IDistributedLockProvider locks,
    TimeProvider time,
    Serilog.ILogger log)
{
    internal const string NoModelsText = "The tool reported no models.";
    private const string Updated = "updated";
    private const string Failed = "failed";
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(1);

    private readonly Serilog.ILogger _log = log.ForContext<ModelListUpdateService>();

    /// <summary>
    /// Runs the update of <paramref name="credential"/> (a credential, or a list key). Throws <see cref="OperationCanceledException"/>
    /// when <paramref name="requestCt"/> is cancelled (the request is gone).
    /// </summary>
    public async Task<ModelListUpdateResult> UpdateAsync(string credential, CancellationToken requestCt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        var listKey = AgentModelLists.ListKeyOf(credential);
        var tool = AgentModelLists.ToolOfListKey(listKey) ?? listKey;
        IAsyncDisposable lease;
        using (var lockCts = CancellationTokenSource.CreateLinkedTokenSource(requestCt))
        {
            lockCts.CancelAfter(LockWait);
            try
            {
                lease = await locks.AcquireAsync(AgentModelList.KeyOf(listKey), lockCts.Token);
            }
            catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
            {
                return ModelListUpdateResult.Running;
            }
        }

        await using (lease)
        {
            using var activity = PipelineTelemetry.ActivitySource.StartActivity("ModelList.Update", ActivityKind.Internal);
            activity?.SetTag("gen_ai.provider.name", tool);

            ModelFetchOutcome outcome;
            try
            {
                outcome = await fetch.FetchModelsAsync(listKey, requestCt);
            }
            catch (OperationCanceledException) when (requestCt.IsCancellationRequested)
            {
                outcome = ModelFetchOutcome.Failed(ModelFetchReasons.Cancelled, "The model list update was cancelled.");
            }

            activity?.SetTag("k8s.job.name", outcome.JobName);
            if (outcome.Reason == ModelFetchReasons.Cancelled)
            {
                // Review-1 S2: a cancelled update stores nothing; it is counted and the request ends.
                RecordFailed(activity, listKey, outcome.JobName, ModelFetchReasons.Cancelled, outcome.Error ?? "");
                throw new OperationCanceledException(requestCt);
            }

            if (outcome.Error is not null)
                return await FailAsync(activity, listKey, outcome.JobName, outcome.Reason ?? ModelFetchReasons.JobFailed, outcome.Error);

            var entries = AgentModelLists.Normalize(outcome.Models, out var dropped);
            activity?.SetTag(PipelineTelemetry.ModelListAttributes.Dropped, dropped);
            if (entries.Count == 0)
                return await FailAsync(activity, listKey, outcome.JobName, ModelFetchReasons.NoModels, NoModelsText);

            await store.SaveListAsync(listKey, entries, outcome.JobName ?? "", time.GetUtcNow(), CancellationToken.None);
            PipelineTelemetry.RecordModelListUpdate(listKey, Updated, null);
            activity?.SetTag(PipelineTelemetry.ModelListAttributes.Count, entries.Count);
            activity?.SetTag(PipelineTelemetry.ModelListAttributes.Outcome, Updated);
            _log.Information("Model list update {Outcome}: {Tool} {ModelCount} models ({DroppedCount} dropped) via {JobName}",
                Updated, listKey, entries.Count, dropped, outcome.JobName);
            return new ModelListUpdateResult(await store.LoadAsync(listKey, CancellationToken.None), null, false);
        }
    }

    private async Task<ModelListUpdateResult> FailAsync(Activity? activity, string listKey, string? jobName, string reason, string error)
    {
        await store.RecordFailureAsync(listKey, error, time.GetUtcNow(), CancellationToken.None);
        RecordFailed(activity, listKey, jobName, reason, error);
        return new ModelListUpdateResult(null, error, false);
    }

    private void RecordFailed(Activity? activity, string listKey, string? jobName, string reason, string error)
    {
        PipelineTelemetry.RecordModelListUpdate(listKey, Failed, reason);
        activity?.SetTag(PipelineTelemetry.ModelListAttributes.Outcome, Failed);
        activity?.SetTag(PipelineTelemetry.ModelListAttributes.Reason, reason);
        activity?.SetStatus(ActivityStatusCode.Error, reason);
        _log.Warning("Model list update {Outcome}: {Tool} via {JobName}: {Reason} {Error}",
            Failed, listKey, jobName ?? "no job", reason, LogSanitizer.SanitizeForLog(error));
    }
}
