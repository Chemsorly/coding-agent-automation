using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// Encapsulates all SignalR communication concerns for pipeline execution.
/// Owns the <see cref="SemaphoreSlim"/> used to serialize fire-and-forget sends,
/// the <c>*InternalAsync</c> methods that perform the actual hub calls, and
/// static helpers (<see cref="BuildStepMetadata"/>, <see cref="MaskSecretsInOutput"/>).
/// </summary>
/// <remarks>
/// <para>Extracted from <see cref="LocalPipelineExecutor"/> to separate communication
/// from orchestration. The reporter is instantiated per-job in
/// <c>ExecutePipelineStepsAsync</c> and disposed via <see cref="IAsyncDisposable"/>
/// which drains in-flight sends before releasing the semaphore.</para>
/// <para>Two distinct step transition paths exist:</para>
/// <list type="bullet">
///   <item><see cref="TransitionToInternalAsync"/> — fire-and-forget via <c>SendAsync</c>,
///     serialized through the semaphore, includes metadata from <see cref="BuildStepMetadata"/>.</item>
///   <item><see cref="ReportStepTransitionAsync"/> — awaited via <c>InvokeAsync</c>,
///     no semaphore, no metadata. Used during PR creation only.</item>
/// </list>
/// </remarks>
public sealed class PipelineSignalRReporter : IAsyncDisposable
{
    private readonly SemaphoreSlim _signalrLock = new(1, 1);
    private readonly HubConnectionSource _connection;
    private readonly OutputBatcher _outputBatcher;
    private readonly string _jobId;
    private readonly PipelineRun _run;
    private readonly Action<PipelineStep?>? _onStepChanged;
    private readonly Serilog.ILogger _logger;
    private int _disposed;

    public PipelineSignalRReporter(
        HubConnectionSource connection,
        OutputBatcher outputBatcher,
        string jobId,
        PipelineRun run,
        Action<PipelineStep?>? onStepChanged,
        Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(outputBatcher);
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(logger);

        _connection = connection;
        _outputBatcher = outputBatcher;
        _jobId = jobId;
        _run = run;
        _onStepChanged = onStepChanged;
        _logger = logger;
    }

    // ── Fire-and-forget delegate methods (serialized via semaphore) ──────

    /// <summary>
    /// Fire-and-forget step transition. Serialized via the internal semaphore.
    /// </summary>
    public void TransitionTo(PipelineStep step, CancellationToken ct)
        => _ = SerializedSendAsync(_signalrLock, () => TransitionToInternalAsync(step, ct), ct);

    /// <summary>
    /// Fire-and-forget output line emission with secret masking.
    /// Synchronously writes a Serilog entry at <see cref="Serilog.Events.LogEventLevel.Information"/>
    /// <em>before</em> the fire-and-forget continuation is discarded so that Serilog's
    /// <see cref="Serilog.Context.LogContext"/> (including <c>StepName</c> pushed by
    /// <c>PipelineStepRunner.ExecuteAsync</c> and <c>PipelineRunId</c> pushed by
    /// <c>LocalPipelineExecutor.ExecutePipelineStepsAsync</c>) is still in scope on this
    /// synchronous call site. All pipeline step output lines are therefore queryable in
    /// Grafana by <c>PipelineRunId</c>.
    /// </summary>
    public void EmitOutputLine(string line, PipelineStepContext? context, CancellationToken ct)
    {
        var masked = MaskSecretsInOutput(line, context);
        _logger.Information("[output] {Line}", masked);  // StepName and PipelineRunId are still in LogContext here
        _ = EmitOutputLineInternalAsync(masked, ct);
    }

    /// <summary>
    /// Fire-and-forget quality gate result reporting. Serialized via the internal semaphore.
    /// </summary>
    public void ReportQualityGateResult(QualityGateReport report, CancellationToken ct)
        => _ = SerializedSendAsync(_signalrLock, () => ReportQualityGateResultInternalAsync(report, ct), ct);

    /// <summary>
    /// Fire-and-forget pipeline run event reporting (CI retrigger, CI wait, agent stall).
    /// Serialized via the internal semaphore.
    /// </summary>
    public void ReportPipelineRunEvent(PipelineRunEventReport report, CancellationToken ct)
        => _ = SerializedSendAsync(_signalrLock, () => ReportPipelineRunEventInternalAsync(report, ct), ct);

    // ── Awaited SignalR calls (no semaphore, uses InvokeAsync) ───────────

    /// <summary>
    /// Reports brain sync result to the orchestrator. Awaited (not fire-and-forget).
    /// </summary>
    public async Task ReportBrainSyncResultAsync(bool contextLoaded, int fileCount, CancellationToken ct)
    {
        try { await _connection.Current.InvokeAsync(HubMethodNames.ReportBrainSyncResult, _jobId, contextLoaded, fileCount, ct); }
        catch (Exception ex) { _logger.Warning(ex, "Failed to report brain sync result"); }
    }

    /// <summary>
    /// Reports a step transition to the orchestrator via SignalR, updating the run's current step.
    /// Uses <c>InvokeAsync</c> (awaited) and does NOT use the semaphore or metadata.
    /// Used during PR creation only.
    /// Failures are logged as warnings and do not propagate — step transitions are best-effort.
    /// </summary>
    internal async Task ReportStepTransitionAsync(PipelineStep step, CancellationToken ct)
    {
        _run.CurrentStep = step;
        try
        {
            await _connection.Current.InvokeAsync(HubMethodNames.ReportStepTransition, _jobId, step, DateTimeOffset.UtcNow, (Dictionary<string, string>?)null, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to report step transition to {Step}", step);
        }
    }

    // ── Internal async implementation methods ────────────────────────────

    /// <summary>
    /// Reports a pipeline step transition with metadata. Updates run state, notifies the callback,
    /// and sends the transition to the orchestrator via SignalR. Failures are logged as warnings.
    /// </summary>
    internal async Task TransitionToInternalAsync(PipelineStep step, CancellationToken ct)
    {
        try
        {
            _run.CurrentStep = step;
            if (step is not (PipelineStep.Failed or PipelineStep.Cancelled)
                && StepOrder.GetOrder(step) > StepOrder.GetOrder(_run.HighWaterMark))
                _run.HighWaterMark = step;

            _onStepChanged?.Invoke(step);

            var metadata = BuildStepMetadata(_run, step);
            await _connection.Current.SendAsync(HubMethodNames.ReportStepTransition, _jobId, step, DateTimeOffset.UtcNow, metadata, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to report step transition to {Step}", step);
        }
    }

    /// <summary>
    /// Enqueues an output line to the run and batches it for delivery.
    /// Failures are logged as warnings.
    /// </summary>
    internal async Task EmitOutputLineInternalAsync(string line, CancellationToken ct)
    {
        try
        {
            _run.OutputLines.Enqueue(line);
            await _outputBatcher.AddLineAsync(line, ct);
        }
        catch (Exception ex) { _logger.Warning(ex, "Failed to batch output line"); }
    }

    /// <summary>
    /// Reports a quality gate result to the orchestrator via SignalR.
    /// Failures are logged as warnings.
    /// </summary>
    internal async Task ReportQualityGateResultInternalAsync(QualityGateReport report, CancellationToken ct)
    {
        try { await _connection.Current.SendAsync(HubMethodNames.ReportQualityGateResult, _jobId, report, ct); }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to report quality gate result");
        }
    }

    /// <summary>
    /// Reports a pipeline run event (CI retrigger, CI wait, agent stall) to the orchestrator via SignalR.
    /// Failures are logged as warnings — best-effort, does not affect pipeline outcome.
    /// </summary>
    internal async Task ReportPipelineRunEventInternalAsync(PipelineRunEventReport report, CancellationToken ct)
    {
        try { await _connection.Current.SendAsync(HubMethodNames.ReportPipelineRunEvent, _jobId, report, ct); }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to report pipeline run event (kind={Kind})", report.Kind);
        }
    }

    // ── Static helpers ──────────────────────────────────────────────────

    /// <summary>
    /// Serializes a fire-and-forget SignalR send behind a semaphore to guarantee ordering.
    /// Catches <see cref="OperationCanceledException"/> and <see cref="ObjectDisposedException"/>
    /// from the semaphore wait since callers discard the task — these are expected during shutdown.
    /// </summary>
    internal static async Task SerializedSendAsync(SemaphoreSlim signalrLock, Func<Task> send, CancellationToken ct)
    {
        try
        {
            await signalrLock.WaitAsync(ct);
        }
        catch (ObjectDisposedException) { return; }
        catch (OperationCanceledException) { return; }

        try { await send(); }
        finally
        {
#pragma warning disable S108 // Intentional: semaphore already disposed during pipeline teardown; release is a no-op.
            try { signalrLock.Release(); }
            catch (ObjectDisposedException) { /* Already disposed. */ }
#pragma warning restore S108
        }
    }

    /// <summary>
    /// Masks known secret values in pipeline output. If no secrets are populated on the context
    /// (i.e., before <see cref="RunEnvironmentSetupStep"/> runs), the output passes through unchanged.
    /// Values shorter than 4 characters are not masked to avoid excessive false-positive redaction.
    /// </summary>
    internal static string MaskSecretsInOutput(string output, PipelineStepContext? context)
    {
        if (context?.InjectedSecrets is not { Count: > 0 })
            return output;

        foreach (var (_, value) in context.InjectedSecrets)
        {
            if (value.Length >= 4)
                output = output.Replace(value, "***");
        }
        return output;
    }

    /// <summary>
    /// Builds metadata dictionary from the current run state to send with step transitions.
    /// Includes data from the just-completed step so the UI can display it in real-time.
    /// </summary>
    internal static Dictionary<string, string>? BuildStepMetadata(PipelineRun run, PipelineStep newStep)
    {
        // When transitioning TO a new step, the previous step just completed.
        // Include data that the previous step produced.
        Dictionary<string, string>? metadata = null;

        void Add(string key, string? value)
        {
            if (value is null) return;
            metadata ??= new Dictionary<string, string>();
            metadata[key] = value;
        }

        AddBranchAndBaselineMetadata(run, newStep, Add);
        AddBrainSkillsMetadata(run, Add);
        AddCodeChangeMetadata(run, newStep, Add);
        AddCodeReviewMetadata(run, newStep, Add);
        AddDecompositionMetadata(run, newStep, Add);
        AddCostAndRetryMetadata(run, Add);

        return metadata;
    }

    private static void AddBranchAndBaselineMetadata(PipelineRun run, PipelineStep newStep, Action<string, string?> add)
    {
        if (StepOrder.GetOrder(newStep) > StepOrder.GetOrder(PipelineStep.CreatingBranch) && !string.IsNullOrEmpty(run.BranchName))
            add("BranchName", run.BranchName);
        if (StepOrder.GetOrder(newStep) > StepOrder.GetOrder(PipelineStep.VerifyingBaseline) && run.BaselineHealthPassed.HasValue)
            add("BaselineHealthPassed", run.BaselineHealthPassed.Value.ToString());
        if (StepOrder.GetOrder(newStep) > StepOrder.GetOrder(PipelineStep.AnalyzingCode) && run.AnalysisSkipped)
            add("AnalysisSkipped", "true");
    }

    // Sent with every step once known, so a run that dies without a final report keeps them.
    private static void AddBrainSkillsMetadata(PipelineRun run, Action<string, string?> add)
    {
        if (run.BrainSkillsResult is null)
            return;
        add("BrainSkillsResult", run.BrainSkillsResult);
        if (run.BrainSkillsBytes is { } bytes)
            add("BrainSkillsBytes", bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (run.BrainSkillsCommit is not null)
            add("BrainSkillsCommit", run.BrainSkillsCommit);
    }

    private static void AddCodeChangeMetadata(PipelineRun run, PipelineStep newStep, Action<string, string?> add)
    {
        if (StepOrder.GetOrder(newStep) > StepOrder.GetOrder(PipelineStep.GeneratingCode) && run.FilesChangedCount > 0)
        {
            add("FilesChangedCount", run.FilesChangedCount.ToString());
            add("LinesAdded", run.LinesAdded.ToString());
            add("LinesRemoved", run.LinesRemoved.ToString());
        }
    }

    private static void AddCodeReviewMetadata(PipelineRun run, PipelineStep newStep, Action<string, string?> add)
    {
        // TODO: AddCodeReviewMetadata was converted to StepOrder.GetOrder in the same pass as the three
        // methods named in issue #2460, but it was out of scope and has no RunningEnvironmentSetup-edge-case
        // test. ReviewingCode has ordinal 9 and logical order 10 (they differ). Verify that no out-of-order
        // step can fire at the ReviewingCode logical position, and add a regression test if needed.
        if (StepOrder.GetOrder(newStep) >= StepOrder.GetOrder(PipelineStep.ReviewingCode))
        {
            if (run.CodeReviewIterationsTotal > 0)
                add("CodeReviewIterationsTotal", run.CodeReviewIterationsTotal.ToString());
            if (run.CodeReviewIterationsCompleted > 0)
                add("CodeReviewIterationsCompleted", run.CodeReviewIterationsCompleted.ToString());
            if (run.CodeReviewIterationInProgress > 0)
                add("CodeReviewIterationInProgress", run.CodeReviewIterationInProgress.ToString());
        }

        if (run.CodeReviewCriticalCount > 0)
            add("CodeReviewCriticalCount", run.CodeReviewCriticalCount.ToString());
        if (run.CodeReviewWarningCount > 0)
            add("CodeReviewWarningCount", run.CodeReviewWarningCount.ToString());
        if (run.CodeReviewSuggestionCount > 0)
            add("CodeReviewSuggestionCount", run.CodeReviewSuggestionCount.ToString());
        if (run.CodeReviewAgentsRun.Count > 0)
            add("CodeReviewAgentsRun", string.Join("\x1F", run.CodeReviewAgentsRun));
    }

    private static void AddDecompositionMetadata(PipelineRun run, PipelineStep newStep, Action<string, string?> add)
    {
        if (StepOrder.GetOrder(newStep) > StepOrder.GetOrder(PipelineStep.DownloadingOpenIssues) && run.OpenIssuesDownloaded > 0)
            add("OpenIssuesDownloaded", run.OpenIssuesDownloaded.ToString());
        if (StepOrder.GetOrder(newStep) > StepOrder.GetOrder(PipelineStep.CreatingIssues) && run.DecompositionSubIssuesAttempted > 0)
        {
            add("DecompositionSubIssuesCreated", run.DecompositionSubIssuesCreated.ToString());
            add("DecompositionSubIssuesAttempted", run.DecompositionSubIssuesAttempted.ToString());
        }
    }

    private static void AddCostAndRetryMetadata(PipelineRun run, Action<string, string?> add)
    {
        if (run.RetryCount > 0)
            add("RetryCount", run.RetryCount.ToString());
        if (run.InfrastructureRetryCount > 0)
            add("InfrastructureRetryCount", run.InfrastructureRetryCount.ToString());
        if (run.TotalTokens > 0)
            add("TotalTokens", run.TotalTokens.ToString());
        if (run.TotalCost is > 0m)
            add("TotalCost", run.TotalCost.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // ── IAsyncDisposable ────────────────────────────────────────────────

    /// <summary>
    /// Drains in-flight serialized sends before disposing the semaphore. Idempotent —
    /// second and subsequent calls return immediately without side effects.
    /// <see cref="SerializedSendAsync"/> catches <see cref="ObjectDisposedException"/>,
    /// so tasks arriving after disposal are handled gracefully without unobserved exceptions.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { await _signalrLock.WaitAsync(CancellationToken.None); _signalrLock.Release(); }
        catch { /* best-effort drain */ }
        _signalrLock.Dispose();
    }
}
