using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CodingAgent.Pipeline;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// An in-process fake of the OpenCode v2 server routes the provider uses, with the asynchronous behaviour that matters:
/// a prompt returns at once and the session runs in the background (<see cref="FakeRun"/>), <c>wait</c> blocks until
/// the session is idle, a subagent runs as a background job in a child session and wakes its parent when it finishes,
/// and events reach every open <c>/api/event</c> stream. Shapes as OpenCode 2.5.1 sends them.
/// </summary>
public sealed class FakeOpenCodeServer : HttpMessageHandler, IHttpClientFactory
{
    private readonly object _lock = new();
    private readonly List<RecordedRequest> _requests = [];
    private readonly ConcurrentDictionary<string, FakeSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FakeJob> _jobs = new(StringComparer.Ordinal);
    private readonly List<Channel<string>> _streams = [];
    private readonly ConcurrentQueue<FakeRun> _runs = new();
    private long _clock = 1_000;
    private int _sessionCounter;

    /// <summary>All requests, in order.</summary>
    public IReadOnlyList<RecordedRequest> Requests { get { lock (_lock) return _requests.ToList(); } }

    /// <summary>The run each next prompt starts, in order; when empty, <see cref="DefaultRun"/>.</summary>
    public void EnqueueRun(FakeRun run) => _runs.Enqueue(run);

    /// <summary>The run of a prompt with no queued run: replies "ok" and succeeds.</summary>
    public FakeRun DefaultRun { get; set; } = new() { Reply = ["ok"] };

    /// <summary>When set, <c>POST /api/session</c> fails with this status.</summary>
    public HttpStatusCode? CreateSessionFailure { get; set; }

    /// <summary>When set, <c>POST /api/session/:id/prompt</c> fails with this status and body.</summary>
    public (HttpStatusCode Status, string Body)? PromptFailure { get; set; }

    /// <summary>The MCP servers of <c>GET /api/mcp</c>: name and status; null answers 404.</summary>
    public List<(string Name, string Status)>? McpServers { get; set; } = [];

    /// <summary>The default model of <c>GET /api/model/default</c> (provider, model); null when there is none.</summary>
    public (string Provider, string Model)? DefaultModel { get; set; }

    /// <summary>When true, the experimental wait route answers 404, as if a later version dropped it.</summary>
    public bool WaitRouteMissing { get; set; }

    /// <summary>When set, the experimental wait route answers this status instead of waiting for the session.</summary>
    public HttpStatusCode? WaitFailure { get; set; }

    /// <summary>When false, <c>/api/event</c> answers 500.</summary>
    public bool EventStreamAvailable { get; set; } = true;

    /// <summary>When true, <c>/api/event</c> opens without sending <c>server.connected</c>, so the reader never connects.</summary>
    public bool WithholdServerConnected { get; set; }

    /// <summary>First chance at every request; a non-null response is returned as it is (a thrown exception is thrown).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>The number of open event streams.</summary>
    public int OpenStreams { get { lock (_lock) return _streams.Count; } }

    public HttpClient CreateClient(string name) =>
        new(this, disposeHandler: false) { BaseAddress = new Uri(AgentDefaults.OpenCodeBaseUrl) };

    /// <summary>The session with this ID, as the fake holds it.</summary>
    public FakeSession Session(string id) => _sessions[id];

    /// <summary>Sends an event to every open stream.</summary>
    public void Emit(string type, object data)
    {
        var frame = $"data: {JsonSerializer.Serialize(new { id = "evt_" + Tick(), type, data })}\n\n";
        lock (_lock)
        {
            foreach (var stream in _streams)
                stream.Writer.TryWrite(frame);
        }
    }

    /// <summary>Sends a raw line (e.g. a malformed frame) to every open stream.</summary>
    public void EmitRaw(string text)
    {
        lock (_lock)
        {
            foreach (var stream in _streams)
                stream.Writer.TryWrite(text);
        }
    }

    /// <summary>Closes every open stream, as a server restart would.</summary>
    public void CloseStreams()
    {
        lock (_lock)
        {
            foreach (var stream in _streams)
                stream.Writer.TryComplete();
        }
    }

    private long Tick() => Interlocked.Increment(ref _clock);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        lock (_lock)
        {
            _requests.Add(new RecordedRequest(request.Method, request.RequestUri, body,
                request.Headers.ToDictionary(h => h.Key, h => (IReadOnlyList<string>)h.Value.ToList())));
        }

        if (Intercept?.Invoke(request) is { } intercepted)
            return intercepted;

        var path = request.RequestUri!.AbsolutePath;
        var query = request.RequestUri.Query;
        var segments = path.Trim('/').Split('/');
        var method = request.Method;

        return (method.Method, segments) switch
        {
            ("GET", ["api", "info"]) => Json(new { version = "2.5.1", pid = 1, urls = new[] { "http://127.0.0.1:4096" }, paths = new { tmp = "/tmp" } }),
            ("GET", ["api", "event"]) => OpenStream(),
            ("POST", ["api", "session"]) => CreateSession(body),
            ("GET", ["api", "session"]) => Json(new
            {
                data = _sessions.Values
                    .Where(s => s.ParentId == System.Web.HttpUtility.ParseQueryString(query)["parentID"])
                    .Select(s => s.Info()),
                cursor = new { }
            }),
            ("GET", ["api", "session", "active"]) => Json(new
            {
                data = _sessions.Values.Where(s => s.Running).ToDictionary(s => s.Id, _ => new { type = "running" })
            }),
            ("GET", ["api", "session", var id]) => WithSession(id, s => Json(new { data = s.Info() })),
            ("POST", ["api", "session", var id, "model"]) => WithSession(id, s => { s.Model = JsonNode.Parse(body!)!["model"]; return NoContent(); }),
            ("POST", ["api", "session", var id, "prompt"]) => WithSession(id, s => Prompt(s, body!)),
            ("POST", ["api", "session", var id, "interrupt"]) => WithSession(id, s => Json(new { interrupted = s.Interrupt() })),
            ("GET", ["api", "session", var id, "message"]) => WithSession(id, s => Messages(s, query)),
            ("GET", ["api", "session", var id, "inbox"]) => WithSession(id, _ => Json(new { data = Array.Empty<object>() })),
            ("POST", ["api", "session", _, "permission", _, "reply"]) => NoContent(),
            ("DELETE", ["api", "session", _, "form", _]) => NoContent(),
            ("POST", ["api", "experimental", "session", var id, "wait"]) => await WaitRouteAsync(id, ct),
            ("GET", ["api", "experimental", "job"]) => Jobs(query),
            ("POST", ["api", "experimental", "job", var id, "cancel"]) => CancelJob(id),
            ("GET", ["api", "mcp"]) => McpServers is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(new { location = new { directory = "/ws" }, data = McpServers.Select(m => new { name = m.Name, status = new { status = m.Status } }) }),
            ("GET", ["api", "model", "default"]) => Json(new
            {
                location = new { directory = "/ws" },
                data = DefaultModel is { } model ? new { id = model.Model, providerID = model.Provider } : null
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"no fake route for {method} {path}") }
        };
    }

    private HttpResponseMessage OpenStream()
    {
        if (!EventStreamAvailable)
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var channel = Channel.CreateUnbounded<string>();
        if (!WithholdServerConnected)
            channel.Writer.TryWrite($"data: {JsonSerializer.Serialize(new { id = "evt_0", type = "server.connected", data = new { stream = "s" } })}\n\n");
        lock (_lock)
            _streams.Add(channel);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChannelStream(channel, () => { lock (_lock) _streams.Remove(channel); }))
        };
    }

    private HttpResponseMessage CreateSession(string? body)
    {
        if (CreateSessionFailure is { } failure)
            return new HttpResponseMessage(failure) { Content = new StringContent("{\"error\":\"create failed\"}") };
        var json = JsonNode.Parse(body ?? "{}");
        var id = $"ses_{Interlocked.Increment(ref _sessionCounter)}";
        var session = new FakeSession(this, id, null) { Model = json?["model"]?.DeepClone(), Directory = json?["location"]?["directory"]?.GetValue<string>() };
        _sessions[id] = session;
        return Json(new { data = session.Info() });
    }

    private HttpResponseMessage Prompt(FakeSession session, string body)
    {
        if (PromptFailure is { } failure)
            return new HttpResponseMessage(failure.Status) { Content = new StringContent(failure.Body, Encoding.UTF8, "application/json") };
        session.Prompts.Add(JsonNode.Parse(body)!);
        var created = Tick();
        var run = _runs.TryDequeue(out var queued) ? queued : DefaultRun;
        if (run.StartDelay > TimeSpan.Zero)
            _ = Task.Delay(run.StartDelay).ContinueWith(_ => session.Start(run), TaskScheduler.Default);
        else
            session.Start(run);
        return Json(new { data = new { id = "msg_prompt_" + created, sessionID = session.Id, time = new { created }, type = "user" } });
    }

    private async Task<HttpResponseMessage> WaitRouteAsync(string id, CancellationToken ct)
    {
        if (WaitFailure is { } failure)
            return new HttpResponseMessage(failure);
        if (WaitRouteMissing)
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        return await WaitAsync(id, ct);
    }

    private async Task<HttpResponseMessage> WaitAsync(string id, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(id, out var session))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        await session.WaitIdleAsync(ct);
        return NoContent();
    }

    private HttpResponseMessage Jobs(string query)
    {
        var parameters = System.Web.HttpUtility.ParseQueryString(query);
        var root = parameters["sessionID"];
        var tree = new HashSet<string>(StringComparer.Ordinal) { root ?? "" };
        if (parameters["descendants"] == "true")
        {
            bool added;
            do
            {
                added = false;
                foreach (var s in _sessions.Values)
                    if (s.ParentId is not null && tree.Contains(s.ParentId) && tree.Add(s.Id))
                        added = true;
            } while (added);
        }
        var jobs = _jobs.Values
            .Where(j => root is null || tree.Contains(j.SessionId))
            .Where(j => parameters["status"] is not { } status || j.Status == status)
            .Select(j => j.Info());
        return Json(new { data = jobs });
    }

    private HttpResponseMessage CancelJob(string id)
    {
        if (_jobs.TryGetValue(id, out var job))
            job.Cancel();
        return NoContent();
    }

    private static HttpResponseMessage Messages(FakeSession session, string query)
    {
        var type = System.Web.HttpUtility.ParseQueryString(query)["type"];
        var latest = session.Messages.Where(m => type is null || m["type"]?.GetValue<string>() == type).Reverse().Take(1);
        return Json(new { data = latest, cursor = new { } });
    }

    private HttpResponseMessage WithSession(string id, Func<FakeSession, HttpResponseMessage> handle) =>
        _sessions.TryGetValue(id, out var session)
            ? handle(session)
            : new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"{{\"_tag\":\"SessionNotFoundError\",\"sessionID\":\"{id}\",\"message\":\"Session not found: {id}\"}}")
            };

    /// <summary>A 200 answer with <paramref name="value"/> as its JSON body; also for <see cref="Intercept"/>.</summary>
    internal static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NoContent() => new(HttpStatusCode.NoContent);

    // ── Sessions and runs ──────────────────────────────────────────────

    /// <summary>A session as the fake holds it.</summary>
    public sealed class FakeSession(FakeOpenCodeServer server, string id, string? parentId)
    {
        private readonly object _gate = new();
        private TaskCompletionSource _idle = Completed();
        private CancellationTokenSource? _runCts;

        public string Id { get; } = id;
        public string? ParentId { get; } = parentId;
        public string? Directory { get; set; }
        public JsonNode? Model { get; set; }
        public List<JsonNode> Prompts { get; } = [];
        public List<JsonObject> Messages { get; } = [];
        public bool Running { get; private set; }
        public long? Busy { get; private set; }
        public long? Idle { get; private set; }
        public string? Outcome { get; private set; }
        public long Input { get; set; }
        public long Output { get; set; }
        public long Reasoning { get; set; }
        public long CacheRead { get; set; }
        public long CacheWrite { get; set; }
        public double Cost { get; set; }
        public int Interrupts { get; private set; }

        private static TaskCompletionSource Completed()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult();
            return tcs;
        }

        public object Info() => new
        {
            id = Id,
            parentID = ParentId,
            model = Model,
            cost = Cost,
            tokens = new { input = Input, output = Output, reasoning = Reasoning, cache = new { read = CacheRead, write = CacheWrite } },
            outcome = Outcome,
            time = new { created = 1, busy = Busy, idle = Idle },
            location = new { directory = Directory ?? "/ws" }
        };

        public async Task WaitIdleAsync(CancellationToken ct)
        {
            Task idle;
            lock (_gate) idle = _idle.Task;
            await idle.WaitAsync(ct);
        }

        public bool Interrupt()
        {
            Interrupts++;
            lock (_gate)
            {
                if (!Running || _runCts is null) return false;
                _runCts.Cancel();
                return true;
            }
        }

        /// <summary>Starts a run in the background, as a v2 prompt does.</summary>
        public void Start(FakeRun run)
        {
            CancellationTokenSource cts;
            lock (_gate)
            {
                Running = true;
                Busy = server.Tick();
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _runCts = cts = new CancellationTokenSource();
            }
            _ = Task.Run(() => RunAsync(run, cts.Token));
        }

        private async Task RunAsync(FakeRun run, CancellationToken ct)
        {
            var interrupted = false;
            try
            {
                server.Emit("session.execution.started", new { sessionID = Id });
                foreach (var (type, data) in run.Events(Id))
                {
                    server.Emit(type, data);
                    if (run.EventGap > TimeSpan.Zero)
                        await Task.Delay(run.EventGap, ct);
                }
                if (run.Gate is { } gate)
                    await gate.Task.WaitAsync(ct);
                else if (run.Duration > TimeSpan.Zero)
                    await Task.Delay(run.Duration, ct);
            }
            catch (OperationCanceledException)
            {
                interrupted = true;
            }

            var subagent = interrupted ? null : run.Subagent;
            FakeSession? child = null;
            FakeJob? job = null;
            if (subagent is not null)
            {
                child = new FakeSession(server, subagent.ChildId, Id) { Directory = Directory };
                server._sessions[child.Id] = child;
                server.Emit("session.created", new { sessionID = child.Id, parentID = Id, location = new { directory = Directory } });
                job = new FakeJob(child, Id, subagent.Title);
                server._jobs[job.Id] = job;
                child.Start(subagent.ChildRun);
            }

            Finish(run, interrupted);

            if (child is not null && job is not null)
            {
                await child.WaitIdleAsync(CancellationToken.None);
                if (child.Outcome == "interrupted")
                {
                    job.Status = "cancelled";
                    return;
                }
                // The parent wakes before the job is marked completed (OpenCode 2.5.1's order); WakeDelay widens the
                // window in which the child is idle, the parent not yet running, and only the job tells.
                if (subagent!.WakeDelay > TimeSpan.Zero)
                    await Task.Delay(subagent.WakeDelay);
                Start(subagent.WakeRun);
                job.Status = "completed";
            }
        }

        private void Finish(FakeRun run, bool interrupted)
        {
            if (!interrupted)
            {
                Input += run.Tokens.Input;
                Output += run.Tokens.Output;
                Reasoning += run.Tokens.Reasoning;
                CacheRead += run.Tokens.CacheRead;
                CacheWrite += run.Tokens.CacheWrite;
                Cost += run.Cost;
            }
            var created = server.Tick();
            var assistant = new JsonObject
            {
                ["id"] = run.AssistantMessageId ?? $"msg_a{created}",
                ["type"] = "assistant",
                ["time"] = new JsonObject { ["created"] = created },
                ["content"] = new JsonArray(run.Reply.Select(t => (JsonNode)new JsonObject { ["type"] = "text", ["text"] = t })
                    .Prepend(new JsonObject { ["type"] = "reasoning", ["text"] = "thinking" }).ToArray()),
            };
            if (run.Error is { } assistantError)
                assistant["error"] = JsonSerializer.SerializeToNode(assistantError);
            if (!interrupted && !run.OmitAssistantMessage)
                Messages.Add(assistant);

            var outcome = interrupted ? "interrupted" : run.Error is null ? "succeeded" : "failed";
            var idle = new JsonObject { ["id"] = $"msg_i{server.Tick()}", ["type"] = "idle", ["time"] = new JsonObject { ["created"] = server.Tick() }, ["outcome"] = outcome };
            if (run.Error is { } idleError)
                idle["error"] = JsonSerializer.SerializeToNode(idleError);
            if (!run.OmitIdleMessage)
                Messages.Add(idle);

            lock (_gate)
            {
                Outcome = outcome;
                Idle = server.Tick();
                Running = false;
                _idle.TrySetResult();
            }
            server.Emit($"session.execution.{outcome}", new { sessionID = Id });
        }
    }

    private sealed class FakeJob(FakeSession child, string ownerId, string title)
    {
        public string Id => child.Id;
        public string SessionId => ownerId;
        public string Status { get; set; } = "running";

        public object Info() => new
        {
            kind = "subagent",
            id = Id,
            sessionID = SessionId,
            status = Status,
            title,
            time = new { started = 1 },
            childSessionID = child.Id,
            agent = "general",
            description = title
        };

        public void Cancel()
        {
            if (Status == "running")
                child.Interrupt();
        }
    }

    /// <summary>A read-only stream of the frames written to a channel; ends when the channel completes.</summary>
    private sealed class ChannelStream(Channel<string> channel, Action onDispose) : Stream
    {
        private byte[] _pending = [];
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _pending.Length)
            {
                if (!await channel.Reader.WaitToReadAsync(cancellationToken) || !channel.Reader.TryRead(out var frame))
                    return 0;
                _pending = Encoding.UTF8.GetBytes(frame);
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsMemory(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            onDispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>What a session does after a prompt: the events it sends, how long it runs, its reply and its outcome.</summary>
public sealed record FakeRun
{
    /// <summary>The events, given the session ID.</summary>
    public Func<string, IEnumerable<(string Type, object Data)>> Events { get; init; } = _ => [];

    /// <summary>Pause between the prompt's answer and the run's start (the prompt waits in the inbox meanwhile).</summary>
    public TimeSpan StartDelay { get; init; }

    /// <summary>Pause after each event.</summary>
    public TimeSpan EventGap { get; init; }

    /// <summary>How long the run takes after its events (cancelled by an interrupt); the default lets the event reader keep up.</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromMilliseconds(30);

    /// <summary>When set, the run ends only when this completes or the session is interrupted.</summary>
    public TaskCompletionSource? Gate { get; init; }

    /// <summary>The text items of the run's last assistant message.</summary>
    public IReadOnlyList<string> Reply { get; init; } = [];

    /// <summary>The assistant message's ID; null generates one.</summary>
    public string? AssistantMessageId { get; init; }

    /// <summary>The run's error (on the assistant and the idle message); sets the outcome to <c>failed</c>.</summary>
    public object? Error { get; init; }

    /// <summary>When true, the run writes no assistant message: the session's newest one stays an earlier run's.</summary>
    public bool OmitAssistantMessage { get; init; }

    /// <summary>When true, the run writes no idle message: the session's newest one stays an earlier run's.</summary>
    public bool OmitIdleMessage { get; init; }

    /// <summary>Tokens the run adds to the session's totals.</summary>
    public (long Input, long Output, long Reasoning, long CacheRead, long CacheWrite) Tokens { get; init; }

    /// <summary>Cost the run adds to the session's total.</summary>
    public double Cost { get; init; }

    /// <summary>A subagent the run starts in the background just before it ends.</summary>
    public FakeSubagent? Subagent { get; init; }
}

/// <summary>A background subagent: its child session's run, and the parent's run when its result wakes the parent.</summary>
public sealed record FakeSubagent(string ChildId, FakeRun ChildRun, FakeRun WakeRun, string Title = "Map the code")
{
    /// <summary>Pause between the child going idle and the parent waking, while the job still runs.</summary>
    public TimeSpan WakeDelay { get; init; }
}

/// <summary>Event builders in OpenCode 2.5.1's shapes.</summary>
public static class FakeEvents
{
    public static (string, object) StepStarted(string session, string message) =>
        ("session.step.started", new { sessionID = session, assistantMessageID = message, agent = "build", model = new { id = "m", providerID = "p" }, started = 1 });

    public static (string, object) StepEnded(string session, string message, long input, long cacheRead = 0, long cacheWrite = 0) =>
        ("session.step.ended", new
        {
            sessionID = session,
            assistantMessageID = message,
            finish = "stop",
            cost = 0,
            tokens = new { input, output = 10, reasoning = 0, cache = new { read = cacheRead, write = cacheWrite } }
        });

    public static (string, object) TextEnded(string session, string message, string text, int ordinal = 0) =>
        ("session.text.ended", new { sessionID = session, assistantMessageID = message, ordinal, text });

    public static (string, object) TextDelta(string session, string message, string delta) =>
        ("session.text.delta", new { sessionID = session, assistantMessageID = message, ordinal = 0, delta });

    public static (string, object) ToolStarted(string session, string callId, string name) =>
        ("session.tool.input.started", new { sessionID = session, assistantMessageID = "msg_a", id = callId, name });

    public static (string, object) ToolCalled(string session, string callId, object input) =>
        ("session.tool.called", new { sessionID = session, assistantMessageID = "msg_a", id = callId, input, executed = false });

    public static (string, object) ToolSucceeded(string session, string callId, object? metadata = null) =>
        ("session.tool.success", new
        {
            sessionID = session,
            assistantMessageID = "msg_a",
            id = callId,
            content = new[] { new { type = "text", text = "ok" } },
            metadata = metadata ?? new { },
            executed = false
        });

    public static (string, object) ToolFailed(string session, string callId, string message) =>
        ("session.tool.failed", new { sessionID = session, assistantMessageID = "msg_a", id = callId, error = new { type = "tool.execution", message }, executed = false });

    /// <summary>A complete tool call: input started, called, and success or failure.</summary>
    public static IEnumerable<(string, object)> Tool(string session, string callId, string name, object input, string? error = null)
    {
        yield return ToolStarted(session, callId, name);
        yield return ToolCalled(session, callId, input);
        yield return error is null ? ToolSucceeded(session, callId) : ToolFailed(session, callId, error);
    }

    public static (string, object) PermissionAsked(string session, string id) =>
        ("permission.asked", new { id, sessionID = session, action = "shell", resources = new[] { "echo hi" }, save = new[] { "echo *" } });

    public static (string, object) FormCreated(string session, string id) =>
        ("form.created", new
        {
            form = new
            {
                id,
                sessionID = session,
                title = "Questions",
                metadata = new { kind = "question" },
                fields = new[] { new { key = "q0", type = "string", title = "Color?" } }
            }
        });

    public static (string, object) RetryScheduled(string session, int attempt, string type, int status, string message) =>
        ("session.retry.scheduled", new { sessionID = session, assistantMessageID = "msg_a", attempt, at = 1, error = new { type, message, status } });

    /// <summary>An OpenCode error object.</summary>
    public static object Error(string type, string message, int? status = null, string? body = null) =>
        new { type, message, status, response = body is null ? null : new { body } };
}
