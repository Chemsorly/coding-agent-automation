using System.Diagnostics;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace CodingAgent.Agent;

/// <summary>
/// K8s-mode BackgroundService that orchestrates a single work item lifecycle:
/// HTTP GET assignment → exit 0 if terminal → POST Running → connect SignalR for logs/tokens
/// → execute pipeline → POST terminal status.
/// </summary>
/// <remarks>
/// Replaces <see cref="AgentWorkerService"/> in K8s mode. The agent is ephemeral —
/// one pod per work item, exits after completion.
/// Uses <see cref="AgentConnectionManager"/> for shared connection lifecycle (heartbeat,
/// resilience, reconnection, CancelJob handling, deregistration).
/// Uses <see cref="IWorkItemExecutor"/> for unified task execution (routes by TaskType internally).
/// <para>
/// Exit code contract: the pod exits 0 exactly when the run's outcome is recorded (or the work
/// item was already terminal), whatever that outcome was, so Kubernetes starts no further pod.
/// Any other exit is non-zero and leaves the retry to the Job: crashes count against its
/// backoffLimit, drains and evictions do not (see <c>JobSpecBuilder</c>). The agent never reports
/// a status for SIGTERM; a server-side stop has already written one, and any other SIGTERM is
/// a disruption the Job retries.
/// </para>
/// </remarks>
public sealed class WorkItemAgentService : BackgroundService, IAgentService
{
    /// <summary>128 + SIGTERM: the pod was stopped before the run's outcome was recorded.</summary>
    private const int ExitCodeTerminated = 143;

    private readonly string _workItemId;
    private readonly IWorkItemLifecycleClient _workItemClient;
    private readonly IAgentConnectionManager _connectionManager;
    private readonly IWorkItemExecutor _workItemExecutor;
    private readonly IJobCompletionReporter _completionReporter;
    private readonly AgentId _agentId;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IServiceProvider? _serviceProvider;
    private readonly Serilog.ILogger _logger;
    private readonly ProviderFailureRecorder? _failureRecorder;
    private readonly IOpenCodeServer? _openCodeServer;

    private volatile CancellationTokenSource? _pipelineCts;

    /// <summary>Pause between attempts while the control plane gives no HTTP response.</summary>
    internal TimeSpan ControlPlaneRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    public WorkItemAgentService(WorkItemAgentServiceDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(deps.WorkItemId);
        ArgumentNullException.ThrowIfNull(deps.WorkItemClient);
        ArgumentNullException.ThrowIfNull(deps.ConnectionManager);
        ArgumentNullException.ThrowIfNull(deps.WorkItemExecutor);
        ArgumentNullException.ThrowIfNull(deps.CompletionReporter);
        ArgumentNullException.ThrowIfNull(deps.Lifetime);
        ArgumentNullException.ThrowIfNull(deps.Logger);

        _workItemId = deps.WorkItemId;
        _workItemClient = deps.WorkItemClient;
        _workItemExecutor = deps.WorkItemExecutor;
        _completionReporter = deps.CompletionReporter;
        // TODO: Validate agentId.Value is not null/empty — default(AgentId) would propagate null.
        _agentId = deps.AgentId;
        _lifetime = deps.Lifetime;
        _serviceProvider = deps.ServiceProvider;
        _logger = deps.Logger;
        _failureRecorder = deps.ProviderFailureRecorder;
        _openCodeServer = deps.OpenCodeServer;

        // Use the injected connection manager
        _connectionManager = deps.ConnectionManager;

        // Wire CancelJob to cancel the pipeline
        _connectionManager.OnCancelJobReceived += HandleCancelJobAsync;
        _connectionManager.OnForceDisconnect += HandleForceDisconnectAsync;
    }

    /// <inheritdoc/>
    public bool IsBusy => _pipelineCts is not null && !_pipelineCts.IsCancellationRequested;

    /// <inheritdoc/>
    public PipelineStep? CurrentStep => null; // K8s mode doesn't track steps at the service level (delegated to IWorkItemExecutor)

    /// <inheritdoc/>
    public bool IsConnected => _connectionManager.IsConnected;

    /// <inheritdoc/>
    public void CancelCurrentJob() => CancelPipeline();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Restore the W3C trace context propagated from the API via the TRACEPARENT env var.
        // JobSpecBuilder injects TRACEPARENT when the K8s Job is created so the worker's root
        // span becomes a child of the API request span rather than starting a new disconnected trace.
        // PipelineTelemetry.ExtractTraceContext handles missing/invalid values by returning default.
        var traceParentEnv = Environment.GetEnvironmentVariable("TRACEPARENT");
        var parentContext = default(ActivityContext);
        if (!string.IsNullOrEmpty(traceParentEnv))
            parentContext = PipelineTelemetry.ExtractTraceContext(
                new Dictionary<string, string> { ["traceparent"] = traceParentEnv });

        using var activity = PipelineTelemetry.ActivitySource.StartActivity(
            "WorkItemAgent.Execute",
            ActivityKind.Consumer,
            parentContext);
        activity?.SetTag("work_item_id", _workItemId);
        activity?.SetTag("agent_id", _agentId.Value);

        int exitCode = 1;
        try
        {
            exitCode = await RunWorkItemLifecycleAsync(stoppingToken);
        }
        catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
        {
            _logger.Information(ex, "WorkItemAgentService stopped by SIGTERM for work item {WorkItemId}; no status posted", _workItemId);
            exitCode = ExitCodeTerminated;
        }
        catch (WorkItemFetchException ex)
        {
            _logger.Error(ex, "Failed to fetch assignment for work item {WorkItemId}", _workItemId);
            exitCode = 1;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "WorkItemAgentService failed for work item {WorkItemId}", _workItemId);
            exitCode = 1;
        }
        finally
        {
            // Graceful deregistration + connection cleanup
            await _connectionManager.DisposeAsync();

            activity?.SetTag("exit_code", exitCode);
            if (exitCode != 0)
                activity?.SetStatus(ActivityStatusCode.Error);

            // Flush OTLP metrics and traces before triggering host shutdown.
            // Without this, the PeriodicExportingMetricReader (60s default interval) may not
            // have exported the counters recorded by PipelineRunInstrumentation.Dispose().
            // The host's own shutdown sequence also flushes, but is subject to SIGKILL race
            // if the K8s pod's terminationGracePeriodSeconds expires during shutdown.
            await FlushTelemetryProvidersAsync();

            // Set the process exit code and stop the host
            Environment.ExitCode = exitCode;
            _lifetime.StopApplication();
        }
    }

    private Task FlushTelemetryProvidersAsync()
    {
        if (_serviceProvider is null)
        {
            _logger.Warning("ServiceProvider is null — cannot flush OpenTelemetry providers before exit");
            return Task.CompletedTask;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            var meterProvider = _serviceProvider.GetService<MeterProvider>();
            if (meterProvider is not null)
            {
                var metricsFlushed = meterProvider.ForceFlush(timeoutMilliseconds: 5000);
                if (!metricsFlushed)
                {
                    _logger.Warning(
                        "OTLP metrics flush timed out for work item {WorkItemId} — some metrics (e.g. pipeline_decomposition_duration_seconds) " +
                        "may be missing from Grafana. Verify OTEL_EXPORTER_OTLP_ENDPOINT is set and the otel-headers Secret key exists in the cluster.",
                        _workItemId);
                }
            }
            else
            {
                _logger.Warning("MeterProvider not available in DI container — OTLP metrics will not be flushed before exit. " +
                    "Ensure OpenTelemetry is configured via AddOpenTelemetry().WithMetrics() in Program.cs");
            }

            var remaining = Math.Max(500, 2000 - (int)sw.ElapsedMilliseconds);
            // TODO: The metrics flush timeout was increased to 5000ms but the traces budget
            // is still calculated as Math.Max(500, 2000 - sw.ElapsedMilliseconds). If the
            // metrics flush actually times out (taking ~5000ms), this clamps the traces window
            // to 500ms. Consider using a separate stopwatch for the traces budget, or increasing
            // the total window to (metricsTimeout + tracesTimeout) with independent budgets.
            var tracerProvider = _serviceProvider.GetService<TracerProvider>();
            if (tracerProvider is not null)
            {
                // TODO: TracerProvider.ForceFlush() also returns bool (true = success, false = timeout).
                // For consistency with the metrics flush, capture the return value and log a Warning
                // when it returns false so that trace export failures are observable in pod logs.
                tracerProvider.ForceFlush(timeoutMilliseconds: remaining);
            }
            else
            {
                _logger.Warning("TracerProvider not available in DI container — OTLP traces will not be flushed before exit");
            }
        }
        catch (ObjectDisposedException ex)
        {
            _logger.Warning(ex, "OpenTelemetry provider already disposed during flush — metrics from this run may be lost");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to flush OpenTelemetry providers before shutdown");
        }
        return Task.CompletedTask;
    }

    private async Task<int> RunWorkItemLifecycleAsync(CancellationToken ct)
    {
        // Step 1: Fetch assignment
        _logger.Information("Fetching assignment for work item {WorkItemId}", _workItemId);
        var assignment = await RetryWhileControlPlaneUnreachableAsync(
            () => _workItemClient.GetAssignmentAsync(_workItemId, ct), "fetch the assignment", ct);

        if (assignment is null)
        {
            // Terminal status — previous attempt already reported. Exit 0.
            _logger.Information("Work item {WorkItemId} already terminal, exiting cleanly", _workItemId);
            return 0;
        }

        _logger.Information("Received assignment for work item {WorkItemId}: issue={IssueIdentifier}, runType={RunType}",
            _workItemId, assignment.IssueIdentifier, assignment.RunType);

        if (_openCodeServer is not null)
        {
            var repoConfig = assignment.ProviderConfigs.TryGetProviderConfig(assignment.RepoProviderConfigId);
            var (secrets, _) = RunEnvironmentSetupStep.MergeSecrets(assignment.ProjectSecrets, repoConfig?.Secrets);
            try { await _openCodeServer.StartAsync(secrets, ct); }
            catch (InvalidOperationException ex)
            {
                _logger.Error(ex, "OpenCode server failed to start for work item {WorkItemId}; exiting so the Job retries", _workItemId);
                return 1;
            }
        }

        // Step 2: POST Running
        var runningUpdate = new WorkItemStatusUpdate
        {
            Status = "Running",
            AgentId = _agentId.Value
        };
        var accepted = await RetryWhileControlPlaneUnreachableAsync(
            () => _workItemClient.PostStatusAsync(_workItemId, runningUpdate, ct), "post Running", ct);
        if (!accepted)
        {
            _logger.Warning("Status transition to Running was rejected for work item {WorkItemId} — aborting (work item already terminal or invalid state)", _workItemId);
            return 1;
        }

        // Step 3: Connect, register, and start heartbeat via AgentConnectionManager
        // T11: AGENT_LABELS can also be read from AgentRuntimeOptions (registered in DI) — consolidation tracked as future work.
        var labelsEnv = Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentLabels) ?? string.Empty;
        var labels = labelsEnv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList()
            .AsReadOnly();

        var registration = new AgentRegistrationMessage
        {
            AgentId = _agentId,
            Hostname = Environment.MachineName,
            Labels = labels,
            ActiveJob = ActiveJobStateFactory.Create(
                _workItemId, assignment, PipelineStep.Created, DateTimeOffset.UtcNow)
        };

        try
        {
            await _connectionManager.ConnectAndRegisterAsync(registration, ct);
            _logger.Information("Registered agent {AgentId} with orchestrator hub (ActiveJob={WorkItemId})",
                _agentId.Value, _workItemId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Nothing has run yet, so no outcome is reported: the pod exits non-zero and the Job
            // starts another one. A persistent failure ends in BackoffLimitExceeded, which the
            // JobController records as the work item's failure.
            // A 404 on the SignalR negotiate endpoint means the hub route is unreachable —
            // either the API pod is mid-rollout, the OrchestratorUrl is wrong, or the hub
            // was never registered (startup ordering issue). Log the hub URL explicitly so
            // the cause is visible in pod logs without needing to cross-reference other pods.
            var is404 = ex.Message.Contains("404") || ex.Message.Contains("Not Found");
            if (is404)
            {
                _logger.Error(ex,
                    "SignalR hub negotiate returned 404 for work item {WorkItemId} — hub route unreachable. " +
                    "Check that OrchestratorUrl ({OrchestratorUrl}) points to the API service (port 8080) " +
                    "and that the API pod is fully ready. Exiting so the Job retries.",
                    _workItemId,
                    Environment.GetEnvironmentVariable(AgentDefaults.EnvOrchestratorUrl) ?? "(not set)");
            }
            else
            {
                _logger.Error(ex, "Failed to connect/register for work item {WorkItemId}, exiting so the Job retries", _workItemId);
            }
            return 1;
        }

        // Step 4: Execute work item via unified executor
        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pipelineCts = pipelineCts;
        var pipelineCt = pipelineCts.Token;

        await using var outputBatcher = OutputBatcherHubExtensions.CreateWithHubFlush(
            lines => _connectionManager.InvokeAsync(
                (conn, token) => conn.InvokeAsync(HubMethodNames.ReportOutputLines, assignment.JobId, lines, token), ct),
            _logger,
            "Failed to send output lines batch via SignalR");

        var completion = await AgentJobRunner.ExecuteAsync(new AgentJobExecutionRequest(
            _workItemExecutor.ExecuteAsync, assignment,
            new HubConnectionSource(() => _connectionManager.Connection), outputBatcher,
            step => _connectionManager.UpdateCurrentStep(step),
            Ct: pipelineCt, RethrowOnSigterm: ct, ProviderFailureRecorder: _failureRecorder));

        // Step 5: Report completion via unified reporter. Once the outcome is recorded the pod exits 0,
        // whatever the outcome was, so the Job starts no further pod. Failing to record it exits
        // non-zero so the Job tries again.
        try
        {
            await RetryWhileControlPlaneUnreachableAsync(async () =>
            {
                await _completionReporter.ReportCompletionAsync(assignment.JobId, completion, CancellationToken.None);
                return true;
            }, "report completion", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error(ex, "Failed to report completion for work item {WorkItemId}, exiting non-zero", _workItemId);
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// Runs a control-plane call, repeating it while the API gives no HTTP response at all. An
    /// unreachable API is an outage, not a failure of this pod: exiting would spend the Job's
    /// backoffLimit on a healthy pod. SIGTERM and the Job's activeDeadlineSeconds bound the wait.
    /// An HTTP error response is not retried here; it propagates as before.
    /// </summary>
    private async Task<T> RetryWhileControlPlaneUnreachableAsync<T>(Func<Task<T>> call, string operation, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                return await call();
            }
            catch (Exception ex) when (ex is WorkItemFetchException { IsUnreachable: true } or WorkItemStatusPostException { IsUnreachable: true })
            {
                _logger.Warning(ex,
                    "Control plane unreachable while trying to {Operation} for work item {WorkItemId} (attempt {Attempt}); retrying in {Delay}",
                    operation, _workItemId, attempt, ControlPlaneRetryDelay);
                await Task.Delay(ControlPlaneRetryDelay, ct);
            }
        }
    }

    /// <summary>
    /// Cancels the running pipeline. Called from the SIGTERM handler.
    /// </summary>
    internal void CancelPipeline()
    {
        try { _pipelineCts?.Cancel(); }
        catch (ObjectDisposedException) { /* Intentional: CTS already disposed (pipeline completed); cancellation is a no-op. */ }
    }

    private Task HandleCancelJobAsync(string jobId)
    {
        _logger.Information("Received CancelJob for {JobId}, cancelling pipeline", jobId);
        CancelPipeline();
        return Task.CompletedTask;
    }

    private Task HandleForceDisconnectAsync()
    {
        _logger.Warning("Received ForceDisconnect, cancelling pipeline for graceful shutdown");
        CancelPipeline();
        return Task.CompletedTask;
    }

}
