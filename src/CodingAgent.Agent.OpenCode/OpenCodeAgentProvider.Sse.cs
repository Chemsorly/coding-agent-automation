using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// What one call's event reader has seen, shared with the outcome reader so text the stream
/// already showed is not shown again from the session's messages.
/// </summary>
internal sealed class SseCallState
{
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The call's session; null until it is known.</summary>
    public string? RootSessionId { get; private set; }

    /// <summary>
    /// Sessions the call's session started (subagents), and theirs in turn, from <c>session.created</c> events. Their
    /// events keep the stall clock running; their output, tool calls and usage are not the call's.
    /// </summary>
    public ConcurrentDictionary<string, byte> ChildSessionIds { get; } = new(StringComparer.Ordinal);

    /// <summary>IDs of the call session's assistant messages (one per model call, from <c>session.step.started</c>).</summary>
    public ConcurrentDictionary<string, byte> AssistantMessageIds { get; } = new(StringComparer.Ordinal);

    /// <summary>Text items already emitted, keyed by <see cref="TextItemKey"/>.</summary>
    public ConcurrentDictionary<string, byte> EmittedTextItems { get; } = new(StringComparer.Ordinal);

    /// <summary>Tool name of each call whose input started streaming, by call id, until the call runs.</summary>
    public ConcurrentDictionary<string, string> PendingToolNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Tool name of every tool call that ran, by call id (Code Mode's nested calls as <c>{id}#{n}</c>).</summary>
    public ConcurrentDictionary<string, string> ToolCallNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Error text of every failed tool call, by call id.</summary>
    public ConcurrentDictionary<string, string> ToolCallErrors { get; } = new(StringComparer.Ordinal);

    private long _peakContextTokens;
    private long _startContextTokens;
    private long _endContextTokens;

    /// <summary>The key of one text item of an assistant message: its message and its index among the message's texts.</summary>
    public static string TextItemKey(string messageId, int ordinal) => $"{messageId}#{ordinal}";

    public void SetRoot(string sessionId) => RootSessionId = sessionId;

    /// <summary>True for the call's session and the sessions it started.</summary>
    public bool InTree(string? sessionId) =>
        sessionId is not null && (sessionId == RootSessionId || ChildSessionIds.ContainsKey(sessionId));

    public void MarkConnected() => _connected.TrySetResult();

    /// <summary>Waits until the stream is connected, the reader has stopped, or <paramref name="limit"/> has passed.</summary>
    public async Task WaitConnectedAsync(TimeSpan limit, Task reader, CancellationToken ct)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(limit, delayCts.Token);
        await Task.WhenAny(_connected.Task, reader, delay);
        await delayCts.CancelAsync();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Largest context one model call sent (input + cache read + cache write tokens of a step),
    /// or null when no step reported tokens.
    /// </summary>
    public long? PeakContextTokens => NullIfZero(ref _peakContextTokens);

    /// <summary>Context of the first model call that reported tokens, or null when none did.</summary>
    public long? StartContextTokens => NullIfZero(ref _startContextTokens);

    /// <summary>Context of the latest model call that reported tokens, or null when none did.</summary>
    public long? EndContextTokens => NullIfZero(ref _endContextTokens);

    private static long? NullIfZero(ref long field) => Interlocked.Read(ref field) is > 0 and var value ? value : null;

    /// <summary>Records the context of one model call (a step's tokens); a step without tokens is skipped.</summary>
    public void TrackContext(SessionTokenUsage? tokens)
    {
        if (tokens is null) return;
        var context = tokens.Input + (tokens.Cache?.Read ?? 0) + (tokens.Cache?.Write ?? 0);
        if (context <= 0) return;

        Interlocked.CompareExchange(ref _startContextTokens, context, 0);
        Interlocked.Exchange(ref _endContextTokens, context);
        long current;
        while (context > (current = Interlocked.Read(ref _peakContextTokens)))
        {
            if (Interlocked.CompareExchange(ref _peakContextTokens, context, current) == current)
                return;
        }
    }
}

public sealed partial class OpenCodeAgentProvider
{
    /// <summary>
    /// Tears down the event reader by waiting briefly for late-arriving events,
    /// then cancelling and awaiting the reader task.
    /// </summary>
    private async Task TearDownSseAsync(CancellationTokenSource sseCts, Task sseTask)
    {
        // Allow a brief window for late-arriving events (e.g. a final session.text.ended) to be processed
        // before tearing down the stream. A reader that has already exited (stream closed, connect failed)
        // cannot process any more, so don't wait for it.
        await Task.WhenAny(sseTask, Task.Delay(SseDrainWindow, CancellationToken.None));
        await sseCts.CancelAsync();
        try { await sseTask.ConfigureAwait(false); } catch { /* expected cancellation */ }
        sseCts.Dispose();
    }

    /// <summary>How often a dropped event stream is reopened during one call before the reader gives up.</summary>
    internal const int MaxSseReconnects = 5;

    /// <summary>Wait before reopening a dropped event stream.</summary>
    internal static readonly TimeSpan SseReconnectDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Connects to the event stream (<c>GET /api/event</c>, all of the server's sessions) and processes the events of
    /// the call's session: emits the assistant's completed text items and tool steps, keeps the stall clock running
    /// (subagents included), answers permission requests and cancels questions (no one can answer them). Logs a
    /// warning on an unexpected disconnect and reopens the stream up to `MaxSseReconnects` times once it was open.
    /// </summary>
    internal async Task ConnectAndProcessSseAsync(string sessionId, Action<string>? onOutputLine, CancellationToken ct,
        SseCallState? state = null)
    {
        state ??= new SseCallState();
        if (state.RootSessionId is null)
            state.SetRoot(sessionId);
        using var client = CreateClient();

        var reconnects = 0;
        while (true)
        {
            var opened = await ReadSseOnceAsync(client, sessionId, onOutputLine, state, ct);
            if (!opened)
                return;

            if (ct.IsCancellationRequested || reconnects >= MaxSseReconnects)
                return;

            reconnects++;
            _logger.Information("Reopening the event stream for session {SessionId} (attempt {Attempt}/{Max})",
                sessionId, reconnects, MaxSseReconnects);
            try
            {
                await Task.Delay(SseReconnectDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<bool> ReadSseOnceAsync(HttpClient client, string sessionId, Action<string>? onOutputLine,
        SseCallState state, CancellationToken ct)
    {
        var opened = false;
        try
        {
            // 5-second connection timeout — only applies to establishing the connection
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));

            _logger.Debug("GET /api/event (event stream for session {SessionId})", sessionId);

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/event");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
            response.EnsureSuccessStatusCode();
            opened = true;

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);

            // After connection is established, use the original cancellation token (not the 5s timeout)
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                {
                    if (!ct.IsCancellationRequested)
                        _logger.Warning("Event stream for session {SessionId} closed by the OpenCode server", sessionId);
                    break; // stream closed by server
                }

                if (TryParseSseLine(line) is { } sseEvent)
                    await ProcessSseEventAsync(sseEvent, onOutputLine, state, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on completion or caller cancellation — just return
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Event stream disconnected unexpectedly");
        }

        return opened;
    }

    /// <summary>
    /// Parses a raw SSE stream line into an <see cref="OpenCodeEvent"/>. Returns null if the line
    /// is not a data line (heartbeat comments are not), is empty, or cannot be deserialized.
    /// </summary>
    private static OpenCodeEvent? TryParseSseLine(string line)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal))
            return null;
        var json = line["data:".Length..].Trim();
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<OpenCodeEvent>(json, OpenCodeJson.JsonOptions);
        }
        catch (JsonException)
        {
            return null; // Malformed SSE data line — skip
        }
    }

    /// <summary>
    /// Routes a single event. Permission requests and questions are answered whatever session asks:
    /// a subagent runs in a child session of the call's, and nothing else uses this server.
    /// Everything else is filtered to the call's session tree.
    /// </summary>
    private async Task ProcessSseEventAsync(
        OpenCodeEvent sseEvent,
        Action<string>? onOutputLine,
        SseCallState state,
        CancellationToken ct)
    {
        var data = sseEvent.Data;
        switch (sseEvent.Type)
        {
            case "server.connected":
                state.MarkConnected();
                return;

            case "permission.asked":
                await HandlePermissionAskedAsync(data, ct);
                return;

            case "form.created":
                await HandleFormCreatedAsync(data, ct);
                return;

            case "session.created":
                HandleSessionCreated(data, state);
                break;
        }

        if (!state.InTree(data.SessionId))
            return;

        // Any event of the call's session or its subagents: the agent is working
        LastOutputTime = DateTime.UtcNow;
        if (data.SessionId != state.RootSessionId)
            return;

        HandleRootSessionEvent(sseEvent.Type, data, state, onOutputLine);
    }

    /// <summary>Answers a permission request from any session of the server.</summary>
    private async Task HandlePermissionAskedAsync(OpenCodeEventData data, CancellationToken ct)
    {
        if (data.SessionId is { } permissionSession && data.Id is { } permissionId)
            await ReplyAsync($"/api/session/{permissionSession}/permission/{permissionId}/reply",
                new PermissionReply { Decision = "always" }, permissionId, isDelete: false, ct);
    }

    /// <summary>Cancels a question from any session of the server.</summary>
    private async Task HandleFormCreatedAsync(OpenCodeEventData data, CancellationToken ct)
    {
        if (data.Form is { Id: { } formId, SessionId: { } formSession })
            await ReplyAsync<object?>(
                $"/api/session/{formSession}/form/{formId}?message={Uri.EscapeDataString(QuestionCancelMessage)}",
                null, formId, isDelete: true, ct);
    }

    /// <summary>Records a child session started by a session of the call's tree.</summary>
    private static void HandleSessionCreated(OpenCodeEventData data, SseCallState state)
    {
        if (data.ParentId is not null && state.InTree(data.ParentId) && data.SessionId is { } childId)
            state.ChildSessionIds.TryAdd(childId, 0);
    }

    /// <summary>Handles the events of the call's root session.</summary>
    private void HandleRootSessionEvent(
        string eventType,
        OpenCodeEventData data,
        SseCallState state,
        Action<string>? onOutputLine)
    {
        switch (eventType)
        {
            case "session.step.started":
                HandleStepStarted(data, state);
                break;

            case "session.step.ended":
                state.TrackContext(data.Tokens);
                break;

            case "session.text.ended":
                EmitText(data, state, onOutputLine);
                break;

            case "session.tool.input.started":
                HandleToolInputStarted(data, state);
                break;

            case "session.tool.called":
                HandleToolCalled(data, state, onOutputLine);
                break;

            case "session.tool.success":
                HandleToolSucceeded(data, state);
                break;

            case "session.tool.failed":
                HandleToolFailed(data, state, onOutputLine);
                break;

            case "session.retry.scheduled":
                HandleRetry(data, onOutputLine);
                break;

            case "session.execution.started":
                _sessionStatus = "busy";
                break;

            case "session.execution.succeeded" or "session.execution.failed" or "session.execution.interrupted":
                _sessionStatus = "idle";
                _sessionStatusMessage = null;
                break;

            default:
                // Discard streaming fragments and metadata events (text/reasoning deltas, usage, inbox, ...)
                break;
        }
    }

    private static void HandleStepStarted(OpenCodeEventData data, SseCallState state)
    {
        if (data.AssistantMessageId is { } messageId)
            state.AssistantMessageIds.TryAdd(messageId, 0);
    }

    private static void HandleToolInputStarted(OpenCodeEventData data, SseCallState state)
    {
        if (data.Id is { } pendingId && !string.IsNullOrEmpty(data.Name))
            state.PendingToolNames.TryAdd(pendingId, data.Name);
    }

    private static void HandleToolCalled(OpenCodeEventData data, SseCallState state, Action<string>? onOutputLine)
    {
        if (ToolName(data, state) is { } calledTool)
        {
            state.ToolCallNames.TryAdd(data.Id!, calledTool);
            AnnounceTool(calledTool, data.Input, onOutputLine);
        }
    }

    private static void HandleToolSucceeded(OpenCodeEventData data, SseCallState state)
    {
        if (ToolName(data, state) is { } succeededTool)
        {
            state.ToolCallNames.TryAdd(data.Id!, succeededTool);
            TrackCodeModeCalls(data, state);
        }
    }

    private static void HandleToolFailed(OpenCodeEventData data, SseCallState state, Action<string>? onOutputLine)
    {
        if (ToolName(data, state) is { } failedTool)
        {
            state.ToolCallNames.TryAdd(data.Id!, failedTool);
            var error = data.Error?.Message ?? "";
            state.ToolCallErrors.TryAdd(data.Id!, error);
            onOutputLine?.Invoke(StripAnsiEscapes($"✖ {failedTool}: {error}"));
        }
    }

    /// <summary>The tool a <c>session.tool.*</c> event belongs to, from its <c>session.tool.input.started</c>; null when unknown.</summary>
    private static string? ToolName(OpenCodeEventData data, SseCallState state)
    {
        if (data.Id is not { } callId)
            return null;
        if (state.ToolCallNames.TryGetValue(callId, out var known))
            return known;
        return state.PendingToolNames.TryGetValue(callId, out var pending) ? pending : null;
    }

    /// <summary>Emits a completed text item of the call's assistant once.</summary>
    private static void EmitText(OpenCodeEventData data, SseCallState state, Action<string>? onOutputLine)
    {
        if (onOutputLine is null || data.AssistantMessageId is not { } messageId
            || !state.EmittedTextItems.TryAdd(SseCallState.TextItemKey(messageId, data.Ordinal ?? 0), 0))
            return;
        foreach (var line in (data.Text ?? "").ReplaceLineEndings("\n").Split('\n'))
            onOutputLine(StripAnsiEscapes(line));
    }

    /// <summary>Announces a tool step: the tool and a one-line summary of its arguments (v2 sends no title).</summary>
    private static void AnnounceTool(string tool, JsonElement? input, Action<string>? onOutputLine)
    {
        if (onOutputLine is null)
            return;
        var detail = input is { } args ? ToolCallSummary.FormatArguments(args) : null;
        onOutputLine(StripAnsiEscapes(string.IsNullOrEmpty(detail) ? $"▶ {tool}" : $"▶ {tool}: {detail}"));
    }

    /// <summary>
    /// Records the tool calls Code Mode's <c>execute</c> made (<c>metadata.toolCalls</c>: <c>{"tool": "server.tool",
    /// "status": "completed"|"error"}</c>), so MCP calls an MCP server's Code Mode routes are counted too.
    /// </summary>
    private static void TrackCodeModeCalls(OpenCodeEventData data, SseCallState state)
    {
        if (data.Metadata is not { ValueKind: JsonValueKind.Object } metadata
            || !metadata.TryGetProperty("toolCalls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            return;

        var index = 0;
        foreach (var call in calls.EnumerateArray())
        {
            var nestedId = $"{data.Id}#{index++}";
            if (call.ValueKind != JsonValueKind.Object
                || !call.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(tool.GetString()))
                continue;
            state.ToolCallNames.TryAdd(nestedId, tool.GetString()!);
            if (call.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "error")
                state.ToolCallErrors.TryAdd(nestedId, call.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() ?? "" : "");
        }
    }

    /// <summary>
    /// Handles <c>session.retry.scheduled</c>: OpenCode retries a failed model call itself (rate limit, overload);
    /// the status and its detail are shown live and to the stall monitor.
    /// </summary>
    private void HandleRetry(OpenCodeEventData data, Action<string>? onOutputLine)
    {
        var reason = "unknown error";
        if (data.Error is { } error)
        {
            var errorType = error.Type ?? "error";
            var statusSuffix = error.Status is { } status ? $" {status}" : "";
            reason = $"{errorType}{statusSuffix}: {error.Message ?? "unknown error"}";
        }
        _sessionStatusMessage = $"attempt {data.Attempt}: {reason}";
        // Message first: a reader that sees "retry" must also see its detail.
        _sessionStatus = "retry";
        _logger.Warning("Session {SessionId} retry: {Message}", data.SessionId, _sessionStatusMessage);
        onOutputLine?.Invoke(StripAnsiEscapes($"[session.retry] {_sessionStatusMessage}"));
    }

    /// <summary>
    /// Answers a permission request or cancels a question. Best-effort — logs a warning on failure. Parallel calls all
    /// see the request, so all but the first answer get a 404.
    /// </summary>
    private async Task ReplyAsync<T>(string path, T body, string requestId, bool isDelete, CancellationToken ct)
    {
        try
        {
            _logger.Debug("{Method} {Path} (auto-answer)", isDelete ? "DELETE" : "POST", path);
            using var client = CreateClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ControlCallTimeout);
            using var response = isDelete
                ? await client.DeleteAsync(path, timeout.Token)
                : await client.PostAsJsonAsync(path, body, OpenCodeJson.JsonOptions, timeout.Token);
            if (!response.IsSuccessStatusCode)
                _logger.Debug("Auto-answer {Path} returned HTTP {Status}", path, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Warning(ex, "Failed to answer OpenCode request {RequestId}", requestId);
        }
    }
}
