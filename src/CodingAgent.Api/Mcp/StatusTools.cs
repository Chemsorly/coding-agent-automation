using System.ComponentModel;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.Loop;
using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace CodingAgent.Api.Mcp;

/// <summary>The status tool of the MCP server, on the handler behind <c>/api/ui/loop/status</c> and the credentials view.</summary>
[McpServerToolType]
internal sealed class StatusTools(
    IUserAccess access, IProjectStore projects, IPipelineConfigStore config, LoopStatusStore loop,
    CredentialPageSources credentials, IDbContextFactory<PipelineDbContext> dbFactory)
{
    [McpServerTool(Name = "get_status", Title = "Get the pipeline status", ReadOnly = true, OpenWorld = false)]
    [Description("Whether the loop that picks up issues is running, which agent credentials are paused and until when, and the projects you can read.")]
    public async Task<McpStatus> GetStatusAsync(CancellationToken ct = default)
    {
        // For a caller without a global role the handler has already cleared the messages, which can name other projects.
        var status = (await UiLoopEndpoints.GetStatus(access, loop, config, projects, ct)).Read<UiLoopStatus>();
        var page = await AgentCredentialViews.ReadPageAsync(credentials, dbFactory, ct);
        return new McpStatus(
            new McpLoop(
                status.IsLoopActive, status.RunRequested, status.IsCircuitBroken,
                string.IsNullOrEmpty(status.StatusMessage) ? null : status.StatusMessage, status.LastPollError, status.ReportedAt),
            [.. page.Credentials.Where(c => c.Paused)
                .Select(c => new McpPausedCredential(c.DisplayName, c.Reason, c.Since, c.Until, c.HeldItems))],
            await McpProjects.ReadableAsync(access, projects, ct));
    }
}
