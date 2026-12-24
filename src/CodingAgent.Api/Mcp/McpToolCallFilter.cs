using System.Diagnostics;
using CodingAgent.Api.Ui;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline.Telemetry;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;

namespace CodingAgent.Api.Mcp;

/// <summary>
/// Runs around every tool call: counts and logs it with the caller, and turns a refusal into an answer the caller's model can
/// read. Without that the SDK logs each refusal as an error with a stack trace. Arguments are not logged.
/// </summary>
internal static class McpToolCallFilter
{
    /// <summary>
    /// The one answer for a run or project that does not exist and for one the caller may not see, so an answer never tells
    /// them apart.
    /// </summary>
    internal const string NotFound = "Not found, or you have no access to it.";

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Create(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, ct) =>
    {
        // Only a registered name becomes a tag: the client chooses the name it sends.
        var tool = (context.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name ?? "unknown";
        Activity.Current?.SetTag("mcp.tool.name", tool);
        var outcome = McpToolOutcomes.Error;
        try
        {
            var result = await AnswerAsync(next, context, ct);
            outcome = result.IsError is true ? McpToolOutcomes.Refused : McpToolOutcomes.Ok;
            return result;
        }
        catch (McpProtocolException)
        {
            // The SDK's answer to a tool name that does not exist.
            outcome = McpToolOutcomes.Refused;
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = McpToolOutcomes.Cancelled;
            throw;
        }
        finally
        {
            PipelineTelemetry.RecordMcpToolCall(tool, outcome);
            // The opaque subject, not the username, which can be an email address.
            var subject = context.Services?.GetService<IUserAccess>()?.Subject;
            Log.Information("MCP tool {McpTool} called by subject {Subject}: {McpOutcome}",
                tool, LogSanitizer.SanitizeForLog(subject ?? "unknown"), outcome);
        }
    };

    private static async Task<CallToolResult> AnswerAsync(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next, RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        try
        {
            if (context.MatchedPrimitive is McpServerTool tool)
                McpArguments.DemandTypes(tool.ProtocolTool.InputSchema, context.Params?.Arguments);
            return await next(context, ct);
        }
        catch (UiAccessDeniedException)
        {
            return Refusal(NotFound);
        }
        catch (McpException ex) when (ex is not McpProtocolException)
        {
            return Refusal(ex.Message);
        }
    }

    private static CallToolResult Refusal(string reason) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = reason }] };
}
