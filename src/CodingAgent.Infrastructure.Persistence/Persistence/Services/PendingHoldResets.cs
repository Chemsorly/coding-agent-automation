using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.Persistence.Services;

/// <summary>
/// Spec 056 DD7, DD10: clears holds an operator ended, so the items regain their place in the dispatch order (operator
/// holds are fetched last). A resume clears its credential's <c>credential_paused</c> holds; saving a routing table
/// clears every operator hold. Both act on Pending items only.
/// </summary>
public static class PendingHoldResets
{
    /// <summary>How often <see cref="ResetJobTemplatesAsync"/> tries to save when another writer changes an item.</summary>
    private const int ResetAttempts = 3;

    /// <summary>
    /// Clears the <c>credential_paused</c> holds of items whose credential or fallback credential is
    /// <paramref name="credential"/>; returns how many.
    /// </summary>
    public static Task<int> ClearCredentialHoldsAsync(PipelineDbContext db, string credential, CancellationToken ct) =>
        ClearAsync(db, q => q.Where(w => w.HoldReason == HoldReasons.CredentialPaused
            && (w.Credential == credential || w.FallbackCredential == credential)), ct);

    /// <summary>
    /// Clears every operator hold (<see cref="HoldReasons.OperatorHolds"/>) except the <c>credential_paused</c> holds of
    /// <paramref name="pausedCredentials"/> (still paused: clearing them would put their items back in front of work that
    /// can run, req 3.5); returns how many. An item whose fallback credential is available loses its hold (spec 061 S10).
    /// </summary>
    public static Task<int> ClearOperatorHoldsAsync(
        PipelineDbContext db, CancellationToken ct, IReadOnlyCollection<string>? pausedCredentials = null)
    {
        var reasons = HoldReasons.OperatorHolds.ToList();
        var keep = (pausedCredentials ?? []).ToList();
        return ClearAsync(db, q => q.Where(w => w.HoldReason != null && reasons.Contains(w.HoldReason)
            && !(w.HoldReason == HoldReasons.CredentialPaused && w.Credential != null && keep.Contains(w.Credential)
                && (w.FallbackCredential == null || keep.Contains(w.FallbackCredential)))), ct);
    }

    /// <summary>
    /// Spec 056 req 3.5(a): holds every Pending item that now waits by CredentialHoldRule: its credential is
    /// <paramref name="credential"/> and it has no fallback or a paused one, or its fallback is
    /// <paramref name="credential"/> and its credential is paused too. <paramref name="pausedCredentials"/> are the other
    /// credentials paused now. Uses <c>credential_paused</c> and <paramref name="text"/>, at once, so all of them sort
    /// behind other work from the next cycle on instead of one per cycle. Items held for another operator hold keep it;
    /// an item already held with the same text is not written. Returns how many changed.
    /// </summary>
    public static async Task<int> HoldCredentialAsync(
        PipelineDbContext db, string credential, string text, DateTimeOffset now,
        IReadOnlyCollection<string> pausedCredentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(pausedCredentials);
        var paused = pausedCredentials.Append(credential).Distinct(StringComparer.Ordinal).ToList();
        var cut = HoldTexts.Cut(text);
        var others = HoldReasons.OperatorHolds.Where(r => r != HoldReasons.CredentialPaused).ToList();
        var items = await db.WorkItems
            .Where(w => w.Status == WorkItemStatus.Pending
                && ((w.Credential == credential && (w.FallbackCredential == null || paused.Contains(w.FallbackCredential)))
                    || (w.FallbackCredential == credential && w.Credential != null && paused.Contains(w.Credential))))
            .Where(w => w.HoldReason == null || !others.Contains(w.HoldReason))
            .Where(w => w.HoldReason != HoldReasons.CredentialPaused || w.HoldText != cut)
            .ToListAsync(ct);
        foreach (var item in items)
        {
            if (item.HoldReason != HoldReasons.CredentialPaused || item.HeldAt is null)
                item.HeldAt = now;
            item.HoldReason = HoldReasons.CredentialPaused;
            item.HoldText = cut;
        }
        if (items.Count > 0)
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // An item was dispatched meanwhile; the next dispatch attempt holds the rest.
                return 0;
            }
        }
        return items.Count;
    }

    /// <summary>
    /// Empties the stored job template (<c>AgentSelector</c>) of Pending items whose route may have changed; returns how
    /// many. The Scheduler's loop skips an item while its stored job template is at its limit, so an outdated one would
    /// keep the item waiting for a template it no longer needs. An item without one is always tried, whatever its stored
    /// credential, and the dispatch stores the right one. The stored credentials stay: queries in this class find held
    /// items by them. With <paramref name="onlyWithFallback"/> only items with a fallback credential: a pause or its end
    /// moves no other item. An item whose Job is being created (it has a <c>K8sJobName</c>) is left alone. Throws
    /// <see cref="DbUpdateConcurrencyException"/> when other writers win every attempt.
    /// </summary>
    public static async Task<int> ResetJobTemplatesAsync(PipelineDbContext db, bool onlyWithFallback, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        for (var attempt = 1; ; attempt++)
        {
            // Also drops the changes that an earlier failed save left on this context.
            db.ChangeTracker.Clear();
            var items = await db.WorkItems
                .Where(w => w.Status == WorkItemStatus.Pending && w.AgentSelector != "" && w.K8sJobName == null)
                .Where(w => !onlyWithFallback || w.FallbackCredential != null)
                .ToListAsync(ct);
            foreach (var item in items)
                item.AgentSelector = "";
            try
            {
                await db.SaveChangesAsync(ct);
                return items.Count;
            }
            catch (DbUpdateConcurrencyException) when (attempt < ResetAttempts)
            {
                // One save covers all items, so a dispatch of one of them undoes it for all: read them again.
            }
        }
    }

    private static async Task<int> ClearAsync(
        PipelineDbContext db,
        Func<IQueryable<Entities.WorkItemEntity>, IQueryable<Entities.WorkItemEntity>> filter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        // A tracked update rather than ExecuteUpdate: the API tests run on EF InMemory, which has no bulk update.
        var held = await filter(db.WorkItems.Where(w => w.Status == WorkItemStatus.Pending)).ToListAsync(ct);
        foreach (var item in held)
        {
            item.HoldReason = null;
            item.HoldText = null;
            item.HeldAt = null;
        }
        if (held.Count > 0)
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // An item was dispatched or held again meanwhile; its new state stands.
            }
        }
        return held.Count;
    }
}

/// <summary>Spec 056 DD10: the first key of the dispatch order.</summary>
public static class WorkItemHoldOrdering
{
    /// <summary>
    /// Orders items held for an operator hold (<see cref="HoldReasons.OperatorHolds"/>: a paused credential or a route
    /// that cannot run) after every other item, so they never fill the dispatch window. The null check is needed: in
    /// Postgres <c>x = ANY(@p)</c> is NULL for a NULL <c>x</c>, and NULLs sort last, so a bare <c>Contains</c> would put
    /// every unheld item last.
    /// </summary>
    public static IOrderedQueryable<Entities.WorkItemEntity> OrderByOperatorHoldsLast(this IQueryable<Entities.WorkItemEntity> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var operatorHolds = HoldReasons.OperatorHolds.ToList();
        return source.OrderBy(w => w.HoldReason != null && operatorHolds.Contains(w.HoldReason));
    }
}
