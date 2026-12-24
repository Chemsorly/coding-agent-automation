using System.ComponentModel;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.Ui;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace CodingAgent.Api.Mcp;

/// <summary>The queue tool of the MCP server, on the handlers behind <c>/api/ui/work-items</c>.</summary>
[McpServerToolType]
internal sealed class QueueTools(
    IUserAccess access, IProjectStore projects, IPipelineConfigStore config, IOrchestratorRunService runService,
    IDbContextFactory<PipelineDbContext> dbFactory, PendingHoldSources holds)
{
    internal const int MaxWaiting = 50;

    [McpServerTool(Name = "get_queue", Title = "Get the queue", ReadOnly = true, OpenWorld = false)]
    [Description("What is running now and what waits, in the order it will start, with the reason an item waits.")]
    public async Task<McpQueue> GetQueueAsync(
        [Description(McpProjects.ArgumentDescription)] string? project = null,
        CancellationToken ct = default)
    {
        var projectId = await McpProjects.ResolveAsync(project, access, projects, ct);
        var active = (await UiRunEndpoints.GetActiveWorkItems(access, dbFactory, runService, ct, projectId: projectId))
            .Read<IReadOnlyList<ActiveWorkItemDto>>();
        var waiting = (await UiRunEndpoints.GetPendingWorkItems(access, dbFactory, config, holds, ct, MaxWaiting + 1, projectId))
            .Read<IReadOnlyList<PendingWorkItemDto>>();
        return new McpQueue(
            [.. active.OrderBy(i => i.DispatchedAt).Select(McpActiveItem.From)],
            [.. waiting.Take(MaxWaiting).Select(McpWaitingItem.From)],
            waiting.Count > MaxWaiting);
    }
}
