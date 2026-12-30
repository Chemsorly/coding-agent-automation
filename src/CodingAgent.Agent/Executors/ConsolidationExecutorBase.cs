using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Agent.Executors;

/// <summary>
/// Abstract base class for consolidation executors. Provides shared helper methods
/// for job ID validation, workspace path resolution, result construction,
/// agent execution with exit-code checking, and cancellation/error handling.
/// </summary>
public abstract class ConsolidationExecutorBase
{
    protected Serilog.ILogger Logger { get; }
    protected abstract string ExecutorName { get; }
    protected ConsolidationProgress? Progress { get; }

    protected ConsolidationExecutorBase(Serilog.ILogger logger, ConsolidationProgress? progress = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        Logger = logger;
        Progress = progress;
    }

    protected void TransitionTo(PipelineStep step) => Progress?.TransitionTo(step);

    protected ConsolidationJobResult? ValidateJobId(ConsolidationJobMessage job)
    {
        if (!Guid.TryParse(job.JobId, out _))
        {
            Logger.Warning("Invalid JobId format: {JobId}", job.JobId);
            return new ConsolidationJobResult
            {
                JobId = job.JobId,
                Success = false,
                ErrorMessage = "Invalid JobId format"
            };
        }
        return null;
    }

    /// <summary>
    /// The run's workspace, <c>{WorkspaceBaseDirectory}/{JobId}</c>, as a pipeline run works in
    /// <c>{WorkspaceBaseDirectory}/{RunId}</c>. Call it after <see cref="ValidateJobId"/>, which
    /// ensures the job id is a GUID.
    /// </summary>
    protected static string ResolveWorkspacePath(ConsolidationJobMessage job) =>
        Path.Combine(job.PipelineConfiguration.WorkspaceBaseDirectory, job.JobId);

    /// <summary>
    /// Runs <paramref name="write"/>, which writes the steering of the project and the repository, and reports what it
    /// wrote. A failed write is logged as a warning and the run goes on without it, as a pipeline run does.
    /// </summary>
    protected void WriteSteeringAndReport(
        Func<IReadOnlyList<string>> write, AgentProviderType providerType,
        string? claudeRulesDirectory, string? openCodeDirectory,
        string jobId, Action<string>? onOutputLine)
    {
        try
        {
            var written = write();
            if (written.Count > 0)
                onOutputLine?.Invoke(PipelineSteeringWriter.DescribeWritten(written, providerType, claudeRulesDirectory, openCodeDirectory));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "{ExecutorName} run {RunId} failed to write steering files, continuing without them", ExecutorName, jobId);
        }
    }

    /// <summary>
    /// Sends an agent request and, when the model provider answers with a rate limit or an overload, sends it again
    /// after the job's <c>TransientRetryDelay</c> (see <see cref="ProviderBusyRetry"/>), as a pipeline run does. A consolidation
    /// has no pipeline run, so unlike there nothing monitors the call for silence. Each retry is logged as a warning and
    /// shown as a "Model provider busy" output line. When the retries are used up, the last result is returned.
    /// Every agent call of a consolidation goes through here, so this is where each one gets the secrets of the project and the
    /// repository as environment variables, as the agent calls of a pipeline run do.
    /// </summary>
    protected Task<AgentResult> ExecuteWithProviderRetryAsync(
        IAgentProvider agentProvider,
        AgentRequest request,
        ConsolidationJobMessage job,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var retryDelay = job.PipelineConfiguration.TransientRetryDelay;
        var delaySeconds = (int)retryDelay.TotalSeconds;
        return ProviderBusyRetry.ExecuteAsync(
            (r, _, c) => agentProvider.ExecuteAsync(r, c, onOutputLine),
            request with { EnvironmentVariables = job.AgentSecrets },
            retryDelay,
            (result, consecutive, total) =>
            {
                Logger.Warning(
                    "{ExecutorName} run {RunId}: model provider busy ({ErrorCategory}), retry {Attempt}/{MaxRetries} in {DelaySeconds} s ({TotalRetries} in this call)",
                    ExecutorName, job.JobId, result.ErrorCategory, consecutive, ProviderBusyRetry.MaxConsecutiveRetries, delaySeconds, total);
                onOutputLine?.Invoke(
                    $"⏳ Model provider busy ({result.ErrorCategory}), retrying in {delaySeconds} s ({consecutive}/{ProviderBusyRetry.MaxConsecutiveRetries})");
            },
            ct);
    }

    /// <summary>
    /// Executes an agent request and checks the result for success. A provider rate limit or overload is retried first
    /// (<see cref="ExecuteWithProviderRetryAsync"/>).
    /// If the agent then exits with a non-zero code, logs a warning and returns a failure result.
    /// </summary>
    protected async Task<(AgentResult Result, ConsolidationJobResult? Failure)> ExecuteAgentAndCheckAsync(
        IAgentProvider agentProvider,
        AgentRequest request,
        ConsolidationJobMessage job,
        Action<string>? onOutputLine = null,
        string? usagePhase = null,
        CancellationToken ct = default)
    {
        var agentResult = await ExecuteWithProviderRetryAsync(agentProvider, request, job, onOutputLine, ct);

        if (usagePhase is not null) Progress?.AccumulateTokenUsage(agentResult, usagePhase);

        if (!agentResult.Success)
        {
            Logger.Warning("{ExecutorName} agent exited with code {ExitCode} for run {RunId}",
                ExecutorName, agentResult.ExitCode, job.JobId);
            return (agentResult, CreateFailureResult(job.JobId, $"Agent exited with code {agentResult.ExitCode}", FailureReason.ExitCodeFailure));
        }

        return (agentResult, null);
    }

    /// <summary>Records token usage from a <see cref="TokenUsage"/> into the run's totals.</summary>
    protected void RecordUsage(TokenUsage? usage, string phase) => Progress?.AccumulateTokenUsage(usage, phase);

    /// <summary>Records token usage from an <see cref="AgentResult"/> into the run's totals.</summary>
    protected void RecordUsage(AgentResult? result, string phase) => Progress?.AccumulateTokenUsage(result, phase);

    /// <summary>
    /// Wraps an async action with the standard cancellation and error handling pattern.
    /// Returns <see cref="CreateCancelledResult"/> on <see cref="OperationCanceledException"/>
    /// when the token is cancelled, or <see cref="CreateFailureResult"/> on any other exception.
    /// </summary>
    protected async Task<ConsolidationJobResult> WrapWithCancellationHandlingAsync(
        string jobId,
        Func<Task<ConsolidationJobResult>> action,
        CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return CreateCancelledResult(jobId);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "{ExecutorName} run {RunId} failed: {Message}", ExecutorName, jobId, ex.Message);
            return CreateFailureResult(jobId, ex.Message);
        }
    }

    protected static ConsolidationJobResult CreateFailureResult(string jobId, string errorMessage, FailureReason? failureCategory = null)
        => new() { JobId = jobId, Success = false, ErrorMessage = errorMessage, FailureCategory = failureCategory };

    protected static ConsolidationJobResult CreateCancelledResult(string jobId)
        => new() { JobId = jobId, Success = false, ErrorMessage = "Consolidation run was cancelled" };

    /// <summary>
    /// Wraps an async action with activity tracing. Creates an activity with the given name,
    /// sets the pipeline.run_id tag, and records error status on non-cancellation exceptions.
    /// </summary>
    protected static async Task<T> RunWithTracingAsync<T>(string activityName, string jobId, Func<Activity?, Task<T>> action)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity(activityName);
        activity?.SetTag("pipeline.run_id", jobId);
        try
        {
            return await action(activity);
        }
        // TODO: This filter excludes OperationCanceledException from error recording, which changes
        // telemetry behavior for BrainConsolidationExecutor and RefactoringExecutor (they previously
        // recorded OCE as activity errors). Verify this is acceptable for dashboards/alerts.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            throw;
        }
    }

    /// <summary>
    /// Wraps an async action with activity tracing (void-returning variant).
    /// </summary>
    protected static async Task RunWithTracingAsync(string activityName, string jobId, Func<Activity?, Task> action)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity(activityName);
        activity?.SetTag("pipeline.run_id", jobId);
        try
        {
            await action(activity);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            throw;
        }
    }
}
