using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using CodingAgent.Pipeline;
using CodingAgent.AgentGateway;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using k8s.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.Dispatch;

/// <summary>
/// Dispatches on-demand ephemeral chat pods as K8s Jobs, polls for agent connection,
/// maintains per-session background watchers for metric housekeeping on job terminal,
/// and handles terminate/cleanup on navigate-away.
///
/// <para>
/// Leader election was removed in Spec 049. All replicas can dispatch independently;
/// the job-list query at dispatch time is used only to determine PVC availability.
/// No in-memory PVC pool required.
/// </para>
///
/// <para>
/// Session state is intentionally minimal: only a watcher task and a double-cleanup
/// guard are tracked in-memory (via <see cref="_activeWatchers"/>). Jobs active before
/// this process started drain via <c>ActiveDeadlineSeconds</c> — no startup recovery.
/// </para>
/// </summary>
/// <remarks>
/// Requirements: Req 2, Req 3, Req 12, Req 13, Req 16, Req 17, Req 18.
/// Lives in the web project so it can reference <see cref="AgentHub"/> and
/// <see cref="IAgentHubClient"/> without creating a circular project dependency.
/// </remarks>
public sealed partial class ChatJobDispatcher : IHostedService, IAsyncDisposable, IChatJobDispatcher
{
    private readonly IKubernetesJobClient _jobClient;
    private readonly IHubContext<AgentHub, IAgentHubClient> _hubContext;
    private readonly JobTemplateStore _templateStore;
    // Spec 057: the one lock every agent start takes, the running-agent count and the Helm limits.
    private readonly IAgentStartGate _gate;
    private readonly IAgentRegistryService _registry;
    private readonly DispatchServiceOptions _options;
    private readonly ILogger _logger;
    // Optional — null when Redis is not configured.
    private readonly IChatHeartbeatTracker? _heartbeatTracker;
    // Owns the watcher loop logic (extracted collaborator).
    private readonly IChatSessionWatcher _sessionWatcher;
    // Clock for everything the idle-kill compares: session start and client heartbeats.
    // Shared with the watcher and the tracker so all idle timestamps come from one clock.
    private readonly TimeProvider _timeProvider;

    private const string TagAgentSelector = "agent_selector";
    private const string TagOutcome = "outcome";

    // ── Minimal session tracking ──────────────────────────────────────────────
    // Keyed by jobName (== agentId for chat pods — see invariant note on TerminateChatSessionAsync).
    private readonly ConcurrentDictionary<string, WatcherEntry> _activeWatchers = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    /// <summary>How long <see cref="StopAsync"/> waits for watchers before cleaning up anyway. Test seam.</summary>
    internal TimeSpan ShutdownWatcherWait { get; set; } = TimeSpan.FromSeconds(5);
    // NOTE [WARNING]: The _stopped flag is never reset by DisposeAsync, so once StopAsync has run
    // (either explicitly or via the internal StopAsync call inside DisposeAsync), it cannot be
    // re-armed. This is intentional: IHostedService semantics do not require restart after stop.
    // Callers that invoke StopAsync first and then DisposeAsync will have the internal StopAsync
    // inside DisposeAsync short-circuit harmlessly; _shutdownCts.Dispose() still runs as expected.
    private int _stopped; // 0 = not stopped; 1 = stop in progress or complete. Used with Interlocked.

    /// <summary>
    /// Groups the co-travelling identity and selector fields that flow from
    /// <see cref="PollForAgentConnectionAsync"/> into <see cref="RegisterWatcher"/> and
    /// ultimately into <see cref="WatcherEntry"/>. Using a record prevents silent positional
    /// transposition of the four same-typed strings (agentId, jobName, normalizedSelector,
    /// claimedPvc) whose ordering differed between <see cref="RegisterWatcher"/> and the
    /// <see cref="WatcherEntry"/> constructor.
    /// </summary>
    internal sealed record WatcherIdentity(
        AgentId AgentId,
        string JobName,
        string NormalizedSelector,
        string? ClaimedPvc,
        string? PoolName);

    /// <summary>
    /// Tracks per-session watcher state. Must be <c>internal</c> so <see cref="IChatSessionWatcher"/>
    /// can reference it without requiring a public type.
    /// </summary>
    internal sealed class WatcherEntry
    {
        public Task WatcherTask = Task.CompletedTask; // assigned after construction; see RegisterWatcher
        public readonly AgentId AgentId;  // dict key (.Value); == jobName in production, may differ in tests
        public readonly string JobName;
        public readonly string NormalizedSelector;
        public readonly string? ClaimedPvc;
        public readonly string? PoolName;
        public readonly DateTimeOffset StartedAt;
        public readonly CancellationTokenSource WatcherCts; // disposed in CleanupSession
        public int Cleaned; // 0 = not yet cleaned; 1 = cleanup done. Used with Interlocked.

        // Circuit-based lifecycle: tracks last client keepalive. Initialised to StartedAt so the
        // idle clock starts from dispatch, not from an arbitrary epoch.
        public long LastClientHeartbeatTicks; // written/read with Interlocked for thread safety

        // Guard: 0 = not yet terminating; 1 = termination in progress or complete.
        public int Terminating;

        // Guard: 0 = CancelChat not yet sent; 1 = already sent.
        public int CancelSent;

        // Guard: 0 = K8s force-delete not yet issued; 1 = already issued.
        // Separate from Cleaned so that CleanupSession winning the Cleaned CAS (on normal
        // shutdown/completion paths) does not prevent ForceDeleteAndCleanupAsync from issuing
        // the K8s delete for a stalled pod.
        public int ForceDeleted;

        public WatcherEntry(WatcherIdentity identity, DateTimeOffset startedAt, CancellationTokenSource watcherCts)
        {
            AgentId = identity.AgentId;
            JobName = identity.JobName;
            NormalizedSelector = identity.NormalizedSelector;
            ClaimedPvc = identity.ClaimedPvc;
            PoolName = identity.PoolName;
            StartedAt = startedAt;
            WatcherCts = watcherCts;
            LastClientHeartbeatTicks = startedAt.UtcTicks;
        }
    }

    /// <summary>
    /// Public constructor used by tests and call sites that don't inject the extracted collaborators.
    /// When <paramref name="redis"/> is non-null, a <see cref="ChatHeartbeatTracker"/> is created
    /// internally; when null, heartbeat tracking is local-only.
    /// </summary>
    public ChatJobDispatcher(
        IKubernetesJobClient jobClient,
        IHubContext<AgentHub, IAgentHubClient> hubContext,
        JobTemplateStore templateStore,
        IAgentStartGate gate,
        IAgentRegistryService registry,
        DispatchServiceOptions options,
        ILogger logger,
        CodingAgent.Orchestration.Redis.IRedisStore? redis = null,
        TimeProvider? timeProvider = null)
        : this(
            jobClient, hubContext, templateStore, gate, registry, options, logger,
            redis is not null ? new ChatHeartbeatTracker(redis, options, logger, timeProvider) : (IChatHeartbeatTracker?)null,
            null,
            timeProvider)
    {
    }

    /// <summary>
    /// Internal constructor used by the DI lambda in <c>ApiServiceCollectionExtensions</c>
    /// to inject pre-constructed collaborators. <paramref name="heartbeatTracker"/> and
    /// <paramref name="sessionWatcher"/> are <c>internal</c> types and cannot appear on a
    /// <c>public</c> constructor.
    /// </summary>
    internal ChatJobDispatcher(
        IKubernetesJobClient jobClient,
        IHubContext<AgentHub, IAgentHubClient> hubContext,
        JobTemplateStore templateStore,
        IAgentStartGate gate,
        IAgentRegistryService registry,
        DispatchServiceOptions options,
        ILogger logger,
        IChatHeartbeatTracker? heartbeatTracker,
        IChatSessionWatcher? sessionWatcher,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(jobClient);
        ArgumentNullException.ThrowIfNull(hubContext);
        ArgumentNullException.ThrowIfNull(templateStore);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _jobClient = jobClient;
        _hubContext = hubContext;
        _templateStore = templateStore;
        _gate = gate;
        _registry = registry;
        _options = options;
        _logger = logger;
        _heartbeatTracker = heartbeatTracker;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sessionWatcher = sessionWatcher ?? new ChatSessionWatcher(jobClient, heartbeatTracker, options, logger, _timeProvider);
    }

    // ─── DispatchChatPodAsync ──────────────────────────────────────────────────

    public async Task<string> DispatchChatPodAsync(
        string agentSelector, string? model, string? effort, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agentSelector);
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("Chat.Dispatch");

        var (normalized, selectorLabelValue) = NormalizeSelector(agentSelector);
        activity?.SetTag(TagAgentSelector, normalized);

        var template = _templateStore.Resolve(normalized)
            ?? throw new InvalidOperationException($"No template for selector '{normalized}'");

        var jobName = $"caa-chat-{Guid.NewGuid().ToString("N")[..8]}";
        var dispatchId = Guid.NewGuid();
        var dispatchStart = DateTimeOffset.UtcNow;

        // Spec 057: the agent start gate — the lock every agent start takes, the running agents counted from the
        // agent Jobs (and the PVCs they mount), and the Helm limits. Held from the count to the Job's creation only,
        // not while the pod connects.
        IAgentStartLease lease;
        try
        {
            lease = await _gate.EnterAsync(cancellationToken);
        }
        catch (AgentCountUnavailableException)
        {
            ChatTelemetry.LaunchRefusals.Add(1,
                new KeyValuePair<string, object?>(TagAgentSelector, selectorLabelValue),
                new KeyValuePair<string, object?>("reason", "agent_count_unavailable"));
            activity?.SetStatus(ActivityStatusCode.Error, "Agent count unavailable");
            throw;
        }

        string? claimedPvc;
        await using (lease)
        {
            var decision = lease.CheckChat(normalized);
            if (!decision.Allowed)
                throw RefuseForLimit(decision, normalized, selectorLabelValue, activity);

            claimedPvc = ClaimPvcForKiroAgent(template.ProviderType, lease.Jobs.HeldPvcs);
            await BuildAndSubmitChatJobAsync(normalized, selectorLabelValue, model, effort, jobName, dispatchId, claimedPvc, template, cancellationToken);
        }

        // NOTE [WARNING]: poolName derives from template.ProviderType whenever claimedPvc is non-null.
        // Today ClaimPvcForKiroAgent only returns non-null for Kiro providers, so poolName is always
        // "kiro" or null. If a future provider introduces its own PVC pool (i.e. ClaimPvcForKiroAgent
        // or an equivalent returns non-null for non-Kiro types), this derivation will still produce
        // the correct pool tag — but the coupling between "claimedPvc != null ⟹ use providerType as
        // pool name" is an implicit assumption. Add an explicit comment or assertion when a second
        // PVC-capable provider is introduced to keep the intent clear.
        var poolName = claimedPvc is not null ? template.ProviderType : null;

        _logger.Information(
            "ChatJobDispatcher: dispatched chat pod {JobName} for selector {AgentSelector} (dispatchId={DispatchId}, pvc={Pvc})",
            jobName, normalized, dispatchId, claimedPvc ?? "none");

        activity?.SetTag("dispatch_id", dispatchId.ToString());
        activity?.SetTag("job_name", jobName);
        activity?.SetTag("model", model ?? "auto");
        activity?.SetTag("effort", effort ?? "auto");
        activity?.SetTag("provider_type", template.ProviderType);

        return await PollForAgentConnectionAsync(
            dispatchId, jobName, claimedPvc, poolName, normalized, selectorLabelValue,
            dispatchStart, activity, cancellationToken);
    }

    /// <summary>
    /// Spec 057 req 4.1, 7.3–7.5: a chat refused by a Helm limit — counted, logged and tagged; the returned exception
    /// carries the user-facing text.
    /// </summary>
    private AgentLimitReachedException RefuseForLimit(
        AgentStartDecision decision, string normalized, string selectorLabelValue, Activity? activity)
    {
        var scope = AgentCapacityRules.TagValue(decision.Scope!.Value);
        var source = AgentCapacityRules.TagValue(decision.Source!.Value);
        ChatTelemetry.LaunchRefusals.Add(1,
            new KeyValuePair<string, object?>(TagAgentSelector, selectorLabelValue),
            new KeyValuePair<string, object?>("reason", decision.Scope == LimitScope.Global ? "helm_global_limit" : "helm_template_limit"));
        activity?.SetTag("workdistribution.agents.running", decision.Running);
        activity?.SetTag("workdistribution.agents.limit", decision.Limit);
        activity?.SetTag("workdistribution.limit_scope", scope);
        activity?.SetTag("workdistribution.limit_source", source);
        activity?.SetStatus(ActivityStatusCode.Error, "Agent limit reached");
        _logger.Information(
            "ChatJobDispatcher: {Scope} concurrency limit reached for selector {Selector} ({Current}/{Max}, {LimitSource}) — chat refused",
            scope, normalized, decision.Running, decision.Limit, source);
        return new AgentLimitReachedException(decision, AgentStartTexts.ChatRefusal(decision, normalized));
    }

    private static (string normalized, string selectorLabelValue) NormalizeSelector(string agentSelector)
    {
        var normalized = JobTemplateStore.NormalizeLabels(agentSelector);
        var selectorLabelValue = AgentJobSnapshot.SelectorLabelValue(normalized);

        if (!K8sLabelValuePattern().IsMatch(selectorLabelValue))
            throw new ArgumentException(
                $"Agent selector '{agentSelector}' produces an invalid k8s label value '{selectorLabelValue}'. " +
                "Label values must match [a-zA-Z0-9._-] and be ≤63 characters.");

        return (normalized, selectorLabelValue);
    }

    private string? ClaimPvcForKiroAgent(string providerType, IReadOnlySet<string> heldPvcs)
    {
        if (!JobTemplateProviderType.IsKiro(providerType))
            return null;

        var claimedPvc = _options.KiroPvcPool.FirstOrDefault(p => !heldPvcs.Contains(p));
        if (claimedPvc is null)
            throw new NoPvcAvailableException();

        return claimedPvc;
    }

    private async Task BuildAndSubmitChatJobAsync( // NOSONAR S107 — private builder; all params are independent job-spec inputs
        string normalized, string selectorLabelValue, string? model, string? effort,
        string jobName, Guid dispatchId, string? claimedPvc,
        JobTemplate template,
        CancellationToken cancellationToken)
    {
        // Spec 043 Req 8a: the chat pod receives only HMAC-SHA256(master key, job name).
        if (string.IsNullOrEmpty(_options.AgentApiKeyValue))
            throw new InvalidOperationException(
                "AGENT_API_KEY is not configured on the API, so no agent key can be issued for the chat pod.");

        var ctx = new JobSpecBuilder.BuildContext
        {
            WorkItemId = null,
            AgentSelector = normalized,
            TimeoutSeconds = _options.ChatJobMaxDurationSeconds,
            JobName = jobName,
            ClaimedPvc = claimedPvc,
            OrchestratorUrl = _options.OrchestratorUrl,
            AgentApiKeySecretName = _options.AgentApiKeySecretName,
            AgentServiceAccountName = _options.AgentServiceAccountName,
            Namespace = _options.Namespace,
            OpencodeConfigSecretName = JobTemplateProviderType.IsOpencode(template.ProviderType)
                ? _options.OpencodeConfigSecretName : null,
            ClaudeAuthSecretName = _options.ClaudeAuthSecretName,
            ProjectSecrets = null
        };

        var job = JobSpecBuilder.Build(template, ctx);

        var container = job.Spec.Template.Spec.Containers[0];

        container.Args ??= new List<string>();
        container.Args.Add(AgentDefaults.CliModeChat);

        container.Env ??= new List<V1EnvVar>();
        container.Env.Add(new V1EnvVar { Name = AgentDefaults.EnvChatMode, Value = "true" });
        container.Env.Add(new V1EnvVar { Name = AgentDefaults.EnvChatSessionId, Value = dispatchId.ToString() });
        container.Env.Add(new V1EnvVar { Name = AgentDefaults.EnvAgentProviderType, Value = template.ProviderType });

        if (!string.IsNullOrEmpty(model) && !model.Equals("auto", StringComparison.OrdinalIgnoreCase))
            container.Env.Add(new V1EnvVar { Name = AgentDefaults.EnvChatModel, Value = model });

        if (!string.IsNullOrEmpty(effort) && !effort.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            // An effort name, not only a fixed level: an OpenCode variant is named by the model (ChatService checked it).
            if (AgentToolCatalog.IsEffortName(effort))
                container.Env.Add(new V1EnvVar { Name = AgentDefaults.EnvChatEffort, Value = effort });
            else
                _logger.Warning("ChatJobDispatcher: invalid effort value rejected: {Effort}", LogSanitizer.SanitizeForLog(effort));
        }

        job.Metadata.Labels[AgentJobSnapshot.ChatSessionIdLabel] = dispatchId.ToString();
        job.Metadata.Labels[AgentJobSnapshot.ChatSelectorLabel] = selectorLabelValue;
        if (claimedPvc is not null)
            job.Metadata.Labels["caa/claimed-pvc"] = claimedPvc;

        job.Spec.BackoffLimit = 0;
        job.Spec.ActiveDeadlineSeconds = _options.ChatJobMaxDurationSeconds;
        job.Spec.Template.Spec.TerminationGracePeriodSeconds = _options.ChatTerminationGracePeriodSeconds;

        await _jobClient.CreateJobAsync(job, _options.Namespace, cancellationToken);
        await CreateAgentKeySecretAsync(jobName, cancellationToken);
    }

    /// <summary>
    /// Creates the chat Job's agent key Secret (<see cref="AgentJobKeySecret"/>), owned by the Job.
    /// If that fails — or the dispatch is cancelled first — the Job is deleted, because its pod
    /// could never authenticate yet would hold its claimed PVC until the Job deadline; the
    /// exception then propagates to the caller.
    /// </summary>
    private async Task CreateAgentKeySecretAsync(string jobName, CancellationToken cancellationToken)
    {
        try
        {
            var jobUid = await AgentJobKeySecret.ReadJobUidAsync(_jobClient, _options.Namespace, jobName, cancellationToken);
            if (string.IsNullOrEmpty(jobUid))
                _logger.Warning("ChatJobDispatcher: creating the agent key Secret for chat Job {JobName} without OwnerReference — it will not be deleted with the Job", jobName);
            await AgentJobKeySecret.CreateForJobAsync(
                _jobClient, _options.Namespace, jobName, jobUid, _options.AgentApiKeyValue, cancellationToken);
        }
        catch (Exception)
        {
            // The exception is rethrown below and logged where it is handled (the request pipeline for the
            // chat dispatch endpoint); this only records which Job is being rolled back.
            _logger.Error("ChatJobDispatcher: failed to create the agent key Secret for chat Job {JobName} — deleting the Job", jobName);
            await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                _jobClient, jobName, _options.Namespace, _logger,
                "ChatJobDispatcher: rollback after agent key Secret failure", CancellationToken.None);
            throw;
        }
    }

    private async Task<string> PollForAgentConnectionAsync( // NOSONAR S107 — private polling helper; params are independent timing/routing inputs
        Guid dispatchId, string jobName, string? claimedPvc, string? poolName, string normalized,
        string selectorLabelValue, DateTimeOffset dispatchStart,
        System.Diagnostics.Activity? activity, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.ChatPodConnectTimeoutSeconds));

        try
        {
            while (!timeoutCts.Token.IsCancellationRequested)
            {
                var agents = _registry.GetAgentsByLabel("chat-session-id", dispatchId.ToString());
                var connected = agents.FirstOrDefault(a => a.Status == AgentStatus.Idle);
                if (connected is not null)
                {
                    var elapsed = (DateTimeOffset.UtcNow - dispatchStart).TotalSeconds;
                    _logger.Information(
                        "ChatJobDispatcher: chat agent {AgentId} connected for job {JobName} in {ElapsedSeconds:F1}s",
                        connected.AgentId, jobName, elapsed);

                    if (!string.Equals(connected.AgentId.Value, jobName, StringComparison.Ordinal))
                    {
                        _logger.Warning(
                            "ChatJobDispatcher: agentId '{AgentId}' != jobName '{JobName}' — invariant violated. " +
                            "TerminateChatSessionAsync will use agentId as jobName; terminate may fail.",
                            connected.AgentId, jobName);
                    }

                    RegisterWatcher(new WatcherIdentity(connected.AgentId, jobName, normalized, claimedPvc, poolName));

                    var tag = new KeyValuePair<string, object?>(TagAgentSelector, selectorLabelValue);
                    ChatTelemetry.DispatchLatency.Record(elapsed, tag);

                    return connected.AgentId.Value;
                }

                await Task.Delay(500, timeoutCts.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Internal connect timeout — delegate to shared helper
            await HandleConnectTimeoutAsync(normalized, selectorLabelValue, jobName, activity, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Cancelled");
            await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                _jobClient, jobName, _options.Namespace, _logger,
                "ChatJobDispatcher: connect-timeout cleanup", CancellationToken.None);
            throw;
        }

        // If the caller cancelled between iterations, treat it as caller cancellation (not a connect timeout).
        if (cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Cancelled");
            await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                _jobClient, jobName, _options.Namespace, _logger,
                "ChatJobDispatcher: caller-cancel cleanup (between-iteration)", CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Loop exited because the internal timeout fired between iterations — delegate to shared helper
        await HandleConnectTimeoutAsync(normalized, selectorLabelValue, jobName, activity, cancellationToken);

        // HandleConnectTimeoutAsync always throws, so this is unreachable.
        // Required to satisfy the compiler's control-flow analysis.
        throw new InvalidOperationException("HandleConnectTimeoutAsync must have thrown.");
    }

    /// <summary>
    /// Shared connect-timeout cleanup sequence. Called from both the
    /// <c>OperationCanceledException catch when !cancellationToken.IsCancellationRequested</c>
    /// arm and the post-loop path of <see cref="PollForAgentConnectionAsync"/>. Always throws
    /// <see cref="ChatPodTimeoutException"/>.
    /// </summary>
    private async Task HandleConnectTimeoutAsync(
        string normalized,
        string selectorLabelValue,
        string jobName,
        System.Diagnostics.Activity? activity,
        CancellationToken cancellationToken)
    {
        _logger.Warning(
            "ChatJobDispatcher: chat pod for {AgentSelector} did not connect within {TimeoutSeconds}s — cleaning up {JobName}",
            normalized, _options.ChatPodConnectTimeoutSeconds, jobName);

        var tag = new KeyValuePair<string, object?>(TagAgentSelector, selectorLabelValue);
        ChatTelemetry.PodConnectTimeouts.Add(1, tag);

        activity?.SetStatus(ActivityStatusCode.Error, "Connect timeout");

        await KubernetesJobDeleteHelper.TryDeleteJobAsync(
            _jobClient, jobName, _options.Namespace, _logger,
            "ChatJobDispatcher: connect-timeout cleanup", cancellationToken);
        throw new ChatPodTimeoutException(_options.ChatPodConnectTimeoutSeconds);
    }

    // ─── Watcher registration ─────────────────────────────────────────────────

    private void RegisterWatcher(WatcherIdentity identity)
    {
        var watcherCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);

        var entry = new WatcherEntry(identity, _timeProvider.GetUtcNow(), watcherCts);

        // IMPORTANT: store in the dictionary BEFORE Task.Run so that if WatchJobUntilTerminalAsync
        // completes synchronously (e.g. immediate 404), CleanupSession's TryRemove runs against
        // an entry that is already present.
        _activeWatchers[identity.AgentId.Value] = entry;

        // Read the token here, not inside the lambda: on a stalled thread pool the task can start after a terminate call
        // has force-deleted the session and disposed the CTS. Token would then throw ObjectDisposedException, which
        // faults WatcherTask and reaches every other TerminateChatSessionAsync call that still waits on it.
        var watcherToken = watcherCts.Token;
        entry.WatcherTask = Task.Run(
            () => _sessionWatcher.WatchJobUntilTerminalAsync(
                identity.JobName,
                entry,
                (_, ct) => CloseIdleChatSessionAsync(entry, ct),
                (agentId, e, selectorEncoded, outcome) => CleanupSession(agentId, e, selectorEncoded, outcome),
                watcherToken),
            CancellationToken.None);

        var selectorTag = new KeyValuePair<string, object?>(TagAgentSelector, AgentJobSnapshot.SelectorLabelValue(identity.NormalizedSelector));
        ChatTelemetry.SessionsActive.Add(1, selectorTag);
        if (identity.ClaimedPvc is not null)
            ChatTelemetry.PvcUtilization.Add(1, new KeyValuePair<string, object?>("pool", identity.PoolName ?? "unknown"));

        _logger.Information("ChatJobDispatcher: watcher registered jobName={JobName}", identity.JobName);
    }

    // ─── Circuit-based keepalive ───────────────────────────────────────────────

    /// <summary>
    /// Records a client keepalive heartbeat for the chat session identified by <paramref name="agentId"/>.
    /// Updates the in-process local ticks directly (fast path for same-replica checks) and delegates
    /// the Redis write to <see cref="IChatHeartbeatTracker"/> (cross-replica path).
    /// </summary>
    public void RecordClientHeartbeat(AgentId agentId)
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;

        // Update local in-process clock (fast path — same replica).
        // Interlocked.Exchange stays here because it operates directly on WatcherEntry.LastClientHeartbeatTicks,
        // an internal field that the tracker has no access to.
        if (_activeWatchers.TryGetValue(agentId.Value, out var entry))
            Interlocked.Exchange(ref entry.LastClientHeartbeatTicks, nowTicks);

        // Write to Redis so other replicas' watchers see the heartbeat.
        // TTL = 2× idle timeout. Fire-and-forget via the tracker.
        if (_heartbeatTracker is not null)
            _ = _heartbeatTracker.WriteRedisHeartbeatAsync(agentId);
    }

    // IChatJobDispatcher bridge — routes the interface method to the internal implementation.
    // NOTE [WARNING]: IChatJobDispatcher.SendClientKeepalive(string) was not migrated to AgentId as
    // part of issue #2996. The implicit (AgentId)(string) conversion here works correctly for valid
    // non-null/non-empty strings, but a null or empty agentId arriving at this bridge will throw
    // ArgumentException from inside the implicit operator rather than an explicit guard at the public
    // boundary. The regex guard in ChatEndpoints prevents null/empty from the HTTP path in practice,
    // but this is an unintended behavior difference from the removed ArgumentNullException.ThrowIfNull
    // guards. Migrate IChatJobDispatcher.SendClientKeepalive to AgentId to eliminate the implicit
    // conversion and make the guard explicit at the interface boundary.
    // See review findings: DotNetSpecialist WARNING @ ChatJobDispatcher.cs:443, Correctness WARNING @ ApiChatJobDispatcher.cs:57.
    void IChatJobDispatcher.SendClientKeepalive(string agentId) => RecordClientHeartbeat(agentId);

    // ─── CleanupSession ───────────────────────────────────────────────────────

    /// <summary>
    /// Atomically cleans up a session. The <c>Interlocked.CompareExchange</c> gate ensures
    /// that only one path (watcher or TerminateChatSessionAsync) runs the cleanup, preventing
    /// double-decrement of metrics when both paths race to see a terminal job.
    /// Stays on <see cref="ChatJobDispatcher"/> because it owns <see cref="_activeWatchers"/>.
    /// </summary>
    internal void CleanupSession(AgentId agentId, WatcherEntry entry, string selectorEncoded, string outcome)
    {
        if (Interlocked.CompareExchange(ref entry.Cleaned, 1, 0) != 0)
            return;

        _activeWatchers.TryRemove(agentId.Value, out _);

        // Deregister on every clean exit path (completed, shutdown, faulted).
        // ForceDeleteAndCleanupAsync also calls Deregister when it wins the Cleaned CAS;
        // since only one path wins the CAS, Deregister is called exactly once across all paths.
        _registry.Deregister(agentId);

        var selectorTag = new KeyValuePair<string, object?>(TagAgentSelector, selectorEncoded);
        ChatTelemetry.SessionsActive.Add(-1, selectorTag);
        if (entry.ClaimedPvc is not null)
            ChatTelemetry.PvcUtilization.Add(-1, new KeyValuePair<string, object?>("pool", entry.PoolName ?? "unknown"));

        var duration = (_timeProvider.GetUtcNow() - entry.StartedAt).TotalSeconds;
        ChatTelemetry.SessionDuration.Record(
            duration,
            selectorTag,
            new KeyValuePair<string, object?>(TagOutcome, outcome));

        try { entry.WatcherCts.Dispose(); }
        catch { /* already disposed — safe to ignore */ }

        // Best-effort Redis cleanup via tracker
        if (_heartbeatTracker is not null)
            _ = _heartbeatTracker.DeleteRedisHeartbeatAsync(agentId);
    }

    // ─── IHostedService ───────────────────────────────────────────────────────

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_heartbeatTracker is null && _options.ChatReplicaCount > 1)
            _logger.Warning(
                "ChatJobDispatcher: Redis is not configured but ChatReplicaCount={Count}. " +
                "Keepalive heartbeats will be invisible to watchers on other replicas — " +
                "chat pods may be idle-killed despite active browser windows. " +
                "Set signalr.redis.connectionString to fix.", _options.ChatReplicaCount);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _stopped, 1, 0) != 0)
            return; // idempotent — already stopped or stopping
        _logger.Information("ChatJobDispatcher: stopping — cancelling {Count} active watcher(s)",
            _activeWatchers.Count);

        await _shutdownCts.CancelAsync();

        var entries = _activeWatchers.ToArray();

        try
        {
            await Task.WhenAll(entries.Select(e => e.Value.WatcherTask))
                .WaitAsync(ShutdownWatcherWait, CancellationToken.None);
        }
        catch
        {
            // Timeout or aggregate watcher failure on shutdown — manual cleanup follows
        }

        foreach (var (_, entry) in entries)
        {
            var selectorEncoded = AgentJobSnapshot.SelectorLabelValue(entry.NormalizedSelector);
            CleanupSession(entry.AgentId, entry, selectorEncoded, "shutdown");
        }
    }

    // ─── TerminateChatSessionAsync ────────────────────────────────────────────

    public async Task TerminateChatSessionAsync(AgentId agentId, CancellationToken cancellationToken)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("Chat.Terminate");
        activity?.SetTag("agent_id", agentId.Value);

        if (!_activeWatchers.TryGetValue(agentId.Value, out var entry))
        {
            _logger.Information(
                "ChatJobDispatcher: TerminateChatSessionAsync — no watcher for {AgentId}, attempting direct job delete",
                agentId);
            await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                _jobClient, agentId.Value, _options.Namespace, _logger,
                "ChatJobDispatcher: terminate direct delete", cancellationToken);
            activity?.SetTag(TagOutcome, "not_found_direct_delete");
            return;
        }

        Interlocked.Exchange(ref entry.Terminating, 1);

        activity?.SetTag("job_name", entry.JobName);

        await TrySendCancelChatAsync(agentId, entry);

        var gracePeriod = TimeSpan.FromSeconds(_options.ChatTerminationGracePeriodSeconds);
        using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        graceCts.CancelAfter(gracePeriod);

        try
        {
            await entry.WatcherTask.WaitAsync(graceCts.Token);
            activity?.SetTag(TagOutcome, "clean");
        }
        catch (OperationCanceledException)
        {
            // CleanupSession on the watcher thread disposes WatcherCts and can run before this
            // grace-period catch (for example on ChatSessionWatcher's "faulted" path; issue #2202).
            try { await entry.WatcherCts.CancelAsync(); }
            catch (ObjectDisposedException) { /* WatcherCts already disposed by CleanupSession on the watcher thread — safe to ignore */ }
            activity?.SetTag(TagOutcome, "force_delete");
            await ForceDeleteAndCleanupAsync(agentId, entry);
        }
    }

    private async Task TrySendCancelChatAsync(AgentId agentId, WatcherEntry entry)
    {
        if (Interlocked.CompareExchange(ref entry.CancelSent, 1, 0) != 0)
            return;

        var agentEntry = await _registry.GetByAgentIdAsync(agentId, CancellationToken.None);
        if (agentEntry is null)
            return;

        var sessionId = agentEntry.Labels
            .FirstOrDefault(l => l.StartsWith("chat-session-id=", StringComparison.Ordinal))
            ?.Substring("chat-session-id=".Length);

        if (string.IsNullOrEmpty(sessionId))
            return;

        try
        {
            await _hubContext.Clients.Client(agentEntry.ConnectionId)
                .CancelChat(sessionId);

            _logger.Information(
                "ChatJobDispatcher: CancelChat sent to agent {AgentId} for job {JobName}",
                agentId, entry.JobName);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "ChatJobDispatcher: CancelChat to agent {AgentId} failed (will await watcher): {ErrorMessage}",
                agentId, ex.Message);
        }
    }

    private async Task ForceDeleteAndCleanupAsync(AgentId agentId, WatcherEntry entry)
    {
        _logger.Warning(
            "ChatJobDispatcher: grace period expired for {JobName} — force deleting job", entry.JobName);

        // Guard: prevent double DeleteJobAsync if two concurrent paths both reach here
        // (e.g. idle-kill and an explicit TerminateChatSessionAsync racing).
        // ForceDeleted is separate from Cleaned so that CleanupSession winning the Cleaned CAS
        // on a normal shutdown/completion path does not skip the K8s delete for a stalled pod.
        if (Interlocked.CompareExchange(ref entry.ForceDeleted, 1, 0) != 0)
        {
            _logger.Debug(
                "ChatJobDispatcher: ForceDeleteAndCleanupAsync skipped for {JobName} — force-delete already issued by concurrent path",
                entry.JobName);
            return;
        }

        await KubernetesJobDeleteHelper.TryDeleteJobAsync(
            _jobClient, entry.JobName, _options.Namespace, _logger,
            "ChatJobDispatcher: force delete", CancellationToken.None);

        // Record force-delete telemetry (incremented once per force-delete, not per cleanup path).
        var selectorEncoded = AgentJobSnapshot.SelectorLabelValue(entry.NormalizedSelector);
        ChatTelemetry.PodForceTerminations.Add(1,
            new KeyValuePair<string, object?>(TagAgentSelector, selectorEncoded));

        // Delegate session cleanup (registry deregister, metrics, CTS disposal) to CleanupSession,
        // which is idempotent via its own Cleaned CAS. This ensures Deregister and session-active
        // metrics are decremented exactly once regardless of which path wins the Cleaned CAS.
        CleanupSession(agentId, entry, selectorEncoded, "force_deleted");

        if (_heartbeatTracker is not null)
            // NOTE [WARNING]: fire-and-forget — if DeleteRedisHeartbeatAsync faults (e.g. transient
            // Redis connection error), the exception is silently swallowed (same pre-existing pattern
            // as CleanupSession). A faulted task may leave a stale Redis heartbeat key after the job
            // is deleted. Consider awaiting or logging the failure.
            _ = _heartbeatTracker.DeleteRedisHeartbeatAsync(agentId);
    }

    // ─── Idle close ───────────────────────────────────────────────────────────

    /// <summary>
    /// The watcher's terminate callback: closes a session that has been idle too long. It runs inside
    /// <see cref="WatcherEntry.WatcherTask"/>, so unlike <see cref="TerminateChatSessionAsync"/> it must not wait
    /// for that task: it waits for the K8s Job itself.
    /// </summary>
    /// <param name="entry">The idle session.</param>
    /// <param name="ct">The watcher's token. Cancelling it ends the wait; the watcher then cleans the session up.</param>
    private async Task CloseIdleChatSessionAsync(WatcherEntry entry, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("Chat.Terminate");
        activity?.SetTag("agent_id", entry.AgentId.Value);
        activity?.SetTag("job_name", entry.JobName);

        await TrySendCancelChatAsync(entry.AgentId, entry);

        bool jobEnded;
        try
        {
            jobEnded = await WaitForJobEndAsync(entry.JobName, ct);
        }
        catch (OperationCanceledException)
        {
            activity?.SetTag(TagOutcome, "cancelled");
            throw;
        }

        if (jobEnded)
        {
            activity?.SetTag(TagOutcome, "clean");
            _logger.Information("ChatJobDispatcher: idle chat job {JobName} ended — closing the session", entry.JobName);
            CleanupSession(entry.AgentId, entry, AgentJobSnapshot.SelectorLabelValue(entry.NormalizedSelector), "completed");
        }
        else
        {
            activity?.SetTag(TagOutcome, "force_delete");
            await ForceDeleteAndCleanupAsync(entry.AgentId, entry);
        }
    }

    /// <summary>
    /// Reads the Job at the watcher's poll interval until it has ended or the termination grace period has passed.
    /// </summary>
    /// <returns><c>true</c> when the Job is terminal or gone. A failed read counts as neither.</returns>
    private async Task<bool> WaitForJobEndAsync(string jobName, CancellationToken ct)
    {
        var pollInterval = ChatSessionWatcher.PollIntervalFor(_options);
        var deadline = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(_options.ChatTerminationGracePeriodSeconds);
        while (true)
        {
            var (job, readError) = await ChatSessionWatcher.TryReadJobAsync(
                _jobClient, jobName, _options.Namespace, _logger, ct);
            if (!readError && (job is null || IsTerminal(job)))
                return true;

            var remaining = deadline - _timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return false;

            await Task.Delay(remaining < pollInterval ? remaining : pollInterval, _timeProvider, ct);
        }
    }

    // ─── IAsyncDisposable ─────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _shutdownCts.Dispose();
    }

    // ─── Private helpers ──────────────────────────────────────────────────────

    internal static bool IsTerminal(V1Job job) => KubernetesJobConditions.IsTerminal(job);

    // ─── Test helpers (internal) ──────────────────────────────────────────────

    internal bool HasActiveSession(string agentId)
        => _activeWatchers.ContainsKey(agentId);

    internal async Task<bool> WaitForWatcherAsync(string agentId, TimeSpan timeout)
    {
        if (!_activeWatchers.TryGetValue(agentId, out var entry))
            return true;

        try
        {
            await entry.WatcherTask.WaitAsync(timeout, CancellationToken.None);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    internal Task? TryGetWatcherTask(string agentId)
        => _activeWatchers.TryGetValue(agentId, out var entry) ? entry.WatcherTask : null;

    internal (AgentId AgentId, string JobName, string NormalizedSelector, string? ClaimedPvc)?
        TryGetWatcherFields(string agentId)
    {
        if (!_activeWatchers.TryGetValue(agentId, out var entry))
            return null;
        return (entry.AgentId, entry.JobName, entry.NormalizedSelector, entry.ClaimedPvc);
    }

    /// <summary>
    /// Exposes the heartbeat tracker for test inspection.
    /// </summary>
    internal IChatHeartbeatTracker? HeartbeatTrackerForTest => _heartbeatTracker;

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-zA-Z0-9._\-]{1,63}$")]
    private static partial System.Text.RegularExpressions.Regex K8sLabelValuePattern();
}
