using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// Shared execution helper for pipeline job execution with error handling.
/// Encapsulates the common try/catch pattern used by both <see cref="AgentWorkerService"/> (SignalR mode)
/// and <see cref="WorkItemAgentService"/> (K8s mode).
/// </summary>
/// <remarks>
/// Handles:
/// <list type="bullet">
///   <item>Successful completion — returns executor's result directly</item>
///   <item><see cref="OperationCanceledException"/> — returns Cancelled payload</item>
///   <item>General exceptions — returns Failed payload with exception message</item>
/// </list>
/// Callers retain control of lifecycle (slot management, completion reporting, exit codes).
/// </remarks>
public static class AgentJobRunner
{
    /// <summary>
    /// Delegate matching the ExecuteAsync signature shared by both <see cref="IPipelineExecutor"/>
    /// and <see cref="IWorkItemExecutor"/>.
    /// </summary>
    public delegate Task<JobCompletionPayload> PipelineExecuteDelegate(
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?>? onStepChanged,
        CancellationToken ct);

    /// <summary>
    /// Executes a pipeline job via the provided executor delegate, handling cancellation and errors uniformly.
    /// Always returns a <see cref="JobCompletionPayload"/> — never throws (except for <see cref="OperationCanceledException"/>
    /// when <paramref name="req"/>.<see cref="AgentJobExecutionRequest.RethrowOnSigterm"/> is cancelled).
    /// </summary>
    public static async Task<JobCompletionPayload> ExecuteAsync(AgentJobExecutionRequest req)
    {
        try
        {
            var payload = await req.Execute(req.Assignment, req.Connection, req.OutputBatcher, req.OnStepChanged, req.Ct);

            // Spec 056 DD11: a Failed run that stopped on a used-up quota or a rejected login says so.
            payload = req.ProviderFailureRecorder?.Attach(payload) ?? payload;

            // The pipeline turns a cancellation into a Cancelled payload. When SIGTERM caused it, the pod reports
            // nothing and exits non-zero, so the Job decides about a retry (decisions.md, "Agent Jobs").
            if (payload.FinalStep == PipelineStep.Cancelled
                && req.RethrowOnSigterm != default && req.RethrowOnSigterm.IsCancellationRequested)
            {
                throw new OperationCanceledException(req.RethrowOnSigterm);
            }

            return payload;
        }
        catch (OperationCanceledException) when (req.RethrowOnSigterm != default && req.RethrowOnSigterm.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new JobCompletionPayload
            {
                FinalStep = PipelineStep.Cancelled,
                CompletedAt = DateTimeOffset.UtcNow,
                // RunMode: DetectReworkStep has not run at this point (exception fired before or during
                // step execution setup). LinkedPullRequest from the assignment is the best available signal.
                // RunMode.Retry (draft-only) is not detectable here; assignment carries no draft-PR marker.
                RunMode = req.Assignment.LinkedPullRequest is not null ? RunMode.Rework : RunMode.New,
                FinalLabel = req.CancelledLabel,
                HarnessVersion = Environment.GetEnvironmentVariable(AgentDefaults.EnvServiceVersion)
            };
        }
        catch (Exception ex)
        {
            // Spec 056 DD16 (V11): a provider whose credential is missing fails here, before any agent call; the
            // recorder holds the auth failure its ValidateAsync recorded.
            var failed = new JobCompletionPayload
            {
                FinalStep = PipelineStep.Failed,
                FailureReason = ex.Message,
                CompletedAt = DateTimeOffset.UtcNow,
                // RunMode: same reasoning as OperationCanceledException path above.
                RunMode = req.Assignment.LinkedPullRequest is not null ? RunMode.Rework : RunMode.New,
                HarnessVersion = Environment.GetEnvironmentVariable(AgentDefaults.EnvServiceVersion)
            };
            return req.ProviderFailureRecorder?.Attach(failed) ?? failed;
        }
    }

    /// <summary>
    /// Executes a pipeline job via the provided executor delegate (backward-compatible overload).
    /// </summary>
    public static Task<JobCompletionPayload> ExecuteAsync( // NOSONAR S107 — convenience overload delegates to AgentJobExecutionRequest
        PipelineExecuteDelegate execute,
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?> onStepChanged,
        string? cancelledLabel = null,
        CancellationToken rethrowOnSigterm = default,
        CancellationToken ct = default)
        => ExecuteAsync(new AgentJobExecutionRequest(execute, assignment, connection, outputBatcher, onStepChanged, cancelledLabel, ProviderFailureRecorder: null, Ct: ct, RethrowOnSigterm: rethrowOnSigterm));

    /// <summary>Convenience overload accepting <see cref="IPipelineExecutor"/> directly.</summary>
    public static Task<JobCompletionPayload> ExecuteAsync( // NOSONAR S107 — convenience overload delegates to AgentJobExecutionRequest
        IPipelineExecutor executor,
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?> onStepChanged,
        string? cancelledLabel = null,
        CancellationToken rethrowOnSigterm = default,
        CancellationToken ct = default)
        => ExecuteAsync(executor.ExecuteAsync, assignment, connection, outputBatcher, onStepChanged, cancelledLabel, rethrowOnSigterm, ct);

    // ── Backward-compatible overload (used by tests without OutputBatcher) ──

    /// <summary>
    /// Simplified overload that creates an internal <see cref="OutputBatcher"/> (without OnFlush wiring).
    /// Useful for testing or when output streaming is not needed.
    /// </summary>
    public static async Task<JobCompletionPayload> ExecuteAsync(
        IPipelineExecutor executor,
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        Action<PipelineStep?> onStepChanged,
        CancellationToken rethrowOnSigterm = default,
        CancellationToken ct = default)
    {
        await using var outputBatcher = new OutputBatcher();
        return await ExecuteAsync(executor, assignment, connection, outputBatcher, onStepChanged, rethrowOnSigterm: rethrowOnSigterm, ct: ct);
    }
}

/// <summary>
/// Groups the parameters for <see cref="AgentJobRunner.ExecuteAsync"/>
/// to reduce method parameter count (S107).
/// </summary>
public sealed record AgentJobExecutionRequest(
    AgentJobRunner.PipelineExecuteDelegate Execute,
    JobAssignmentMessage Assignment,
    Func<HubConnection> Connection,
    OutputBatcher OutputBatcher,
    Action<PipelineStep?>? OnStepChanged,
    string? CancelledLabel = null,
    ProviderFailureRecorder? ProviderFailureRecorder = null,
    CancellationToken Ct = default,
    CancellationToken RethrowOnSigterm = default);
