using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// JSON serialization options for OpenCode v2 API payloads.
/// Uses camelCase naming to match the OpenCode REST API convention; IDs use the API's
/// <c>sessionID</c>/<c>providerID</c> spelling through <see cref="JsonPropertyNameAttribute"/>.
/// </summary>
internal static class OpenCodeJson
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>The <c>{"data": ...}</c> envelope every OpenCode v2 response wraps its result in.</summary>
public sealed record OpenCodeData<T>
{
    public T? Data { get; init; }
}

/// <summary>A location: the directory a session or a location-scoped request runs in.</summary>
public sealed record OpenCodeLocation
{
    public required string Directory { get; init; }
}

/// <summary>Request body for <c>POST /api/session</c>.</summary>
public sealed record CreateSessionRequest
{
    public string? Title { get; init; }

    /// <summary>The workspace the session works in; OpenCode uses it as the project root.</summary>
    public OpenCodeLocation? Location { get; init; }

    /// <summary>The model to run; null uses the server's configured default.</summary>
    public OpenCodeModelRef? Model { get; init; }
}

/// <summary>Request body for <c>POST /api/session/:id/model</c>.</summary>
public sealed record SwitchModelRequest
{
    public required OpenCodeModelRef Model { get; init; }
}

/// <summary>
/// A model as OpenCode v2 takes it: <c>{"providerID": "...", "id": "...", "variant": "..."}</c>. The variant is
/// OpenCode's effort (e.g. <c>high</c>); v2 has no separate variant field on the prompt.
/// </summary>
public sealed record OpenCodeModelRef
{
    [JsonPropertyName("providerID")] public required string ProviderId { get; init; }
    public required string Id { get; init; }

    /// <summary>The model's variant; null, left out of the body, uses the model's default.</summary>
    public string? Variant { get; init; }

    /// <summary>
    /// Parses the configured <c>provider/model</c> value; null for a blank, <c>auto</c> or
    /// provider-less value, which leaves the choice to the server's configuration.
    /// </summary>
    public static OpenCodeModelRef? Parse(string? model, string? variant = null)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        var slash = model.IndexOf('/');
        return slash > 0 && slash < model.Length - 1
            ? new OpenCodeModelRef { ProviderId = model[..slash].Trim(), Id = model[(slash + 1)..].Trim(), Variant = variant }
            : null;
    }

    /// <summary>The variant to send for a route effort: null for a blank value or <c>auto</c>.</summary>
    public static string? VariantOf(string? effort) =>
        string.IsNullOrWhiteSpace(effort) || effort.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : effort.Trim();
}

/// <summary>Request body for <c>POST /api/session/:id/prompt</c>.</summary>
public sealed record PromptRequest
{
    public required string Text { get; init; }

    /// <summary>Attached files (images) as <c>data:</c> URLs; null sends none.</summary>
    public IReadOnlyList<PromptFile>? Files { get; init; }
}

/// <summary>A prompt attachment: a <c>data:</c> URL (or <c>file:</c> URL on the server) of up to 20 MB.</summary>
public sealed record PromptFile
{
    public required string Uri { get; init; }
    public string? Name { get; init; }
}

/// <summary>Request body for <c>POST /api/session/:id/permission/:requestID/reply</c>.</summary>
public sealed record PermissionReply
{
    /// <summary><c>once</c>, <c>always</c> or <c>reject</c>.</summary>
    public required string Decision { get; init; }
}

/// <summary>Response from <c>GET /api/info</c>.</summary>
public sealed record ServerInfoResponse
{
    public string? Version { get; init; }
}

/// <summary>The inbox item <c>POST /api/session/:id/prompt</c> answers with once the prompt is queued.</summary>
public sealed record PromptAccepted
{
    public string? Id { get; init; }
    public OpenCodeTime? Time { get; init; }
}

/// <summary>Timestamps in milliseconds since the Unix epoch.</summary>
public sealed record OpenCodeTime
{
    public long Created { get; init; }
    public long? Completed { get; init; }
}

/// <summary>A session (<c>Session.Info</c>): its usage, the outcome of its last run and its run times.</summary>
public sealed record SessionInfo
{
    public required string Id { get; init; }
    [JsonPropertyName("parentID")] public string? ParentId { get; init; }
    public OpenCodeModelRef? Model { get; init; }

    /// <summary>Cumulative cost in USD of the session's own model calls (not its child sessions').</summary>
    public double Cost { get; init; }

    /// <summary>Cumulative tokens of the session's own model calls (not its child sessions').</summary>
    public SessionTokenUsage? Tokens { get; init; }

    /// <summary><c>succeeded</c>, <c>failed</c> or <c>interrupted</c>: the last finished run; null before one.</summary>
    public string? Outcome { get; init; }

    public SessionTimes? Time { get; init; }
}

/// <summary>A session's run times: <see cref="Busy"/> starts a run, <see cref="Idle"/> ends it.</summary>
public sealed record SessionTimes
{
    public long Created { get; init; }

    /// <summary>Start of the latest run. While it runs, <see cref="Idle"/> still holds the previous run's end.</summary>
    public long? Busy { get; init; }

    /// <summary>End of the latest finished run.</summary>
    public long? Idle { get; init; }
}

/// <summary>Tokens: input (uncached), output, reasoning and prompt-cache reads and writes.</summary>
public sealed record SessionTokenUsage
{
    public long Input { get; init; }
    public long Output { get; init; }
    public long Reasoning { get; init; }
    public SessionCacheUsage? Cache { get; init; }
}

/// <summary>Cache token usage (prompt caching).</summary>
public sealed record SessionCacheUsage
{
    public long Read { get; init; }
    public long Write { get; init; }
}

/// <summary>
/// A message from <c>GET /api/session/:id/message</c>. The provider reads two types: <c>assistant</c> (the reply:
/// <see cref="Content"/>, and <see cref="Error"/> when the model call failed) and <c>idle</c> (the end of a run:
/// <see cref="Outcome"/> and its <see cref="Error"/>).
/// </summary>
public sealed record SessionMessage
{
    public string? Id { get; init; }
    public string? Type { get; init; }
    public OpenCodeTime? Time { get; init; }
    public IReadOnlyList<MessageContent> Content { get; init; } = [];
    public OpenCodeError? Error { get; init; }
    public string? Outcome { get; init; }
}

/// <summary>One content item of an assistant message; the provider reads <c>text</c> items.</summary>
public sealed record MessageContent
{
    public string? Type { get; init; }
    public string? Text { get; init; }
}

/// <summary>
/// An OpenCode v2 error, e.g. <c>{"type": "provider.rate-limit", "message": "...", "status": 429,
/// "response": {"body": "..."}}</c>.
/// </summary>
public sealed record OpenCodeError
{
    public string? Type { get; init; }
    public string? Message { get; init; }
    public int? Status { get; init; }

    /// <summary>The provider's response, when OpenCode passes it on (spec 056 req 5.4).</summary>
    public OpenCodeErrorResponse? Response { get; init; }
}

public sealed record OpenCodeErrorResponse
{
    public string? Body { get; init; }
}

/// <summary>A background job from <c>GET /api/experimental/job</c> or <c>experimental.job.updated</c>.</summary>
public sealed record JobInfo
{
    /// <summary><c>subagent</c>, <c>shell</c>, <c>image</c>, <c>video</c> or <c>codemode</c>.</summary>
    public string? Kind { get; init; }
    public string? Id { get; init; }
    [JsonPropertyName("sessionID")] public string? SessionId { get; init; }

    /// <summary><c>running</c>, <c>completed</c>, <c>error</c> or <c>cancelled</c>.</summary>
    public string? Status { get; init; }
    public string? Title { get; init; }

    /// <summary>The child session a <c>subagent</c> job runs in.</summary>
    [JsonPropertyName("childSessionID")] public string? ChildSessionId { get; init; }
}

/// <summary>One server of <c>GET /api/mcp</c>.</summary>
public sealed record McpServerEntry
{
    public string? Name { get; init; }
    public McpServerState? Status { get; init; }
}

/// <summary>An MCP server's connection: <c>connected</c>, <c>pending</c>, <c>disabled</c>, <c>failed</c> or <c>needs_auth</c>.</summary>
public sealed record McpServerState
{
    public string? Status { get; init; }
    public string? Error { get; init; }
}

/// <summary>A model of <c>GET /api/model/default</c>; only its reference is read.</summary>
public sealed record ModelInfo
{
    public string? Id { get; init; }
    [JsonPropertyName("providerID")] public string? ProviderId { get; init; }
}

/// <summary>An event from <c>GET /api/event</c>: <c>{"id": "...", "type": "...", "data": {...}}</c>.</summary>
public sealed record OpenCodeEvent
{
    public required string Type { get; init; }
    public OpenCodeEventData Data { get; init; } = new();
}

/// <summary>The fields of <see cref="OpenCodeEvent.Data"/> the provider reads; each event type sets some.</summary>
public sealed record OpenCodeEventData
{
    [JsonPropertyName("sessionID")] public string? SessionId { get; init; }

    /// <summary>The parent session of <c>session.created</c> (a subagent's child session).</summary>
    [JsonPropertyName("parentID")] public string? ParentId { get; init; }

    [JsonPropertyName("assistantMessageID")] public string? AssistantMessageId { get; init; }

    /// <summary>Request ID of <c>permission.asked</c>; call ID of <c>session.tool.*</c>.</summary>
    public string? Id { get; init; }

    /// <summary>Tool name of <c>session.tool.input.started</c>.</summary>
    public string? Name { get; init; }

    /// <summary>Text of <c>session.text.ended</c>.</summary>
    public string? Text { get; init; }

    /// <summary>Index of a text item within its assistant message (<c>session.text.*</c>).</summary>
    public int? Ordinal { get; init; }

    /// <summary>Tokens of one model call (<c>session.step.ended</c>).</summary>
    public SessionTokenUsage? Tokens { get; init; }

    /// <summary>Error of <c>session.tool.failed</c>, <c>session.retry.scheduled</c> and <c>session.execution.failed</c>.</summary>
    public OpenCodeError? Error { get; init; }

    /// <summary>Attempt of <c>session.retry.scheduled</c>.</summary>
    public int? Attempt { get; init; }

    /// <summary>Arguments of <c>session.tool.called</c>.</summary>
    public JsonElement? Input { get; init; }

    /// <summary>Metadata of <c>session.tool.success</c>; Code Mode's <c>execute</c> lists its nested calls here.</summary>
    public JsonElement? Metadata { get; init; }

    /// <summary>The question form of <c>form.created</c>.</summary>
    public OpenCodeForm? Form { get; init; }
}

/// <summary>A form (the <c>question</c> tool's question) of <c>form.created</c>.</summary>
public sealed record OpenCodeForm
{
    public string? Id { get; init; }
    [JsonPropertyName("sessionID")] public string? SessionId { get; init; }
}
