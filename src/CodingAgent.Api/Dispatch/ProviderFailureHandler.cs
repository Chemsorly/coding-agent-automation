using System.Diagnostics;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api.Dispatch;

/// <summary>
/// Spec 056 DD11 (req 6.2–6.7): an agent reported that its credential cannot be used. Exactly once per run, whichever
/// completion path arrives first:
/// <list type="number">
///   <item>end the item: Dispatched or Running → Failed (<c>ProviderUnavailable</c>), only for the agent that runs it;
///     a loser (another path, a late report, another agent) stops here;</item>
///   <item>pause the item's credential (source <c>auto</c>, until the reset time when known);</item>
///   <item>end the run: history row, queue label back, agent state cleared, Job deleted;</item>
///   <item>queue the same work as a new Pending item with the retry count, priority and enqueue time, held for the
///     paused credential;</item>
///   <item>record <c>pipeline.run.outcomes</c> (<c>outcome=requeued</c>), the span attribute and one log line.</item>
/// </list>
/// A requeue never moves an item back to Pending.
/// </summary>
internal sealed class ProviderFailureHandler( // NOSONAR S107 — a DI singleton; each dependency is one store or service the requeue uses
    IDbContextFactory<PipelineDbContext> dbFactory,
    WorkItemTransitionService transitions,
    CredentialPauseStore pauses,
    IRunLifecycleManager lifecycle,
    WorkItemStore store,
    IAgentProfileStore profiles,
    TimeProvider time,
    Serilog.ILogger logger) : IProviderFailureHandler
{
    private readonly Serilog.ILogger _log = logger.ForContext<ProviderFailureHandler>();

    public async Task<bool> HandleAsync(Guid workItemId, string reporter, AgentProviderFailure failure, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(reporter);
        ArgumentNullException.ThrowIfNull(failure);
        Activity.Current?.SetTag(PipelineTelemetry.CredentialAttributes.ProviderFailure, failure.Category);

        // The row as dispatched: its credential, request, Job and carried fields.
        Infrastructure.Persistence.Entities.WorkItemEntity? before;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            before = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId, ct);
        if (before is null)
            return false;

        WorkItemPayload.TryDeserialize(before.Payload, out var request);
        var failedCredential = await FailedCredentialAsync(before, request, failure, ct);
        var credentialName = failedCredential is { } c ? AgentCredentials.DisplayName(c) : "the agent credential";
        var detail = CredentialPauseStore.CleanDetail(failure.Detail);
        var text = HoldTexts.Cut($"Requeued: {credentialName} paused — {detail}");
        var now = time.GetUtcNow();

        // 1. Compare-and-swap: only the agent that runs the item, only while it runs, only once.
        var won = await transitions.TransitionIfAsync(
            workItemId,
            w => w.Status is WorkItemStatus.Dispatched or WorkItemStatus.Running
                && (string.Equals(w.K8sJobName, reporter, StringComparison.Ordinal)
                    || string.Equals(w.AssignedAgentId, reporter, StringComparison.Ordinal)),
            WorkItemStatus.Failed,
            w =>
            {
                w.FailureReason = FailureReason.ProviderUnavailable;
                w.ErrorMessage = text;
                w.CompletedAt = now;
            },
            ct);
        if (!won)
        {
            _log.Debug("Provider failure for work item {WorkItemId} from {Reporter} already handled or not its own", workItemId,
                LogSanitizer.SanitizeForLog(reporter));
            return false;
        }

        // Once the item is Failed every other path loses the swap, so nothing below may abort the requeue: the new item
        // is created before the run is ended (its label swap would let the issue loop queue the issue first), its
        // creation is retried, and the pause and the run's end only log their failures. Nothing below gets the caller's
        // token, because the agent's retry loses the swap and cannot repair a dropped request. A cancellation caught
        // below is therefore a dependency's own timeout, a failure like any other.

        // 2. Pause the credential of the route the item ran on.
        var intended = await PauseCredentialAsync(before, failedCredential, failure, detail, now, CancellationToken.None);

        // 3. The same work, queued again; held until the credential is available.
        var newId = Guid.Empty;
        var refused = false;
        if (request is not null)
            (newId, refused) = await QueueAgainAsync(before, request, intended, now, CancellationToken.None);
        else
            _log.Error("Work item {WorkItemId}'s request cannot be read; it was ended but not queued again", workItemId);

        // 4. End the run: history row, queue label back, agent state, Job. A refused job gets no queue label: the tracker
        // may be another project's now, whose loop would start a run (spec 062 DD3).
        await EndRunAsync(before, request, refused ? $"Not queued again. {JobConnectionCheck.RefusalText}" : text, !refused,
            CancellationToken.None);

        // 5. The outcome of the ended attempt.
        var (duration, runTypeTag, _, projectName, providerTag, modelTag) =
            await RunOutcomeTelemetry.ResolveRunContextAsync(workItemId, dbFactory, CancellationToken.None);
        RunOutcomeTelemetry.RecordRunOutcomeMetrics(
            runTypeTag, "requeued", "provider_unavailable", projectName, duration, providerTag, modelTag);

        _log.Information(
            RunOutcomeTelemetry.TerminalLogTemplate,
            workItemId, WorkItemStatus.Failed, duration?.TotalSeconds ?? -1, LogSanitizer.SanitizeForLog(reporter),
            FailureReason.ProviderUnavailable, runTypeTag);

        // 6. One line per requeue (req 8.4); a refusal has its own.
        if (refused)
            return true;
        _log.Information(
            "Requeued work item {WorkItemId} ({IssueIdentifier}) as {NewWorkItemId}: {Credential} {ProviderFailure} — {PauseDetail}",
            workItemId, LogSanitizer.SanitizeForLog(before.IssueIdentifier), newId, failedCredential, failure.Category, detail);
        return true;
    }

    /// <summary>
    /// Spec 061 req 2.4: the credential of the call that failed. For an item on OpenCode it comes from the failure's
    /// model and the route the item ran on. It is the item's own credential for every other tool, and when the report
    /// names no model (an agent of an earlier release), the payload has no route, the route's profile is gone, the
    /// profiles cannot be read, or the derived credential is not one of the route's own credentials (the model comes
    /// from the agent pod: a made-up model must not pause another backend).
    /// </summary>
    private async Task<string?> FailedCredentialAsync(
        Infrastructure.Persistence.Entities.WorkItemEntity before, JobDistributionRequest? request,
        AgentProviderFailure failure, CancellationToken ct)
    {
        // Only an OpenCode credential depends on the model. Any other one is the item's own, stored at dispatch: the
        // profile's settings may have changed since, for example a Claude profile's auth mode.
        if (!AgentCredentials.IsOpencode(before.Credential)
            || string.IsNullOrWhiteSpace(failure.Model) || request?.Route is not { } route)
            return before.Credential;
        try
        {
            var profile = (await profiles.LoadAgentProfilesAsync(ct))
                .FirstOrDefault(p => string.Equals(p.Id, route.ProfileId, StringComparison.Ordinal));
            if (profile is null || AgentCredentials.For(route.Tool, profile.Settings, failure.Model) is not { } derived)
                return before.Credential;
            if (AgentCredentials.ForSnapshot(route, profile).Contains(derived, StringComparer.Ordinal))
                return derived;
            _log.Debug("Work item {WorkItemId}: the failed call's model names credential {DerivedCredential}, which its route does not use; pausing {Credential}",
                before.Id, derived, before.Credential);
            return before.Credential;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Work item {WorkItemId}: the failed call's credential cannot be derived; pausing the item's credential", before.Id);
            return before.Credential;
        }
    }

    /// <summary>Pauses the credential of the failed call; returns the pause it meant to store (null without a credential). Logs a failure.</summary>
    private async Task<AgentCredentialPause?> PauseCredentialAsync(
        Infrastructure.Persistence.Entities.WorkItemEntity before, string? credential, AgentProviderFailure failure, string detail,
        DateTimeOffset now, CancellationToken ct)
    {
        if (credential is null)
        {
            _log.Warning("Work item {WorkItemId} carries no credential; the provider failure pauses nothing", before.Id);
            return null;
        }

        var intended = new AgentCredentialPause(
            credential,
            failure.Category == AgentProviderFailure.AuthFailed ? CredentialPauseReasons.AuthFailed : CredentialPauseReasons.QuotaExhausted,
            CredentialPauseSources.Auto,
            now,
            failure.ResetsAt,
            detail,
            WorkItemId: before.Id,
            RunId: before.Id.ToString());
        try
        {
            await pauses.PauseAsync(intended, ct);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Pausing credential {Credential} for work item {WorkItemId} failed; the work is still queued again",
                credential, before.Id);
        }
        return intended;
    }

    /// <summary>Ends the run (history row, queue label back, agent state, Job); logs a failure.</summary>
    private async Task EndRunAsync(
        Infrastructure.Persistence.Entities.WorkItemEntity before, JobDistributionRequest? request, string text, bool restoreQueueLabel,
        CancellationToken ct)
    {
        try
        {
            await lifecycle.RequeueRunAsync(
                new RunId(before.Id.ToString()), text,
                new RequeueTarget(
                    request?.RunType ?? before.TaskType.ToDefaultRunTypeOrNull() ?? PipelineRunType.Implementation,
                    before.IssueIdentifier, before.IssueProviderConfigId, request?.RepoProviderConfigId,
                    before.AssignedAgentId ?? before.K8sJobName,
                    restoreQueueLabel),
                ct);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Ending the run of work item {WorkItemId} after its requeue failed", before.Id);
        }
    }

    /// <summary>
    /// Creates the new Pending item with the ended item's retry count, priority and enqueue time, held for the paused
    /// credential. Retried on a transient failure; an item that already exists for the issue is logged, not an error.
    /// Refused when its repository or a connection went to another project meanwhile.
    /// </summary>
    private async Task<(Guid NewId, bool Refused)> QueueAgainAsync(
        Infrastructure.Persistence.Entities.WorkItemEntity before, JobDistributionRequest request,
        AgentCredentialPause? intended, DateTimeOffset now, CancellationToken ct)
    {
        const int attempts = 3;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                var holdText = await RequeueHoldTextAsync(before, intended, ct);
                var (outcome, created) = await store.CreateAsync(
                    request with { RunId = Guid.NewGuid().ToString() },
                    ct,
                    new WorkItemCreateOptions(
                        before.RetryCount,
                        before.PriorityWeight,
                        before.OriginalEnqueuedAt ?? before.CreatedAt,
                        holdText is null ? null : HoldReasons.CredentialPaused,
                        holdText,
                        before.Credential,
                        now)
                    {
                        FallbackCredential = before.FallbackCredential,
                    });
                if (outcome == WorkItemCreateOutcome.Created)
                    return (created, false);
                if (outcome == WorkItemCreateOutcome.Refused)
                {
                    _log.Warning("Work item {WorkItemId} was not queued again and its queue label not restored: {RefusalText}",
                        before.Id, JobConnectionCheck.RefusalText);
                    return (Guid.Empty, true);
                }
                _log.Warning("Work item {WorkItemId} was not queued again: {CreateOutcome} (another work item for the issue exists)",
                    before.Id, outcome);
                return (Guid.Empty, false);
            }
            catch (Exception ex) when (attempt < attempts)
            {
                _log.Warning(ex, "Queueing work item {WorkItemId} again failed (attempt {Attempt} of {Attempts}); retrying",
                    before.Id, attempt, attempts);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), time, ct);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Work item {WorkItemId} was ended but could not be queued again", before.Id);
                return (Guid.Empty, false);
            }
        }
        return (Guid.Empty, false); // not reached: the last attempt returns from its catch
    }

    /// <summary>
    /// Spec 061 S10: the hold the new item starts with: the active pauses plus the one this failure meant to store
    /// (kept when the pause write failed), through <see cref="CredentialHoldTexts"/>. When the active pauses cannot
    /// be read (LoadAllAsync expires stale pauses under the pause lock, which can time out), only the failure's own pause
    /// counts, so reading them never loses the requeue.
    /// </summary>
    private async Task<string?> RequeueHoldTextAsync(
        Infrastructure.Persistence.Entities.WorkItemEntity before, AgentCredentialPause? intended, CancellationToken ct)
    {
        var active = new Dictionary<string, AgentCredentialPause>(StringComparer.Ordinal);
        try
        {
            foreach (var pause in await pauses.LoadAllAsync(ct))
                active[pause.Credential] = pause;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Active credential pauses cannot be read for work item {WorkItemId}; holding by the failure's own pause", before.Id);
        }

        if (intended is not null)
            active.TryAdd(intended.Credential, intended);
        return CredentialHoldTexts.For(before.Credential, before.FallbackCredential, active);
    }
}
