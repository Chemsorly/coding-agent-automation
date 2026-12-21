using System.Collections.Concurrent;
using System.Text.Json;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Orchestration.Redis;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.Health;

/// <summary>
/// Manages the model-fetch requests of model list updates by delegating to a model-fetch agent via <see cref="IAgentCommunication"/>.
/// Spec 058 F3, DD6: nothing is cached (the stored model list is the cache, every update runs a Job), and a result is
/// accepted only from the agent the request was sent to.
///
/// <para>
/// In a multi-replica deployment, the agent may report its result to a different API replica
/// than the one that sent the request. When <paramref name="redis"/> is configured, a local
/// miss in <see cref="_pending"/> causes the result to be stored in Redis under
/// <c>fetch-models:result:v2:{requestId}</c> (with the reporting agent's id) with a 2-minute expiry. The originating
/// replica polls that key every 500 ms until it finds the result or the 30 s response timeout expires.
/// </para>
/// </summary>
public sealed class ModelFetchService : IModelFetchReceiver
{
    // Spec 058 DD6, review-1 N16: a new prefix, so an old replica's bare response is never read as an envelope.
    private const string ResultKeyPrefix = "fetch-models:result:v2:";
    private static readonly TimeSpan ResultExpiry = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly IAgentRegistryService _registry;
    private readonly IAgentCommunication _agentComm;
    private readonly ILogger _logger;
    private readonly IRedisStore? _redis;
    private readonly TimeSpan _responseTimeout;

    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();

    /// <summary>
    /// Factory used to create the per-request timeout <see cref="CancellationTokenSource"/>
    /// inside <see cref="SendFetchRequestAsync"/>. Defaults to
    /// <see cref="CancellationTokenSource.CreateLinkedTokenSource(CancellationToken)"/>.
    /// Exposed as a constructor parameter so unit tests can inject a factory that
    /// pre-registers callbacks on the token (e.g. a blocking callback that verifies the
    /// <c>await CancelAsync()</c> path does not deadlock — see issue #3794).
    /// The factory MUST return a CTS whose token propagates cancellation from
    /// the outer request token; the default <see cref="CancellationTokenSource.CreateLinkedTokenSource"/>
    /// satisfies this contract.
    /// </summary>
    private readonly Func<CancellationToken, CancellationTokenSource> _timeoutCtsFactory;

    public ModelFetchService(
        IAgentRegistryService registry,
        IAgentCommunication agentComm,
        ILogger logger,
        IRedisStore? redis = null,
        TimeSpan? responseTimeout = null,
        Func<CancellationToken, CancellationTokenSource>? timeoutCtsFactory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(agentComm);
        ArgumentNullException.ThrowIfNull(logger);

        _registry = registry;
        _agentComm = agentComm;
        _logger = logger;
        _redis = redis;
        _responseTimeout = responseTimeout ?? TimeSpan.FromSeconds(30);
        _timeoutCtsFactory = timeoutCtsFactory
            ?? (ct => CancellationTokenSource.CreateLinkedTokenSource(ct));
    }

    /// <inheritdoc />
    public Task<ModelFetchReceiveResult> WaitAndFetchAsync(
        string agentIdPrefix,
        string tool,
        int timeoutSeconds,
        int pollIntervalMs,
        CancellationToken ct) =>
        WaitAndFetchAsync(agentIdPrefix, tool, null, timeoutSeconds, pollIntervalMs, ct);

    /// <summary>
    /// Waits for an agent whose ID starts with <paramref name="agentIdPrefix"/> to appear
    /// in the registry, then sends it a <c>RequestFetchModels</c> for <paramref name="tool"/> and awaits the response.
    /// Used by <c>ModelFetchJobService</c> in Kubernetes mode: the one-shot job pod registers
    /// as an agent, receives the request, lists the tool's models, and reports back.
    /// No pod log reads or extra RBAC are required.
    /// </summary>
    /// <param name="agentIdPrefix">
    /// Prefix of the expected agent ID: the k8s Job name (e.g. <c>caa-models-3fd31615</c>). The pod's
    /// <c>AGENT_ID</c> is the job name (<c>JobSpecBuilder</c>), the identity its agent key is issued for.
    /// </param>
    /// <param name="tool">The tool whose models the agent lists (<c>kiro</c>, <c>claude</c>, <c>opencode</c>).</param>
    /// <param name="authMode">The Claude Code auth mode of the list to fetch; null keeps the tool's default.</param>
    /// <param name="timeoutSeconds">Total wall-clock budget for connection + fetch.</param>
    /// <param name="pollIntervalMs">How often to poll the registry while waiting.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ModelFetchReceiveResult> WaitAndFetchAsync(
        string agentIdPrefix,
        string tool,
        string? authMode,
        int timeoutSeconds,
        int pollIntervalMs,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var token = timeoutCts.Token;

        // Poll until the fetch-job agent appears in the registry.
        AgentEntry? agent = null;
        while (!token.IsCancellationRequested)
        {
            agent = (await _registry.GetAllAgentsAsync(token))
                .FirstOrDefault(a =>
                    a.AgentId.Value.StartsWith(agentIdPrefix, StringComparison.Ordinal) &&
                    (a.Status == AgentStatus.Idle || a.Status == AgentStatus.Busy));

            if (agent is not null)
                break;

            try { await Task.Delay(pollIntervalMs, token); }
            catch (OperationCanceledException) { break; }
        }

        if (agent is null)
        {
            return ct.IsCancellationRequested
                ? ModelFetchReceiveResult.Failed(ModelFetchFailure.Cancelled, "Fetch models was cancelled.")
                : ModelFetchReceiveResult.Failed(ModelFetchFailure.NotConnected, $"Fetch models agent did not connect within {timeoutSeconds}s. " +
                       "The pod may be slow to start or failing to schedule.");
        }

        _logger.Debug("ModelFetchService: fetch-job agent {AgentId} connected, sending RequestFetchModels",
            agent.AgentId);

        return await SendFetchRequestAsync(agent, tool, authMode, ct);
    }

    private async Task<ModelFetchReceiveResult> SendFetchRequestAsync(
        AgentEntry agent, string tool, string? authMode, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<FetchModelsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedAgentId = agent.AgentId.Value;
        _pending[requestId] = new PendingRequest(tcs, expectedAgentId);

        try
        {
            await _agentComm.RequestFetchModelsAsync(
                agent.ConnectionId, new FetchModelsRequest { RequestId = requestId, Tool = tool, AuthMode = authMode }, ct);

            using var timeoutCts = _timeoutCtsFactory(ct);
            timeoutCts.CancelAfter(_responseTimeout);
            // NOTE (issue #3550): Passing the outer `ct` to TrySetCanceled is non-standard; standard pattern
            // is to pass `timeoutCts.Token` so the CancellationToken on the resulting OCE matches the
            // token that actually fired. The current value is correct but may produce confusing diagnostics.
            await using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(ct));

            FetchModelsResponse response;

            if (_redis is not null)
            {
                // Race the local TCS against a Redis poll for the cross-replica case.
                // PollRedisAsync returns null only when the token is cancelled (timeout or ct).
                var redisKey = ResultKeyPrefix + requestId;
                var pollTask = PollRedisAsync(redisKey, requestId, expectedAgentId, timeoutCts.Token);

                // Use the non-generic WhenAny to avoid nullability conflicts between
                // Task<FetchModelsResponse> (tcs.Task) and Task<FetchModelsResponse?> (pollTask).
                var winner = await Task.WhenAny((Task)tcs.Task, pollTask);

                // Cancel the timeout CTS to stop the loser task promptly, then drain it
                // (suppressing OperationCanceledException) so it does not leak.
                // CancelAsync() dispatches callbacks to the thread pool instead of invoking
                // them synchronously on the calling thread, preventing deadlocks when
                // infrastructure code (e.g. SignalR) registers async-blocking callbacks.
                await timeoutCts.CancelAsync().ConfigureAwait(false);
                // NOTE (issue #3550): The drain only suppresses OperationCanceledException. If PollRedisAsync
                // throws a non-OCE (e.g. JsonException from a malformed Redis value, or a Redis fault)
                // while it is the loser, that exception escapes here and fails an otherwise-successful
                // same-replica fetch. Consider broadening the catch to swallow/log any loser-task fault.
                try { await pollTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { /* expected on cancellation */ }

                if (winner == tcs.Task)
                {
                    // Same-replica path: TCS was completed by CompleteRequestAsync on this replica.
                    // The Redis key (if any) will expire naturally via its TTL.
                    response = await tcs.Task;
                }
                else
                {
                    // Cross-replica path: Redis poll found the result.
                    // NOTE (issue #3550): pollTask is awaited twice: once in the drain above (when it's the
                    // loser) and once here (when it's the winner). Awaiting a completed Task<T> multiple
                    // times is safe in .NET (returns cached result), but is confusing for maintainers.
                    // Consider storing the poll result before the drain to make the intent explicit.
                    var pollResult = await pollTask.ConfigureAwait(false);
                    if (pollResult is null)
                    {
                        // Poll was cancelled by timeout before finding a result — treat as timeout.
                        throw new OperationCanceledException();
                    }

                    await _redis.DeleteAsync(redisKey);
                    response = pollResult;
                }
            }
            else
            {
                // No Redis: wait only on the local TCS.
                response = await tcs.Task;
            }

            if (response.Error is not null)
                return ModelFetchReceiveResult.Failed(ModelFetchFailure.ToolError, response.Error);

            return ModelFetchReceiveResult.Success(response.Models);
        }
        catch (OperationCanceledException)
        {
            return ct.IsCancellationRequested
                ? ModelFetchReceiveResult.Failed(ModelFetchFailure.Cancelled, "Fetch models was cancelled.")
                : ModelFetchReceiveResult.Failed(ModelFetchFailure.NoAnswer, "Request timed out — the agent did not respond in time.");
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    /// <summary>
    /// Polls the Redis key <paramref name="key"/> every 500 ms until a value from
    /// <paramref name="expectedAgentId"/> is found or <paramref name="ct"/> is cancelled. A value from another agent
    /// (or without a response) is deleted and polling continues (spec 058 DD6). Returns the response, or <c>null</c>
    /// if the token was cancelled before an accepted value appeared.
    /// </summary>
    private async Task<FetchModelsResponse?> PollRedisAsync(
        string key, string requestId, string expectedAgentId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            // NOTE (issue #3550): The null-forgiving operator `_redis!` suppresses the compiler warning but
            // provides no runtime guard. PollRedisAsync is only called from the `if (_redis is not null)`
            // branch, so _redis is guaranteed non-null here. Consider adding `Debug.Assert(_redis is not null)`
            // to make the invariant explicit and catch any future misuse early.
            var json = await _redis!.GetAsync(key);
            if (json is null)
                continue;

            var result = JsonSerializer.Deserialize<FetchModelsResult>(json, PipelineJsonOptions.Lenient);
            if (result?.Response is not null && IsExpected(result.CallerAgentId, expectedAgentId))
                return result.Response;

            LogIgnored(requestId, result?.CallerAgentId, expectedAgentId);
            await _redis.DeleteAsync(key);
        }

        return null;
    }

    /// <summary>
    /// Called by the hub when an agent reports fetch models results. Spec 058 DD6, req 10.1 T5: the result completes
    /// the request only when <paramref name="callerAgentId"/> is the agent the request was sent to; another agent's
    /// report is logged and ignored, and the request keeps waiting. When Redis is configured and this replica is not
    /// waiting for the request, the result and the caller are stored in Redis for the waiting replica to check.
    /// </summary>
    public async Task CompleteRequestAsync(FetchModelsResponse response, string? callerAgentId)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (_pending.TryGetValue(response.RequestId, out var pending))
        {
            if (!IsExpected(callerAgentId, pending.ExpectedAgentId))
            {
                LogIgnored(response.RequestId, callerAgentId, pending.ExpectedAgentId);
                return;
            }

            // Same-replica path: complete the TCS directly.
            if (_pending.TryRemove(response.RequestId, out var removed))
                removed.Completion.TrySetResult(response);
        }
        else if (_redis is not null)
        {
            // Cross-replica path: store the result in Redis for the waiting replica to poll.
            var key = ResultKeyPrefix + response.RequestId;
            var json = JsonSerializer.Serialize(new FetchModelsResult(callerAgentId, response), PipelineJsonOptions.Default);
            await _redis.SetAsync(key, json, ResultExpiry);
        }
        else
        {
            // No Redis and no local pending entry — log the warning as before.
            _logger.Warning("Received FetchModelsResponse for unknown request {RequestId}",
                LogSanitizer.SanitizeForLog(response.RequestId));
        }
    }

    private static bool IsExpected(string? callerAgentId, string expectedAgentId) =>
        string.Equals(callerAgentId, expectedAgentId, StringComparison.Ordinal);

    private void LogIgnored(string requestId, string? callerAgentId, string expectedAgentId) =>
        _logger.Warning(
            "Ignored FetchModelsResponse for request {RequestId} from agent {AgentId}: sent to {ExpectedAgentId}",
            LogSanitizer.SanitizeForLog(requestId), LogSanitizer.SanitizeForLog(callerAgentId ?? "unknown"),
            expectedAgentId);

    private sealed record PendingRequest(TaskCompletionSource<FetchModelsResponse> Completion, string ExpectedAgentId);
}

/// <summary>Spec 058 DD6: a fetch result relayed through Redis, with the agent that reported it.</summary>
public sealed record FetchModelsResult(string? CallerAgentId, FetchModelsResponse? Response);
