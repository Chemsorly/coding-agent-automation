using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Dispatch;

/// <summary>What the Work page's pending query derives hold texts from (spec 056 DD7).</summary>
/// <param name="Capacity">The running agents and their limits.</param>
/// <param name="Pauses">The paused credentials.</param>
/// <param name="QueueLabels">Not a text source: keeps the page in the order the Scheduler fetches.</param>
internal sealed record PendingHoldSources(
    AgentCapacityReader Capacity, CredentialPauseStore Pauses, QueueLabelGuard? QueueLabels = null);

/// <summary>
/// Spec 056 DD7 (S5): the Scheduler's loop never sends some items in a cycle (behind the global limit, a stopped
/// template or a stopped credential), so they get no fresh hold. The Work page derives a text for an item without a
/// stored hold, in this order: its last credential is paused and its fallback, if any, too; the limit for all agents is
/// reached; its last job template is at its limit. The capacity snapshot and the pauses are read once per request,
/// without a lock.
/// </summary>
internal static class PendingHoldTexts
{
    public static async Task<List<PendingWorkItemDto>> DeriveAsync(
        List<PendingWorkItemDto> items, PendingHoldSources sources, CancellationToken ct)
    {
        var pauses = (await sources.Pauses.LoadAllAsync(ct)).ToDictionary(p => p.Credential, StringComparer.Ordinal);
        var page = await sources.Capacity.ReadPageAsync(ct);
        var allBusy = page.CountsAvailable && IsAtLimit(page.All);
        var busyTemplates = page.CountsAvailable
            ? page.Templates.Where(IsAtLimit).Select(r => r.TemplateKey).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : [];

        return items.Select(item =>
        {
            if (item.HoldReason is not null)
                return item;
            var text = CredentialHoldTexts.For(item.Credential, item.FallbackCredential, pauses)
                ?? (allBusy || busyTemplates.Contains(JobTemplateStore.NormalizeLabels(item.AgentSelector ?? "")) ? HoldTexts.AgentsBusy : null);
            return text is null ? item : item with { HoldText = text };
        }).ToList();
    }

    /// <summary>True when the running agents of <paramref name="row"/> reached its limit.</summary>
    private static bool IsAtLimit(UiAgentCapacityRow row) =>
        row.EffectiveLimit is { } limit && row.RunningRuns + row.RunningChats >= limit;
}
