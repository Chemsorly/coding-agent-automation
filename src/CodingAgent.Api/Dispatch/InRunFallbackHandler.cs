using System.Diagnostics;
using System.Text.Json;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api.Dispatch;

/// <summary>
/// Spec 061 DD12: handles an agent's report that it switched a running item to its same-image fallback after a
/// refused call. The item and its route move to the fallback, the refused credential is paused, and the run goes on.
/// </summary>
internal sealed class InRunFallbackHandler(
    IDbContextFactory<PipelineDbContext> dbFactory,
    CredentialPauseStore pauses,
    IAgentProfileStore profiles,
    IOrchestratorRunService runs,
    TimeProvider time,
    Serilog.ILogger logger) : IInRunFallbackHandler
{
    private readonly Serilog.ILogger _log = logger.ForContext<InRunFallbackHandler>();

    public async Task<bool> SwitchAsync(Guid workItemId, string reporter, CredentialFallbackReport report, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(reporter);
        ArgumentNullException.ThrowIfNull(report);
        if (report.Failure is null)
        {
            LogIgnored(workItemId, reporter, "the report has no failure");
            return false;
        }

        var now = time.GetUtcNow();
        var all = await profiles.LoadAgentProfilesAsync(ct);
        var reason = report.Failure.Category == AgentProviderFailure.AuthFailed
            ? CredentialPauseReasons.AuthFailed
            : CredentialPauseReasons.QuotaExhausted;
        var step = PipelineTelemetry.NormalizeRunPhase(report.Step);

        var moved = await MoveItemAsync(workItemId, reporter, new SwitchInput(report, all, reason, step, now), ct);
        if (moved is null)
            return false;

        await PauseCredentialAsync(workItemId, moved.From, report, reason, now, ct);
        UpdateLiveRun(workItemId, moved);

        PipelineTelemetry.RecordRouteFallback(moved.TaskType, PipelineTelemetry.RouteFallbackStages.InRun, reason,
            moved.From ?? "unknown", moved.To ?? "unknown");
        PipelineTelemetry.SetRouteFallbackAttributes(Activity.Current, reason);
        if (moved.To is not null)
            Activity.Current?.SetTag(PipelineTelemetry.CredentialAttributes.Credential, moved.To);

        _log.ForContext("FallbackStage", PipelineTelemetry.RouteFallbackStages.InRun).Information(
            "Work item {WorkItemId} switched from {FallbackFrom} to {FallbackTo} at {Step}: {FallbackReason}",
            workItemId, moved.From, moved.To, step, reason);
        return true;
    }

    /// <summary>Moves the item and its route; retries a lost optimistic-concurrency race up to three times.</summary>
    private async Task<SwitchedItem?> MoveItemAsync(
        Guid workItemId, string reporter, SwitchInput input, CancellationToken ct)
    {
        const int attempts = 3;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var (moved, retry) = await TryMoveOnceAsync(workItemId, reporter, input, ct);
            if (!retry)
                return moved;
        }

        _log.Warning("Work item {WorkItemId}: the in-run fallback could not be stored after 3 attempts", workItemId);
        return null;
    }

    /// <summary>One attempt at moving the item; returns retry when another writer won the concurrency check.</summary>
    private async Task<(SwitchedItem? Moved, bool Retry)> TryMoveOnceAsync(
        Guid workItemId, string reporter, SwitchInput input, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.WorkItems.FirstOrDefaultAsync(w => w.Id == workItemId, ct);
        if (item is null)
        {
            LogIgnored(workItemId, reporter, "it does not exist");
            return (null, false);
        }

        if (!WorkItemPayload.TryDeserialize(item.Payload, out var request))
        {
            LogIgnored(workItemId, reporter, "its payload cannot be read");
            return (null, false);
        }

        if (IgnoreReason(item, reporter, request) is { } ignored)
        {
            LogIgnored(workItemId, reporter, ignored);
            return (null, false);
        }

        if (request is null || request.Route is not { InRunFallback: { } fallback } route)
        {
            LogIgnored(workItemId, reporter, "its payload has no route or in-run fallback");
            return (null, false);
        }

        var mainProfile = input.Profiles.FirstOrDefault(p => string.Equals(p.Id, route.ProfileId, StringComparison.Ordinal));
        var from = PausedCredential(route, mainProfile, input.Report.Failure.Model, item.Credential);
        var fallbackProfile = input.Profiles.FirstOrDefault(p => string.Equals(p.Id, fallback.ProfileId, StringComparison.Ordinal));
        string? to = null;
        if (fallbackProfile is null)
            _log.Warning("The fallback profile of work item {WorkItemId} is gone; its credential is kept", workItemId);
        else
            // The fallback's credential stored at dispatch; the profile's settings may have changed since.
            to = item.FallbackCredential ?? AgentCredentials.ForSnapshot(fallback, fallbackProfile).FirstOrDefault();

        var switched = fallback with
        {
            IsFallback = true,
            FallbackReason = input.Reason,
            FallbackFrom = from,
            InRunFallback = null,
            SwitchedAtStep = input.Step,
            SwitchedAt = input.Now,
        };
        item.Payload = JsonSerializer.Serialize(
            WorkItemEntityBuilder.BuildMinimalPayload(request with { Route = switched, ResolvedProfileId = fallback.ProfileId }),
            PipelineJsonOptions.Default);

        if (to is not null)
        {
            item.Credential = to;
            item.FallbackCredential = from;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (null, true);
        }

        return (new SwitchedItem(item.TaskType, from, to, switched), false);
    }

    /// <summary>Returns why a report must be ignored, or null when the item may switch.</summary>
    private static string? IgnoreReason(WorkItemEntity item, string reporter, JobDistributionRequest? request)
    {
        if (item.Status is not (WorkItemStatus.Dispatched or WorkItemStatus.Running))
            return "it is not Dispatched or Running";
        if (!string.Equals(item.K8sJobName, reporter, StringComparison.Ordinal)
            && !string.Equals(item.AssignedAgentId, reporter, StringComparison.Ordinal))
            return "another agent owns it";
        if (request is null)
            return "its payload cannot be read";
        if (request.Route is null)
            return "its payload has no route";
        if (request.Route.IsFallback)
            return "it already switched to its fallback";
        if (request.Route.InRunFallback is null)
            return "its route has no in-run fallback";
        return null;
    }

    /// <summary>
    /// The credential of the call that was refused: for an item on OpenCode the model's credential when that is one of
    /// the route's credentials; otherwise the item's credential.
    /// </summary>
    private static string? PausedCredential(
        AgentRouteSnapshot route, AgentProfile? mainProfile, string? model, string? itemCredential)
    {
        // Only an OpenCode credential depends on the model; the profile's settings may have changed since the dispatch.
        if (!AgentCredentials.IsOpencode(itemCredential) || mainProfile is null || string.IsNullOrWhiteSpace(model))
            return itemCredential;

        var derived = AgentCredentials.For(route.Tool, mainProfile.Settings, model);
        if (derived is null)
            return itemCredential;

        return AgentCredentials.ForSnapshot(route, mainProfile).Contains(derived, StringComparer.Ordinal)
            ? derived
            : itemCredential;
    }

    /// <summary>Pauses the refused credential; a failure is logged and the switch still succeeds.</summary>
    private async Task PauseCredentialAsync(
        Guid workItemId, string? credential, CredentialFallbackReport report, string reason, DateTimeOffset now,
        CancellationToken ct)
    {
        if (credential is null)
            return;

        try
        {
            await pauses.PauseAsync(new AgentCredentialPause(
                credential,
                reason,
                CredentialPauseSources.Auto,
                now,
                report.Failure.ResetsAt,
                CredentialPauseStore.CleanDetail(report.Failure.Detail),
                WorkItemId: workItemId,
                RunId: workItemId.ToString()), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "Pausing credential {Credential} for work item {WorkItemId} after its in-run fallback switch failed",
                credential, workItemId);
        }
    }

    /// <summary>Updates the live run best effort; the run itself never ends here.</summary>
    private void UpdateLiveRun(Guid workItemId, SwitchedItem moved)
    {
        try
        {
            if (runs.GetRun(new RunId(workItemId.ToString())) is { } run)
            {
                PipelineRunFactory.ApplyRoute(run, moved.Route);
                runs.ReplaceRun(run);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Updating the live run of work item {WorkItemId} after its in-run fallback switch failed", workItemId);
        }
    }

    private void LogIgnored(Guid workItemId, string reporter, string reason) =>
        _log.Debug("In-run fallback report for work item {WorkItemId} from {Reporter} ignored: {Reason}",
            workItemId, LogSanitizer.SanitizeForLog(reporter), reason);

    private sealed record SwitchInput(
        CredentialFallbackReport Report,
        IReadOnlyList<AgentProfile> Profiles,
        string Reason,
        string Step,
        DateTimeOffset Now);

    private sealed record SwitchedItem(
        WorkItemTaskType TaskType,
        string? From,
        string? To,
        AgentRouteSnapshot Route);
}
