using System.Diagnostics;
using CodingAgent.Pipeline;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration.Health;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using k8s.Models;
using Serilog;

namespace CodingAgent.Orchestration.Dispatch;

/// <summary>
/// Fetches an agent tool's model list in Kubernetes mode by dispatching a one-shot k8s Job that runs the agent
/// binary as an idle SignalR agent (<c>--mode=chat</c> without <c>AGENT_CHAT_MODE</c>). The agent pod connects to the
/// orchestrator hub, receives a <c>RequestFetchModels</c> message naming the tool, lists the tool's models and
/// reports the result back via <c>ReportFetchModelsResult</c>. The orchestrator reads the response via
/// <see cref="ModelFetchService"/> — no pod log reads or extra RBAC needed.
/// <para>
/// Spec 058 DD4, DD14: the pod gets the tool's credentials as a run does (Kiro a free pool PVC, Claude Code the
/// Claude auth Secret keys, OpenCode the config Secret key) and small requests. Model-fetch Jobs skip the agent
/// limits (spec 057 D4) and are never counted; only a Kiro fetch enters the start gate, to claim its PVC.
/// </para>
/// </summary>
public sealed class ModelFetchJobService
{
    private static readonly ILogger Log = Serilog.Log.ForContext<ModelFetchJobService>();

    /// <summary>Prefix distinguishing model-fetch Jobs from work-item Jobs (caa-&lt;workItemId&gt;).</summary>
    public const string JobNamePrefix = "caa-models-";

    /// <summary>Label value placed on model-fetch Jobs so ReconciliationService can exclude them.</summary>
    public const string JobTypeLabel = "model-fetch";

    /// <summary>Spec 058 req 2.11, DV3: the API waits at most this long for the fetch pod, whatever the setting.</summary>
    public const int MaxWaitSeconds = 200;

    /// <summary>Spec 058 req 2.13, DD14: the CPU a fetch pod requests (V12: measured well below).</summary>
    public const string FetchCpuRequest = "250m";

    /// <summary>Spec 058 req 2.13, DD14: the memory a fetch pod requests (V12: OpenCode ≈ 490 MiB with the agent).</summary>
    public const string FetchMemoryRequest = "512Mi";

    internal const string NoKiroPvcText =
        "No credential PVC is configured for Kiro. Add one to credentialPools.kiro (WorkDistribution:CredentialPools:Kiro).";

    internal const string KiroPvcsInUseText = "All Kiro credentials are in use by runs or chats. Try again when one is free.";
    internal const string LockBusyText = "The agent start lock is busy. Try again.";
    internal const string JobsUnlistableText = "Could not list the agent Jobs, so no model-fetch Job was started.";
    internal const string CancelledText = "Fetch models was cancelled.";
    private const int MaxSchedulerMessageLength = 300;

    /// <summary>
    /// True when at least one credential PVC is configured in the pool.
    /// Lets a caller tell up front that a Kiro model list update cannot run and show a hint
    /// rather than letting the operator discover the requirement after clicking.
    /// </summary>
    public bool IsPvcPoolConfigured => _options.KiroPvcPool.Count > 0;

    private readonly IKubernetesJobClient _kubeClient;
    private readonly JobTemplateStore _templateStore;
    private readonly DispatchServiceOptions _options;
    private readonly IPipelineConfigStore _configStore;
    private readonly IModelFetchReceiver _modelFetchReceiver;
    private readonly IAgentStartGate _gate;
    private readonly int? _pollTimeoutSecondsOverride; // non-null only in tests
    private readonly int _pollIntervalMs;

    public ModelFetchJobService(
        ModelFetchJobDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        _kubeClient = deps.KubeClient;
        _templateStore = deps.TemplateStore;
        _options = deps.Options;
        _configStore = deps.ConfigStore;
        _modelFetchReceiver = deps.ModelFetchReceiver;
        _gate = deps.Gate;
        _pollTimeoutSecondsOverride = deps.PollTimeoutSecondsOverride;
        _pollIntervalMs = deps.PollIntervalMs;
        _ = deps.Logger; // consumed via static Log; parameter kept for test injection
    }

    internal static (string Tool, string? AuthMode) FetchTargetOf(string credential) =>
        credential switch
        {
            AgentCredentials.ClaudeSubscription => (JobTemplateProviderType.Claude, ClaudeCodeAuthModes.Subscription),
            AgentCredentials.ClaudeApiKey => (JobTemplateProviderType.Claude, ClaudeCodeAuthModes.ApiKey),
            AgentCredentials.Opencode => (JobTemplateProviderType.Opencode, (string?)null),
            _ when credential.StartsWith(AgentCredentials.OpencodeBackendPrefix, StringComparison.Ordinal) =>
                (JobTemplateProviderType.Opencode, null),
            _ => (credential, null),
        };

    /// <summary>
    /// Dispatches a one-shot k8s Job running the agent binary for the credential's first job
    /// template, waits for its agent to report the tool's models, and deletes the Job. Never throws for a failed
    /// fetch; a cancelled one answers <see cref="ModelFetchReasons.Cancelled"/>.
    /// </summary>
    public async Task<ModelFetchOutcome> FetchModelsAsync(string credential, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var (providerType, authMode) = FetchTargetOf(credential);

        // Spec 043 Req 8a: the fetch-models pod receives only HMAC-SHA256(master key, job name).
        if (string.IsNullOrEmpty(_options.AgentApiKeyValue))
        {
            const string msg = "AGENT_API_KEY is not configured on the API, so no agent key can be issued for the fetch-models pod.";
            Log.Error("ModelFetchJobService: {Message}", msg);
            return ModelFetchOutcome.Failed(ModelFetchReasons.JobFailed, msg);
        }

        // Read timeout from config each call so UI changes take effect without restart.
        var config = await _configStore.LoadPipelineConfigAsync(ct);
        var waitSeconds = Math.Min(_pollTimeoutSecondsOverride ?? config.ModelFetchTimeoutSeconds, MaxWaitSeconds);

        // ── 1. Resolve job template ──────────────────────────────────────
        var template = _templateStore.GetAllTemplates()
            .FirstOrDefault(t => string.Equals(t.ProviderType, providerType, StringComparison.OrdinalIgnoreCase));

        if (template is null)
        {
            var msg = $"No job template found for provider type '{providerType}'. " +
                      "Ensure a matching entry exists in the job-templates ConfigMap.";
            Log.Warning("ModelFetchJobService: {Message}", msg);
            return ModelFetchOutcome.Failed(ModelFetchReasons.NoTemplate, msg);
        }

        // ── 2. Create the Job (Kiro: inside the start lock, on a free PVC) ─
        var jobName = $"{JobNamePrefix}{Guid.NewGuid().ToString("N")[..8]}";
        var started = JobTemplateProviderType.IsKiro(providerType)
            ? await StartKiroJobAsync(template, jobName, waitSeconds, ct)
            : await StartJobAsync(template, jobName, null, waitSeconds, ct);
        if (started is not null)
            return started;

        // ── 3. Wait for the agent to connect and report, then clean up ───
        ModelFetchOutcome outcome;
        try
        {
            var result = await WaitForAgentModelsAsync(jobName, template.ProviderType, authMode, waitSeconds, ct);
            outcome = result.Failure switch
            {
                ModelFetchFailure.None => new ModelFetchOutcome(result.Models, null, null, jobName),
                ModelFetchFailure.NotConnected => await DescribeNotConnectedAsync(jobName, result.Error!, ct),
                ModelFetchFailure.ToolError => ModelFetchOutcome.Failed(ModelFetchReasons.ToolError, result.Error!, jobName),
                ModelFetchFailure.Cancelled => ModelFetchOutcome.Failed(ModelFetchReasons.Cancelled, result.Error!, jobName),
                _ => ModelFetchOutcome.Failed(ModelFetchReasons.NoAnswer, result.Error!, jobName),
            };
        }
        finally
        {
            if (await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                    _kubeClient, jobName, _options.Namespace, Log,
                    "ModelFetchJobService: cleanup", CancellationToken.None))
                Log.Debug("ModelFetchJobService: deleted job {JobName}", jobName);
        }

        if (outcome.Error is not null)
            Log.Warning("ModelFetchJobService: fetch failed — {Error}", LogSanitizer.SanitizeForLog(outcome.Error));
        else
            Log.Information("ModelFetchJobService: fetched {Count} model(s) via job {JobName}",
                outcome.Models.Count, jobName);

        return outcome;
    }

    // Req 2.12, DD14: the PVC is taken inside the dispatch-agents lock from those no unfinished agent or model-fetch
    // Job holds, and the Job is created before the lock is released, as a chat does. No limit is checked (D13).
    private async Task<ModelFetchOutcome?> StartKiroJobAsync(
        JobTemplate template, string jobName, int waitSeconds, CancellationToken ct)
    {
        if (_options.KiroPvcPool.Count == 0)
        {
            Log.Warning("ModelFetchJobService: {Message}", NoKiroPvcText);
            return ModelFetchOutcome.Failed(ModelFetchReasons.NoCredentialPvc, NoKiroPvcText);
        }

        try
        {
            await using var lease = await _gate.EnterAsync(ct);
            var pvc = _options.KiroPvcPool.FirstOrDefault(p => !lease.Jobs.HeldPvcs.Contains(p));
            if (pvc is null)
            {
                Log.Warning("ModelFetchJobService: all {Count} Kiro PVCs are in use; no model-fetch Job started",
                    _options.KiroPvcPool.Count);
                return ModelFetchOutcome.Failed(ModelFetchReasons.NoCredentialPvc, KiroPvcsInUseText);
            }

            return await StartJobAsync(template, jobName, pvc, waitSeconds, ct);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // A client timeout surfaces as a cancellation while ct is live: a failure, not the user's cancel.
            Log.Warning(ex, "ModelFetchJobService: the agent start lock was not acquired; no model-fetch Job started");
            return ModelFetchOutcome.Failed(ModelFetchReasons.StartLock, LockBusyText);
        }
        catch (AgentCountUnavailableException ex)
        {
            Log.Warning(ex, "ModelFetchJobService: the agent Jobs could not be listed; no model-fetch Job started");
            return ModelFetchOutcome.Failed(ModelFetchReasons.StartLock, JobsUnlistableText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ModelFetchOutcome.Failed(ModelFetchReasons.Cancelled, CancelledText);
        }
    }

    // Creates the Job and its agent key Secret; null on success, else the failure (the Job is then deleted).
    private async Task<ModelFetchOutcome?> StartJobAsync(
        JobTemplate template, string jobName, string? pvcName, int waitSeconds, CancellationToken ct)
    {
        // The job runs the normal agent binary in chat mode (an idle SignalR agent). The agent connects
        // to the hub, registers, receives RequestFetchModels, and reports results back.
        var job = BuildFetchModelsJob(template, jobName, pvcName, waitSeconds);
        try
        {
            await _kubeClient.CreateJobAsync(job, _options.Namespace, ct);
            Log.Information("ModelFetchJobService: created job {JobName} in namespace {Namespace}",
                jobName, _options.Namespace);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ModelFetchOutcome.Failed(
                ModelFetchReasons.Cancelled, "Fetch models was cancelled before the job could be created.", jobName);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "ModelFetchJobService: failed to create job {JobName}", jobName);
            return ModelFetchOutcome.Failed(
                ModelFetchReasons.JobFailed, $"Failed to create fetch-models job: {ex.Message}", jobName);
        }

        var agentKeyError = await IssueJobAgentKeyAsync(jobName, ct);
        if (agentKeyError is null)
            return null;
        return ModelFetchOutcome.Failed(
            ct.IsCancellationRequested ? ModelFetchReasons.Cancelled : ModelFetchReasons.JobFailed, agentKeyError, jobName);
    }

    // Returns null on success, otherwise the error to report (the job has then been deleted).
    private async Task<string?> IssueJobAgentKeyAsync(string jobName, CancellationToken ct)
    {
        // Created after the job so the job owns it. Without it the pod cannot authenticate, so on
        // failure the job is deleted rather than left waiting until its deadline.
        try
        {
            var jobUid = await AgentJobKeySecret.ReadJobUidAsync(_kubeClient, _options.Namespace, jobName, ct);
            if (string.IsNullOrEmpty(jobUid))
                Log.Warning("ModelFetchJobService: creating the agent key Secret for job {JobName} without OwnerReference — it will not be deleted with the job", jobName);
            await AgentJobKeySecret.CreateForJobAsync(
                _kubeClient, _options.Namespace, jobName, jobUid, _options.AgentApiKeyValue, ct);
            return null;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "ModelFetchJobService: failed to create the agent key Secret for job {JobName} — deleting the job", jobName);
            await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                _kubeClient, jobName, _options.Namespace, Log,
                "ModelFetchJobService: rollback after agent key Secret failure", CancellationToken.None);
            return ct.IsCancellationRequested
                ? "Fetch models was cancelled before the job's agent key could be created."
                : $"Failed to create the fetch-models job's agent key: {ex.Message}";
        }
    }

    private async Task<ModelFetchReceiveResult> WaitForAgentModelsAsync(
        string jobName, string tool, string? authMode, int waitSeconds, CancellationToken ct)
    {
        // AGENT_ID is the job name (JobSpecBuilder), the identity the job's agent key is issued for.
        // ModelFetchService.WaitAndFetchAsync polls the registry until that agent appears,
        // then sends RequestFetchModels and awaits ReportFetchModelsResult — all over the
        // existing hub connection. No pod log reads, no pods/log RBAC required.
        try
        {
            return authMode is null
                ? await _modelFetchReceiver.WaitAndFetchAsync(
                    agentIdPrefix: jobName,
                    tool: tool,
                    timeoutSeconds: waitSeconds,
                    pollIntervalMs: _pollIntervalMs,
                    ct: ct)
                : await _modelFetchReceiver.WaitAndFetchAsync(
                    agentIdPrefix: jobName,
                    tool: tool,
                    authMode: authMode,
                    timeoutSeconds: waitSeconds,
                    pollIntervalMs: _pollIntervalMs,
                    ct: ct);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ModelFetchJobService: unexpected error for job {JobName}", jobName);
            return ct.IsCancellationRequested
                ? ModelFetchReceiveResult.Failed(ModelFetchFailure.Cancelled, CancelledText)
                : ModelFetchReceiveResult.Failed(
                    ModelFetchFailure.NoAnswer, $"Unexpected error waiting for fetch-models agent: {ex.Message}");
        }
    }

    // Req 2.13, DD14: when the pod never connected, say why if Kubernetes knows.
    private async Task<ModelFetchOutcome> DescribeNotConnectedAsync(string jobName, string defaultError, CancellationToken ct)
    {
        V1Pod? pod;
        try
        {
            var pods = await _kubeClient.ListPodsAsync(_options.Namespace, "job-name=" + jobName, ct);
            pod = pods?.Items?.FirstOrDefault();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ModelFetchOutcome.Failed(ModelFetchReasons.Cancelled, CancelledText, jobName);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ModelFetchJobService: could not read the pod of job {JobName}", jobName);
            pod = null;
        }

        var scheduled = pod?.Status?.Conditions?.FirstOrDefault(c => c.Type == "PodScheduled");
        if (pod?.Status?.Phase == "Pending" && scheduled?.Status == "False")
        {
            var message = scheduled.Message ?? scheduled.Reason ?? "no reason given";
            if (message.Length > MaxSchedulerMessageLength)
                message = message[..MaxSchedulerMessageLength];
            return ModelFetchOutcome.Failed(
                ModelFetchReasons.NotScheduled, $"The model-fetch pod could not be scheduled: {message}", jobName);
        }

        var waiting = (pod?.Status?.InitContainerStatuses ?? [])
            .Concat(pod?.Status?.ContainerStatuses ?? [])
            .Select(s => s.State?.Waiting?.Reason)
            .OfType<string>()
            .ToList();
        if (waiting.FirstOrDefault(r => r is "ErrImagePull" or "ImagePullBackOff") is { } pull)
            return ModelFetchOutcome.Failed(
                ModelFetchReasons.NotConnected, $"The model-fetch pod cannot pull its image ({pull})", jobName);
        if (waiting.FirstOrDefault(r => r is "ContainerCreating" or "PodInitializing") is { } creating)
            return ModelFetchOutcome.Failed(
                ModelFetchReasons.NotConnected, $"The model-fetch pod is still starting ({creating})", jobName);

        return ModelFetchOutcome.Failed(ModelFetchReasons.NotConnected, defaultError, jobName);
    }

    private V1Job BuildFetchModelsJob(JobTemplate template, string jobName, string? pvcName, int waitSeconds)
    {
        // Build a full job spec from the template — the agent pod runs the standard agent
        // binary, connects to the hub, and handles RequestFetchModels normally.
        var job = JobSpecBuilder.Build(template, new JobSpecBuilder.BuildContext
        {
            WorkItemId = null,           // no work item — agent enters SignalR mode
            AgentSelector = string.Empty,
            TimeoutSeconds = waitSeconds,
            JobName = jobName,
            ClaimedPvc = pvcName,
            OrchestratorUrl = _options.OrchestratorUrl,
            AgentApiKeySecretName = _options.AgentApiKeySecretName,
            AgentServiceAccountName = _options.AgentServiceAccountName,
            Namespace = _options.Namespace,
            // Req 2.3 (b): the tool's credentials, as a run of that tool gets them. JobSpecBuilder adds the Claude
            // Secret keys only to Claude templates.
            OpencodeConfigSecretName = JobTemplateProviderType.IsOpencode(template.ProviderType)
                ? _options.OpencodeConfigSecretName : null,
            ClaudeAuthSecretName = _options.ClaudeAuthSecretName,
            // Req 8.2, DD4: the fetch pod's spans join the ModelList.Update trace.
            TraceParent = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null,
        });

        // F1, req 2.3 (a): without --mode the agent refuses to start. Chat mode without AGENT_CHAT_MODE is an idle
        // SignalR agent that answers RequestFetchModels and is never given a chat.
        var container = job.Spec.Template.Spec.Containers[0];
        container.Args ??= new List<string>();
        container.Args.Add(AgentDefaults.CliModeChat);
        container.Env ??= new List<V1EnvVar>();
        container.Env.Add(new V1EnvVar { Name = AgentDefaults.EnvAgentProviderType, Value = template.ProviderType });
        container.Resources = FetchResources(container.Resources?.Limits);

        // Override job metadata only — the pod template keeps its labels (caa/agent-pod).
        job.Metadata.Labels = new Dictionary<string, string>
        {
            ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
            ["app.kubernetes.io/component"] = "model-fetch",
            ["caa/job-type"] = JobTypeLabel
        };

        // One-shot diagnostic: no retries, short TTL, tighter deadline.
        job.Spec.BackoffLimit = 0;
        job.Spec.TtlSecondsAfterFinished = 300;
        job.Spec.ActiveDeadlineSeconds = waitSeconds + 30;

        return job;
    }

    // Req 2.13, DD14: small requests; the template's limits stay, and no request passes its limit.
    internal static V1ResourceRequirements FetchResources(IDictionary<string, ResourceQuantity>? limits) => new()
    {
        Requests = new Dictionary<string, ResourceQuantity>
        {
            ["cpu"] = AtMostLimit(FetchCpuRequest, limits, "cpu"),
            ["memory"] = AtMostLimit(FetchMemoryRequest, limits, "memory"),
        },
        Limits = limits,
    };

    private static ResourceQuantity AtMostLimit(string request, IDictionary<string, ResourceQuantity>? limits, string name)
    {
        var quantity = new ResourceQuantity(request);
        return limits is not null && limits.TryGetValue(name, out var limit) && limit.ToDecimal() < quantity.ToDecimal()
            ? new ResourceQuantity(limit.ToString())
            : quantity;
    }
}
