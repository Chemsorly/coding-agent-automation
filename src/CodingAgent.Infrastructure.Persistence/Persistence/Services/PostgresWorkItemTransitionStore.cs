using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.Persistence.Services;

/// <summary>
/// Postgres-backed implementation of <see cref="IWorkItemTransitionStore"/> — the direct WorkItem
/// database operations the SignalR agent hub facade needs. Extracted from
/// <c>AgentHubFacade</c> in Spec 048 Phase 2 so the Hub library no longer references
/// <c>Infrastructure.Persistence</c>; wired only in the API host (the sole database owner).
/// Retry-count / re-queue delegate to <see cref="WorkItemTransitionService"/> (which owns the
/// concurrency-safe transition primitives); the metadata reads and the throttled progress write
/// carry the exact logic that previously lived in the facade.
/// </summary>
public sealed class PostgresWorkItemTransitionStore : IWorkItemTransitionStore
{
    /// <summary>
    /// Throttle interval for LastProgressAt DB writes. Only writes when the existing
    /// DB value is null or older than this threshold.
    /// </summary>
    private static readonly TimeSpan ProgressWriteThrottle = TimeSpan.FromMinutes(5);

    /// <summary>Attempts of <see cref="RecordBranchNameAsync"/> when another write changed the row first.</summary>
    private const int BranchWriteAttempts = 3;

    private readonly IDbContextFactory<PipelineDbContext> _dbFactory;
    private readonly WorkItemTransitionService _transitionService;

    public PostgresWorkItemTransitionStore(
        IDbContextFactory<PipelineDbContext> dbFactory,
        WorkItemTransitionService transitionService)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(transitionService);
        _dbFactory = dbFactory;
        _transitionService = transitionService;
    }

    /// <inheritdoc />
    public Task<int> GetRetryCountAsync(Guid workItemId, CancellationToken ct)
        => _transitionService.GetRetryCountAsync(workItemId, ct);

    /// <inheritdoc />
    public Task RequeueAsync(Guid workItemId, CancellationToken ct)
        => _transitionService.RequeueAsync(workItemId, ct);

    /// <inheritdoc />
    public async Task<(string? RepoProviderConfigId, string? BrainProviderConfigId)?> GetWorkItemProviderConfigIdsAsync(
        Guid workItemId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var payload = await db.WorkItems
            .AsNoTracking()
            .Where(w => w.Id == workItemId)
            .Select(w => w.Payload)
            .FirstOrDefaultAsync(ct);

        if (payload is null) return null;

        var ids = ReadPayloadProviderConfigIds(payload);
        return (ids.Repo, ids.Brain);
    }

    /// <inheritdoc />
    public async Task<CodingAgent.Pipeline.Models.WorkItemRunRecord?> GetWorkItemRunRecordAsync(
        Guid workItemId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.WorkItems
            .AsNoTracking()
            .Where(w => w.Id == workItemId)
            .Select(w => new
            {
                w.TaskType,
                w.K8sJobName,
                w.AssignedAgentId,
                w.IssueIdentifier,
                w.IssueProviderConfigId,
                w.ProjectId,
                w.Payload
            })
            .FirstOrDefaultAsync(ct);

        if (row is null)
            return null;

        var ids = row.Payload is null ? default : ReadPayloadProviderConfigIds(row.Payload);
        return new CodingAgent.Pipeline.Models.WorkItemRunRecord
        {
            TaskType = row.TaskType,
            K8sJobName = row.K8sJobName,
            AssignedAgentId = row.AssignedAgentId,
            IssueIdentifier = row.IssueIdentifier,
            IssueProviderConfigId = row.IssueProviderConfigId,
            RepoProviderConfigId = ids.Repo,
            BrainProviderConfigId = ids.Brain,
            PipelineProviderConfigId = ids.Pipeline,
            ProjectId = row.ProjectId,
            Route = ids.Route,
            ConsolidationRunType = ids.ConsolidationRunType,
            ConsolidationTemplateId = ids.ConsolidationTemplateId,
            AcceptedAt = ids.AcceptedAt,
        };
    }

    /// <summary>
    /// Reads the provider config IDs and the pinned route (spec 053) the dispatch request stored in a WorkItem's JSON
    /// payload. The route is null for work items created before spec 053.
    /// </summary>
    private static (string? Repo, string? Brain, string? Pipeline, CodingAgent.Pipeline.Models.AgentRouteSnapshot? Route, CodingAgent.Pipeline.Models.ConsolidationRunType? ConsolidationRunType, string? ConsolidationTemplateId, DateTimeOffset? AcceptedAt) ReadPayloadProviderConfigIds(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var route = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("route", out var routeElement)
            && routeElement.ValueKind == JsonValueKind.Object
                ? routeElement.Deserialize<CodingAgent.Pipeline.Models.AgentRouteSnapshot>(CodingAgent.Pipeline.PipelineJsonOptions.Lenient)
                : null;
        return (ReadString(root, "repoProviderConfigId"),
                ReadString(root, "brainProviderConfigId"),
                ReadString(root, "pipelineProviderConfigId"),
                route,
                ReadConsolidationRunType(root),
                ReadString(root, "consolidationTemplateId"),
                DateTimeOffset.TryParse(ReadString(root, "acceptedAt"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var acceptedAt) ? acceptedAt : null);

        static string? ReadString(JsonElement root, string name) =>
            root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;

        static CodingAgent.Pipeline.Models.ConsolidationRunType? ReadConsolidationRunType(JsonElement root) =>
            root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("consolidationRunType", out var prop)
            && prop.ValueKind == JsonValueKind.String
            && Enum.TryParse<CodingAgent.Pipeline.Models.ConsolidationRunType>(prop.GetString(), ignoreCase: false, out var type)
                ? type
                : null;
    }

    /// <inheritdoc />
    public async Task<(string IssueIdentifier, string IssueProviderConfigId)?> GetWorkItemIssueMetadataAsync(
        Guid workItemId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var result = await db.WorkItems
            .AsNoTracking()
            .Where(w => w.Id == workItemId)
            .Select(w => new { w.IssueIdentifier, w.IssueProviderConfigId })
            .FirstOrDefaultAsync(ct);

        if (result is null || string.IsNullOrEmpty(result.IssueIdentifier))
            return null;

        return (result.IssueIdentifier, result.IssueProviderConfigId);
    }

    /// <inheritdoc />
    public async Task TouchLastProgressAsync(Guid workItemId, DateTimeOffset timestamp, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var item = await db.WorkItems.FindAsync([workItemId], ct);

        if (item is null)
            return;

        // Throttle: skip write if DB value is recent enough (uses wall clock, not agent timestamp,
        // to avoid clock-skew issues where a behind-clock agent could permanently suppress writes)
        if (item.LastProgressAt.HasValue &&
            (DateTimeOffset.UtcNow - item.LastProgressAt.Value) < ProgressWriteThrottle)
            return;

        item.LastProgressAt = timestamp;
        await db.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task RecordBranchNameAsync(Guid workItemId, string branchName, CancellationToken ct)
    {
        // The progress write of the same step change runs at the same time and changes the row's version. The loser reads the
        // row again; a new context is needed, because the old one still tracks the outdated row.
        var attempt = 1;
        while (true)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var item = await db.WorkItems.FindAsync([workItemId], ct);

            if (item is null || item.BranchName == branchName)
                return;

            item.BranchName = branchName;
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < BranchWriteAttempts)
            {
                // Another write came first: read again.
                attempt++;
            }
        }
    }
}
