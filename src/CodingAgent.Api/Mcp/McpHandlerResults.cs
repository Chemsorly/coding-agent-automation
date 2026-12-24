using ModelContextProtocol;

namespace CodingAgent.Api.Mcp;

/// <summary>Reads the answer of a <c>/api/ui</c> handler that a tool calls directly.</summary>
internal static class McpHandlerResults
{
    /// <summary>The body of a 200 answer; any other status becomes a refusal the caller can read.</summary>
    public static T Read<T>(this IResult result) where T : class
    {
        var status = (result as IStatusCodeHttpResult)?.StatusCode;
        var value = (result as IValueHttpResult)?.Value;
        return status switch
        {
            StatusCodes.Status200OK when value is T body => body,
            StatusCodes.Status404NotFound => throw new McpException(McpToolCallFilter.NotFound),
            StatusCodes.Status400BadRequest => throw new McpException(value as string ?? "The request is not valid."),
            _ => throw new InvalidOperationException($"Unexpected answer {status} of type {value?.GetType().Name ?? "none"}, expected {typeof(T).Name}."),
        };
    }
}
