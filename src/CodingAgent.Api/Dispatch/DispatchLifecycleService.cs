using System.Text.Json;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.Models;
using k8s.Autorest;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace CodingAgent.Api.Dispatch;

/// <summary>
/// Shared K8s Job dispatch lifecycle extracted from DispatchService.
/// Handles: PVC selection, WorkItem load, pre-write, K8s Job creation, secret creation,
/// race detection, status transition to Dispatched, and metric recording.
/// Used by DispatchService for regular (non-consolidation) items.
/// </summary>
internal sealed class DispatchLifecycleService : IDisposable
{
    private readonly Serilog.ILogger _log;

    private readonly SemaphoreSlim _pvcSelectLock = new(1, 1);

    private readonly IKubernetesJobClient _kubeClient;
    private readonly WorkItemTransitionService _transitionService;
    private readonly DispatchServiceOptions _options;

    public DispatchLifecycleService(
        IKubernetesJobClient kubeClient,
        WorkItemTransitionService transitionService,
        DispatchServiceOptions options,
        Serilog.ILogger? logger = null)
    {
        _kubeClient = kubeClient;
        _transitionService = transitionService;
        _options = options;
        _log = logger ?? Serilog.Log.ForContext<DispatchLifecycleService>();
    }

    /// <summary>
    /// Queries the database for claimed PVCs, excludes inflight claims, and returns available PVCs
    /// from the given pool. Used by DispatchService.
    /// </summary>
    /// <param name="db">Database context for querying claimed PVCs.</param>
    /// <param name="pvcPool">Configured PVC pool to check availability against.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// A result containing the list of available PVCs and the count of claimed PVCs (for telemetry).
    /// </returns>
    public static async Task<PvcAvailabilityResult> QueryAvailablePvcsAsync(
        PipelineDbContext db, IReadOnlyList<string> pvcPool, CancellationToken ct)
    {
        var claimedPvcs = await db.WorkItems
            .Where(w => w.ClaimedPvcName != null &&
                        (w.Status == WorkItemStatus.Dispatched ||
                         w.Status == WorkItemStatus.Running))
            .Select(w => w.ClaimedPvcName!)
            .ToListAsync(ct);

        var availablePvcs = pvcPool
            .Except(claimedPvcs, StringComparer.Ordinal)
            .ToList();

        return new PvcAvailabilityResult(availablePvcs, claimedPvcs.Count);
    }

    /// <summary>
    /// The PVCs of the pool a dispatch can take: not claimed by an active WorkItem
    /// (<see cref="QueryAvailablePvcsAsync"/>), and not mounted by an agent Job that has not ended
    /// (<paramref name="heldPvcs"/>, from the agent start gate's Job list, spec 057 DD1). The second covers chats,
    /// which have no WorkItem. The gate lists the Jobs once per start and refuses the start when it cannot.
    /// </summary>
    public async Task<PvcAvailabilityResult> QueryDispatchablePvcsAsync(
        PipelineDbContext db, IReadOnlySet<string> heldPvcs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heldPvcs);
        var result = await QueryAvailablePvcsAsync(db, _options.KiroPvcPool, ct);
        if (result.AvailablePvcs.Count == 0)
            return result;

        return result with { AvailablePvcs = [.. result.AvailablePvcs.Where(p => !heldPvcs.Contains(p))] };
    }


    /// <summary>
    /// Shared dispatch lifecycle for WorkItems.
    /// Handles: PVC selection, WorkItem load, project-secret loading, pre-write, K8s Job creation,
    /// secret creation, race detection, status transition to Dispatched, and metric recording.
    /// Once the K8s Job is created, the remaining steps ignore <c>ct</c>, so a cancelled request cannot leave a running Job behind a Pending WorkItem.
    /// </summary>
    /// <param name="onDispatchSuccess">
    /// Called inside the final try block after successful Dispatched save.
    /// The only production caller uses it to mark the dispatch as successful.
    /// </param>
    public async Task ExecuteDispatchLifecycleAsync(
        DispatchLifecycleContext ctx,
        Func<WorkItemEntity, Task>? onDispatchSuccess,
        CancellationToken ct)
    {
        var db = ctx.Db;
        var item = ctx.Item;
        var template = ctx.Template;
        var isKiroAgent = ctx.IsKiro;
        var availablePvcs = ctx.AvailablePvcs;
        var logPrefix = ctx.LogPrefix;

        // Generate deterministic job name
        var jobName = GenerateJobName(item.Id);

        // Select a PVC for kiro agents directly from the available pool (RWO makes label patching unnecessary).
        var claimedPvc = isKiroAgent ? await SelectPvcAsync(availablePvcs, item.Id, logPrefix, ct) : null;
        if (isKiroAgent && claimedPvc is null)
            return;

        // Load the full WorkItem and its project secrets. A throwing secret load releases the
        // claimed PVC like any other failure before the Job exists.
        WorkItemEntity? workItem;
        Dictionary<string, string>? projectSecrets = null;
        try
        {
            workItem = await db.WorkItems.FindAsync([item.Id], ct);
            // Every dispatch claims a Pending item; any other status means another process got there first.
            if (workItem is null || workItem.Status != WorkItemStatus.Pending)
            {
                // Item was modified by another process
                ReleaseClaimedPvc(claimedPvc, availablePvcs);
                return;
            }

            if (workItem.ProjectId.HasValue)
                projectSecrets = await LoadProjectSecretsAsync(db, workItem.ProjectId.Value.ToString(), ct);
        }
        catch
        {
            ReleaseClaimedPvc(claimedPvc, availablePvcs);
            throw;
        }

        // Pre-write K8sJobName to WorkItem BEFORE K8s API call.
        // ClaimedPvcName is NOT written here — it is set atomically with Status=Dispatched
        // in FinalizeDispatchAsync (see below) so that a Pending WorkItem never holds a
        // non-null ClaimedPvcName in the database. Pre-writing ClaimedPvcName would pin the
        // item to a specific PVC for its entire queue lifetime, causing starvation if that
        // PVC stays busy.
        workItem.K8sJobName = jobName;
        // The stored job template may have been emptied since the routing (PendingHoldResets.ResetJobTemplatesAsync).
        workItem.AgentSelector = item.AgentSelector;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _log.Warning(ex, "DispatchLifecycleService: concurrency conflict pre-writing {LogPrefix}K8sJobName for {WorkItemId}", logPrefix, item.Id);
            ReleaseClaimedPvc(claimedPvc, availablePvcs);
            return;
        }
        catch
        {
            ReleaseClaimedPvc(claimedPvc, availablePvcs);
            throw;
        }

        // Create K8s Job via JobSpecBuilder, together with its agent key Secret
        var (jobReady, jobUid, mountedPvc) = await CreateK8sJobAsync(db, new K8sJobCreationContext(item, workItem, template, jobName, claimedPvc, availablePvcs, projectSecrets, logPrefix), ct);
        if (!jobReady)
            return;

        // The Job of an earlier attempt can mount another volume than the one selected here. The selected one
        // is then back in the pool already, so this attempt holds no volume any more.
        var heldPvc = mountedPvc == claimedPvc ? claimedPvc : null;

        // The Job exists from here on and runs whether or not the caller still waits. Finish the
        // dispatch without the caller's token: a cancellation now would leave the WorkItem Pending
        // while its Job runs, and the agent's Pending → Running transition would be rejected.
        var afterJobCt = CancellationToken.None;

        // Create per-job K8s Secret if project has secrets
        await CreateJobSecretIfNeededAsync(jobName, jobUid, item.Id, projectSecrets, logPrefix, afterJobCt);

        // Update to Dispatched — clear change tracker first to get fresh state
        // (avoids stale entity if another service modified the item during K8s API call)
        var (shouldContinue, reloadedWorkItem) = await HandleOrphanedJobIfRaceDetectedAsync(ctx, jobName, heldPvc, afterJobCt);
        if (!shouldContinue)
            return;

        workItem = reloadedWorkItem!;
        workItem.Status = WorkItemStatus.Dispatched;
        workItem.DispatchedAt = DateTimeOffset.UtcNow;
        // Set ClaimedPvcName on the reloaded (actively tracked) entity so it is persisted
        // atomically with Status=Dispatched. Must target this reloaded reference — the
        // earlier workItem reference was detached when HandleOrphanedJobIfRaceDetectedAsync
        // called db.ChangeTracker.Clear() before re-fetching from the DB.
        workItem.ClaimedPvcName = mountedPvc;
        // Spec 056 DD7: a dispatched item is held no more; cleared in the same save as Dispatched.
        WorkItemHolds.Clear(workItem);

        await FinalizeDispatchAsync(ctx, workItem, onDispatchSuccess, _log, afterJobCt);
    }

    /// <summary>
    /// Returns the claimed PVC to the available pool.
    /// A no-op when <paramref name="claimedPvc"/> is null (non-kiro agents never claim a PVC).
    /// </summary>
    private static void ReleaseClaimedPvc(string? claimedPvc, List<string> availablePvcs)
    {
        if (claimedPvc is not null)
            availablePvcs.Add(claimedPvc);
    }

    /// <summary>
    /// Selects a PVC from the available pool under <see cref="_pvcSelectLock"/> for a kiro agent.
    /// Returns the claimed PVC name, or null if the pool is empty (caller should return early).
    /// </summary>
    private async Task<string?> SelectPvcAsync(
        List<string> availablePvcs, Guid workItemId, string logPrefix, CancellationToken ct)
    {
        await _pvcSelectLock.WaitAsync(ct);
        try
        {
            var claimedPvc = availablePvcs.FirstOrDefault();
            if (claimedPvc is null)
            {
                _log.Information("DispatchLifecycleService: {LogPrefix}no PVC available for WorkItem {WorkItemId}, skipping",
                    logPrefix, workItemId);
                return null;
            }
            availablePvcs.Remove(claimedPvc);
            return claimedPvc;
        }
        finally
        {
            _pvcSelectLock.Release();
        }
    }

    /// <summary>
    /// Saves the Dispatched status transition, records metrics, updates concurrency tracking,
    /// and invokes the variant-specific post-dispatch success callback. Running agents are counted from the Kubernetes
    /// Jobs (spec 057), so nothing is tracked here.
    /// </summary>
    private static async Task FinalizeDispatchAsync(
        DispatchLifecycleContext ctx,
        WorkItemEntity workItem,
        Func<WorkItemEntity, Task>? onDispatchSuccess,
        Serilog.ILogger log,
        CancellationToken ct)
    {
        var db = ctx.Db;
        var item = ctx.Item;
        var logPrefix = ctx.LogPrefix;
        var jobName = workItem.K8sJobName!;
        try
        {
            await db.SaveChangesAsync(ct);

            // Record dispatch latency / pending duration metric
            WorkDistributionTelemetry.RecordDispatchLatency(workItem.DispatchedAt!.Value, workItem.OriginalEnqueuedAt, workItem.CreatedAt, item.AgentSelector);

            log.Information(
                "DispatchLifecycleService: {LogPrefix}WorkItem {WorkItemId} dispatched as Job {JobName} (selector={Selector}, pvc={Pvc})",
                logPrefix, item.Id, jobName, item.AgentSelector, workItem.ClaimedPvcName ?? "none");

            // Variant-specific post-dispatch success action
            if (onDispatchSuccess is not null)
                await onDispatchSuccess(workItem);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            log.Warning(ex, "DispatchLifecycleService: concurrency conflict updating {LogPrefix}WorkItem {WorkItemId} to Dispatched", logPrefix, item.Id);
            // Job exists in K8s — ReconciliationService will reconcile
        }
    }

    /// <summary>
    /// Fails a work item with the given error message. Transitions to Failed with InfrastructureFailure reason.
    /// </summary>
    public async Task FailWorkItemAsync(Guid workItemId, string errorMessage, CancellationToken ct)
    {
        await _transitionService.TransitionAsync(
            workItemId,
            WorkItemStatus.Failed,
            WorkItemMutationFactory.Failed(
                errorMessage: errorMessage,
                failureReason: FailureReason.InfrastructureFailure),
            ct: ct);

        _log.Warning("DispatchLifecycleService: WorkItem {WorkItemId} failed: {Error}", workItemId, errorMessage);
    }

    /// <summary>
    /// Loads project secrets from the project's Settings JSON.
    /// </summary>
    public static async Task<Dictionary<string, string>?> LoadProjectSecretsAsync(
        PipelineDbContext db, string projectId, CancellationToken ct)
    {
        if (!Guid.TryParse(projectId, out var projGuid))
            return null;

        var settingsJson = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projGuid)
            .Select(p => p.Settings)
            .FirstOrDefaultAsync(ct);

        if (settingsJson is null)
            return null;

        // Read Secrets from the Settings JSONB — stored under a "Secrets" property
        using var project = JsonDocument.Parse(settingsJson);
        if (project.RootElement.TryGetProperty("Secrets", out var secretsElement) &&
            secretsElement.ValueKind == JsonValueKind.Object)
        {
            var result = new Dictionary<string, string>();
            foreach (var prop in secretsElement.EnumerateObject())
            {
                result[prop.Name] = prop.Value.GetString() ?? "";
            }
            return result.Count > 0 ? result : null;
        }

        return null;
    }

    // ── K8s Job Creation ────────────────────────────────────────────────

    /// <summary>
    /// Groups the parameters of <see cref="CreateK8sJobAsync"/> related to the job being created,
    /// reducing its parameter count (S107).
    /// </summary>
    private sealed record K8sJobCreationContext(
        PendingWorkItemProjection Item,
        WorkItemEntity WorkItem,
        JobTemplate Template,
        string JobName,
        string? ClaimedPvc,
        List<string> AvailablePvcs,
        Dictionary<string, string>? ProjectSecrets,
        string LogPrefix);

    /// <summary>
    /// Creates a K8s Job via JobSpecBuilder, then the Job's agent key Secret
    /// (<see cref="AgentJobKeySecret"/>). A 409 Conflict means the Job name is taken: the existing Job
    /// is reused only when it is this WorkItem's (<see cref="ReadExistingJobOfWorkItemAsync"/>).
    /// Any failure releases the PVC and returns not ready. A missing master key, a Job that cannot be
    /// created, a name taken by another Job, and a key Secret that cannot be created for a Job created here
    /// also fail the WorkItem; that Job is deleted, because its pod could never authenticate.
    /// The Job of an earlier attempt is never deleted here. When the existing Job cannot be read, or an
    /// earlier attempt's Job cannot be given its key Secret, the WorkItem stays Pending, so that a later
    /// attempt can finish it.
    /// When ready, also returns the Job's UID (null when it could not be read), so the caller can
    /// make the Job own the project-secrets Secret without reading the Job again, and the PVC the
    /// Job mounts, which for an earlier attempt's Job need not be the one selected for this attempt.
    /// </summary>
    private async Task<(bool Ready, string? JobUid, string? MountedPvc)> CreateK8sJobAsync(
        PipelineDbContext db,
        K8sJobCreationContext ctx,
        CancellationToken ct)
    {
        // Spec 043 Req 8a: the pod receives only HMAC-SHA256(master key, job name). Without the
        // master key that credential cannot be issued, so fail the dispatch rather than start a pod
        // that cannot authenticate.
        if (string.IsNullOrEmpty(_options.AgentApiKeyValue))
        {
            _log.Error("DispatchLifecycleService: AGENT_API_KEY is not configured — cannot issue an agent key for Job {JobName} ({LogPrefix}WorkItem {WorkItemId})",
                ctx.JobName, ctx.LogPrefix, ctx.Item.Id);
            await HandleJobCreationFailureAsync(db, ctx, "AGENT_API_KEY is not configured on the API, so no agent key can be issued", ct);
            return (false, null, null);
        }

        V1Job? existingJob = null; // set when an earlier attempt already created this WorkItem's Job
        try
        {
            var buildCtx = new JobSpecBuilder.BuildContext
            {
                WorkItemId = ctx.Item.Id,
                AgentSelector = ctx.Item.AgentSelector,
                TimeoutSeconds = ctx.Item.TimeoutSeconds,
                JobName = ctx.JobName,
                ClaimedPvc = ctx.ClaimedPvc,
                OrchestratorUrl = _options.OrchestratorUrl,
                AgentApiKeySecretName = _options.AgentApiKeySecretName,
                AgentServiceAccountName = _options.AgentServiceAccountName,
                Namespace = _options.Namespace,
                OpencodeConfigSecretName = _options.OpencodeConfigSecretName,
                ClaudeAuthSecretName = _options.ClaudeAuthSecretName,
                ProjectSecrets = ctx.ProjectSecrets,
                TraceParent = ctx.WorkItem.TraceParent
            };
            var job = JobSpecBuilder.Build(ctx.Template, buildCtx);
            await _kubeClient.CreateJobAsync(job, _options.Namespace, ct);
        }
        catch (HttpOperationException httpEx) when (httpEx.Response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            _log.Information(httpEx, "DispatchLifecycleService: K8s Job {JobName} already exists (409 Conflict), reading it", ctx.JobName);
            existingJob = await ReadExistingJobOfWorkItemAsync(db, ctx, ct);
            if (existingJob is null)
                return (false, null, null);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "DispatchLifecycleService: failed to create K8s Job {JobName} for {LogPrefix}WorkItem {WorkItemId}", ctx.JobName, ctx.LogPrefix, ctx.Item.Id);
            await HandleJobCreationFailureAsync(db, ctx, $"K8s Job creation failed: {ex.Message}", ct);
            return (false, null, null);
        }

        var mountedPvc = ResolveMountedPvc(ctx, existingJob);

        // The key Secret is created after the Job so that the Job owns it and Kubernetes deletes it
        // with the Job. A pod that starts before the Secret exists waits in CreateContainerConfigError
        // and the kubelet retries until the Secret appears.
        string? jobUid = null;
        try
        {
            jobUid = existingJob is null ? await GetJobUidAsync(ctx.JobName, ct) : existingJob.Metadata.Uid;
            if (string.IsNullOrEmpty(jobUid))
                _log.Warning("DispatchLifecycleService: creating agent key Secret for Job {JobName} without OwnerReference — secret will not be auto-GC'd",
                    ctx.JobName);
            await AgentJobKeySecret.CreateForJobAsync(
                _kubeClient, _options.Namespace, ctx.JobName, jobUid, _options.AgentApiKeyValue, ct);
        }
        catch when (ct.IsCancellationRequested)
        {
            // Cancelled between the Job and its key Secret: the pod of a Job created here could never
            // authenticate, so remove it and let the cancellation propagate. An earlier attempt's Job stays.
            if (existingJob is null)
                await DeleteJobWithoutKeyAsync(ctx.JobName);
            throw;
        }
        catch (Exception ex) when (existingJob is not null)
        {
            _log.Error(ex, "DispatchLifecycleService: failed to create the agent key Secret for Job {JobName} of an earlier attempt — keeping the Job, {LogPrefix}WorkItem {WorkItemId} stays Pending",
                ctx.JobName, ctx.LogPrefix, ctx.Item.Id);
            // A selected volume that the Job does not mount is back in the pool already.
            if (mountedPvc == ctx.ClaimedPvc)
                ReleaseClaimedPvc(ctx.ClaimedPvc, ctx.AvailablePvcs);
            return (false, null, null);
        }
        catch (Exception ex)
        {
            // Includes a Kubernetes client timeout, which surfaces as an OperationCanceledException
            // without ct being cancelled.
            _log.Error(ex, "DispatchLifecycleService: failed to create the agent key Secret for Job {JobName} ({LogPrefix}WorkItem {WorkItemId}) — deleting the Job",
                ctx.JobName, ctx.LogPrefix, ctx.Item.Id);
            await DeleteJobWithoutKeyAsync(ctx.JobName);
            await HandleJobCreationFailureAsync(db, ctx, $"Agent key Secret creation failed: {ex.Message}", ct);
            return (false, null, null);
        }

        return (true, jobUid, mountedPvc);
    }

    /// <summary>
    /// Reads the Job that took this WorkItem's Job name, so that the dispatch of an earlier attempt can be
    /// finished. Returns it only when its <see cref="AgentJobSnapshot.WorkItemIdLabel"/> names this WorkItem.
    /// Otherwise returns null, releases the PVC and leaves the Job alone: a Job of another WorkItem, or without
    /// the label, fails the WorkItem; a Job that cannot be read leaves it Pending.
    /// </summary>
    private async Task<V1Job?> ReadExistingJobOfWorkItemAsync(
        PipelineDbContext db, K8sJobCreationContext ctx, CancellationToken ct)
    {
        V1Job? job = null;
        Exception? readFailure = null;
        try
        {
            job = await _kubeClient.ReadJobAsync(ctx.JobName, _options.Namespace, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Includes a Kubernetes client timeout, as for the key Secret.
            readFailure = ex;
        }

        if (job is null)
        {
            _log.Warning(readFailure, "DispatchLifecycleService: existing K8s Job {JobName} could not be read — {LogPrefix}WorkItem {WorkItemId} stays Pending",
                ctx.JobName, ctx.LogPrefix, ctx.Item.Id);
            ReleaseClaimedPvc(ctx.ClaimedPvc, ctx.AvailablePvcs);
            return null;
        }

        string? owner = null;
        job.Metadata?.Labels?.TryGetValue(AgentJobSnapshot.WorkItemIdLabel, out owner);
        if (owner != ctx.Item.Id.ToString())
        {
            await HandleJobCreationFailureAsync(db, ctx, $"K8s Job {ctx.JobName} already exists and does not belong to this work item", ct);
            return null;
        }

        return job;
    }

    /// <summary>
    /// The PVC the WorkItem's Job mounts: the one selected for this attempt, or, for the Job of an earlier
    /// attempt, the one that Job was created with. A selected PVC that it does not mount goes back to the pool.
    /// </summary>
    private static string? ResolveMountedPvc(K8sJobCreationContext ctx, V1Job? existingJob)
    {
        if (existingJob is null)
            return ctx.ClaimedPvc;

        var mountedPvc = AgentJobPvcs.MountedBy(existingJob).FirstOrDefault();
        if (mountedPvc != ctx.ClaimedPvc)
            ReleaseClaimedPvc(ctx.ClaimedPvc, ctx.AvailablePvcs);
        return mountedPvc;
    }

    /// <summary>
    /// Deletes a Job created by this attempt whose pod could never authenticate. Not with the dispatch's
    /// token, which may be cancelled already.
    /// </summary>
    private async Task DeleteJobWithoutKeyAsync(string jobName)
        => await KubernetesJobDeleteHelper.TryDeleteJobAsync(
            _kubeClient, jobName, _options.Namespace, _log,
            "DispatchLifecycleService: agent key Secret failure rollback", CancellationToken.None);

    /// <summary>
    /// Releases the claimed PVC and fails the WorkItem when it has no Job: the Job or its agent key
    /// Secret could not be created, or the Job name is taken by another Job.
    /// </summary>
    private async Task HandleJobCreationFailureAsync(
        PipelineDbContext db, K8sJobCreationContext ctx, string reason, CancellationToken ct)
    {
        if (ctx.ClaimedPvc is not null)
        {
            ctx.WorkItem.ClaimedPvcName = null;
            ctx.AvailablePvcs.Add(ctx.ClaimedPvc);
            await db.SaveChangesAsync(ct);
        }
        try
        {
            await FailWorkItemAsync(ctx.Item.Id, reason, ct);
        }
        catch (Exception failEx) when (failEx is not OperationCanceledException)
        {
            _log.Warning(failEx,
                "DispatchLifecycleService: FailWorkItemAsync threw for WorkItem {WorkItemId} after K8s Job creation failure — item remains Pending for reconciliation",
                ctx.Item.Id);
        }
    }

    /// <summary>
    /// Creates a per-job K8s Secret if the project has secrets. Handles 409 Conflict (idempotent)
    /// and treats all other failures as non-fatal warnings.
    /// </summary>
    private async Task CreateJobSecretIfNeededAsync(
        string jobName,
        string? jobUid,
        Guid workItemId,
        Dictionary<string, string>? projectSecrets,
        string logPrefix,
        CancellationToken ct)
    {
        if (projectSecrets is null || projectSecrets.Count == 0)
            return;

        try
        {
            await CreateJobSecretAsync(jobName, jobUid, workItemId, projectSecrets, ct);
        }
        catch (HttpOperationException httpEx) when (httpEx.Response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            // Secret already exists — idempotent
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "DispatchLifecycleService: failed to create project-secrets K8s Secret for {LogPrefix}Job {JobName}", logPrefix, jobName);
            // Non-fatal: job can still run without project secrets in degraded mode
        }
    }

    /// <summary>
    /// Clears the change tracker, re-fetches the WorkItem, and checks for race conditions.
    /// If the WorkItem is no longer Pending, releases the PVC
    /// and deletes the orphaned K8s Job.
    /// Returns (true, reloadedWorkItem) if the caller should continue, or (false, null) if the caller
    /// should return early due to a detected race condition.
    /// </summary>
    private async Task<(bool shouldContinue, WorkItemEntity? reloadedWorkItem)> HandleOrphanedJobIfRaceDetectedAsync(
        DispatchLifecycleContext ctx,
        string jobName,
        string? claimedPvc,
        CancellationToken ct)
    {
        var db = ctx.Db;
        var workItemId = ctx.Item.Id;
        var availablePvcs = ctx.AvailablePvcs;
        var logPrefix = ctx.LogPrefix;
        const WorkItemStatus expectedStatus = WorkItemStatus.Pending;
        db.ChangeTracker.Clear();
        var workItem = await db.WorkItems.FindAsync([workItemId], ct);
        if (workItem is null || workItem.Status != expectedStatus)
        {
            // Race condition: another process transitioned the work item while we were creating the K8s Job.
            if (claimedPvc is not null)
                availablePvcs.Add(claimedPvc);

            var deleted = await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                _kubeClient, jobName, _options.Namespace, _log,
                $"DispatchLifecycleService: orphaned job race ({logPrefix}WorkItem {workItemId})", CancellationToken.None);
            if (deleted)
                _log.Information("DispatchLifecycleService: deleted orphaned K8s Job {JobName} — {LogPrefix}WorkItem {WorkItemId} no longer in expected status {ExpectedStatus}", jobName, logPrefix, workItemId, expectedStatus);

            return (false, null);
        }

        return (true, workItem);
    }

    /// <summary>
    /// Test-only override for retry delays in <see cref="GetJobUidAsync"/>.
    /// Mirrors <c>ResiliencePipelineFactory.TestRetryDelayOverride</c>.
    /// Set to <see cref="TimeSpan.Zero"/> in tests to prevent real wall-clock delays.
    /// Must be reset to <see langword="null"/> in test teardown.
    /// </summary>
    // NOTE [WARNING]: TestRetryDelayOverride is a static mutable field on a production type.
    // xUnit runs test classes in parallel by default; a concurrent test class that also
    // exercises GetJobUidAsync could observe an unexpected TimeSpan.Zero or null depending
    // on set/reset ordering. Also, this field is reachable in production builds — consider
    // gating with #if DEBUG or injecting delay values via constructor/options to eliminate
    // the production-visible backdoor. See: SecurityReviewer / DotNetSpecialist warnings.
    internal static TimeSpan? TestRetryDelayOverride { get; set; }

    private static TimeSpan ResolveDelay(TimeSpan configured)
        => TestRetryDelayOverride ?? configured;

    private async Task CreateJobSecretAsync(
        string jobName, string? jobUid, Guid workItemId, Dictionary<string, string> secrets, CancellationToken ct)
    {
        var secretName = $"caa-secrets-{workItemId.ToString("N")[..8]}";

        List<V1OwnerReference>? ownerReferences = null;
        if (!string.IsNullOrEmpty(jobUid))
        {
            ownerReferences =
            [
                new V1OwnerReference
                {
                    ApiVersion = "batch/v1",
                    Kind = "Job",
                    Name = jobName,
                    Uid = jobUid
                }
            ];
        }
        else
        {
            Log.Warning("DispatchLifecycleService: creating K8s Secret {SecretName} for Job {JobName} without OwnerReference — secret will not be auto-GC'd",
                secretName, jobName);
        }

        var secret = new V1Secret
        {
            Metadata = new V1ObjectMeta
            {
                Name = secretName,
                NamespaceProperty = _options.Namespace,
                OwnerReferences = ownerReferences
            },
            StringData = secrets
        };

        await _kubeClient.CreateSecretAsync(secret, _options.Namespace, ct);
    }

    /// <summary>
    /// Attempts to read the UID of the specified K8s Job, retrying up to 3 times on exceptions
    /// (200 ms then 400 ms backoff). Returns <see langword="null"/> if the UID cannot be obtained
    /// after all retries, after logging a warning.
    /// Only retries on exceptions — a null or empty UID from a successful response is returned as-is
    /// without retrying.
    /// </summary>
    private async Task<string?> GetJobUidAsync(string jobName, CancellationToken ct)
    {
        // retryDelays[i] = delay to apply BEFORE attempt i+1 (i.e. after attempt i fails).
        // 3 total attempts: attempt 0, delay 200ms, attempt 1, delay 400ms, attempt 2.
        TimeSpan[] retryDelays =
        [
            ResolveDelay(TimeSpan.FromMilliseconds(200)),
            ResolveDelay(TimeSpan.FromMilliseconds(400))
        ];
        Exception? lastException = null;

        for (int attempt = 0; attempt <= retryDelays.Length; attempt++)
        {
            try
            {
                var job = await _kubeClient.ReadJobAsync(jobName, _options.Namespace, ct);
                return job?.Metadata?.Uid;
            }
            catch (Exception ex)
            {
                // NOTE [WARNING]: OperationCanceledException (from ReadJobAsync or Task.Delay) is
                // caught here and treated as a retryable failure. If ct is cancelled mid-retry,
                // Task.Delay throws OperationCanceledException which is caught, stored as
                // lastException, and may trigger another Task.Delay on the now-cancelled token —
                // delaying cooperative shutdown by up to one extra delay period (max 400ms).
                // Fix: add `catch (OperationCanceledException) { throw; }` before this block,
                // or use `when (!ct.IsCancellationRequested)` as the catch predicate.
                // See: Correctness / DotNetSpecialist / SecurityReviewer [WARNING] findings.
                lastException = ex;
                if (attempt < retryDelays.Length)
                    await Task.Delay(retryDelays[attempt], ct);
            }
        }

        Log.Warning(lastException,
            "DispatchLifecycleService: could not obtain UID for K8s Job {JobName} after {Attempts} attempts — secret will be created without OwnerReference",
            jobName, retryDelays.Length + 1);
        return null;
    }

    /// <summary>
    /// Generates a deterministic K8s Job name from a work item ID.
    /// Delegates to <see cref="JobNameFactory.ForBrain"/> — the canonical definition of this format.
    /// Format: <c>caa-{first-8-chars-of-guid-no-dashes}</c>.
    /// Previously a static method on <c>DispatchService</c>; moved here (arch-audit 2026-08-22).
    /// </summary>
    /// <remarks>
    /// This wrapper must remain <c>internal static</c> — it is called directly by
    /// <c>DispatchServiceJobNamingPropertyTests</c> via <c>InternalsVisibleTo</c>.
    /// </remarks>
    internal static string GenerateJobName(Guid workItemId)
        => JobNameFactory.ForBrain(workItemId);

    public void Dispose()
    {
        _pvcSelectLock.Dispose();
    }
}
