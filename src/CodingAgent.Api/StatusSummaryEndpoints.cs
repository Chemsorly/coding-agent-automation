using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace CodingAgent.Api;

/// <summary>
/// Read-only status summary endpoint for external dashboards.
/// Returns aggregate counts of work items by state and 24-hour outcome window.
/// Protected by <see cref="ApiAuthPolicies.StatusReader"/> — requires the <c>X-Status-Key</c> header.
/// Mapped only when <c>STATUS_API_KEY</c> is configured.
/// </summary>
internal static class StatusSummaryEndpoints
{
    /// <summary>Maps the status summary endpoint onto the application endpoint route builder.</summary>
    public static void MapStatusSummaryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/status/summary", GetSummary)
            .RequireAuthorization(ApiAuthPolicies.StatusReader);
    }

    /// <summary>
    /// GET /api/status/summary
    /// Returns aggregate counts: queued, in-flight, succeeded last 24 h, failed last 24 h.
    /// </summary>
    internal static async Task<IResult> GetSummary(
        IDbContextFactory<PipelineDbContext> dbFactory,
        TimeProvider timeProvider,
        HttpContext ctx,
        CancellationToken ct)
    {
        ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";

        var now = timeProvider.GetUtcNow();
        var since24h = now.AddHours(-24);

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var queued = await db.WorkItems
            .AsNoTracking()
            .CountAsync(w => w.Status == WorkItemStatus.Pending, ct);

        var inFlight = await db.WorkItems
            .AsNoTracking()
            .CountAsync(w => w.Status == WorkItemStatus.Dispatched || w.Status == WorkItemStatus.Running, ct);

        var succeededLast24h = await db.WorkItems
            .AsNoTracking()
            .CountAsync(w => w.Status == WorkItemStatus.Succeeded && w.CompletedAt >= since24h, ct);

        var failedLast24h = await db.WorkItems
            .AsNoTracking()
            .CountAsync(w => w.Status == WorkItemStatus.Failed && w.CompletedAt >= since24h, ct);

        return TypedResults.Ok(new StatusSummaryDto(queued, inFlight, succeededLast24h, failedLast24h));
    }

    /// <summary>Response shape for GET /api/status/summary.</summary>
    internal sealed record StatusSummaryDto(
        long Queued,
        long InFlight,
        long SucceededLast24h,
        long FailedLast24h);
}
