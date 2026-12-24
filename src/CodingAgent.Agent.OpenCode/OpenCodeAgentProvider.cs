using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using KiroCliLib.Core;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Agent provider that communicates with an OpenCode v2 server via its localhost HTTP API (<c>/api/...</c>).
/// Does not spawn processes — uses IHttpClientFactory named client.
/// </summary>
/// <remarks>
/// <para>
/// Sessions: the first session started in a workspace is its main conversation, which
/// <c>UseResume</c> continues; later fresh sessions are isolated calls (reviewers, review agents).
/// </para>
/// <para>
/// A v2 prompt returns as soon as it is queued, and subagents run in background child sessions that wake their
/// parent when they finish. A call therefore ends only once the session and every job it started have settled
/// (<see cref="SettleAsync"/>); then the reply and its outcome are read from the session's messages.
/// </para>
/// </remarks>
public sealed partial class OpenCodeAgentProvider : IAgentProvider, ISwitchableAgentProvider
{
    /// <summary>
    /// Bounds every call besides the wait for the agent itself (session create, interrupt, usage, replies): the
    /// client has no timeout of its own, so that a long run is limited only by the request's timeout, and a
    /// wedged server must not hang a run or a kill.
    /// </summary>
    internal static readonly TimeSpan ControlCallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The message a question the agent asks is cancelled with: no one is there to answer it.</summary>
    internal const string QuestionCancelMessage =
        "No one can answer questions in this automated run. Decide yourself, state the assumption you made, and continue.";

    /// <summary>How long a live SSE reader gets for late events before teardown. Test seam.</summary>
    internal TimeSpan SseDrainWindow { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long the prompt waits for the event stream to connect, so its first events are not missed. Test seam.</summary>
    internal TimeSpan SseConnectWait { get; set; } = TimeSpan.FromSeconds(5);

    private sealed record RouteSettings(string? Model, string? LightModel, string? Variant, string? LightEffort)
    {
        public static RouteSettings From(string? model, string? lightModel, string? variant, string? lightEffort) =>
            new(model, lightModel, OpenCodeModelRef.VariantOf(variant),
                string.IsNullOrWhiteSpace(lightEffort) ? null : lightEffort.Trim());
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private volatile RouteSettings _route;
    private readonly Uri? _baseUrl;

    /// <summary>Sessions with a call in progress, mapped to their workspace, so KillAsync can stop them all.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _activeSessions = new(StringComparer.Ordinal);
    private long _lastOutputTimeTicks; // Interlocked access for DateTime
    private int _activeExecutionCount; // Tracks concurrent executions for correct IsExecuting
    private volatile string? _sessionStatus; // "idle", "busy", "retry"
    private volatile string? _sessionStatusMessage; // Retry detail from session.retry.scheduled
    private volatile string? _allSessionsSummary; // Cached summary of running sessions and background jobs
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Input, long Output, long Reasoning, long CacheRead, long CacheWrite, double Cost)> _lastSessionTokens = new();

    /// <summary>
    /// Last session ID returned by the opencode server (used only for health/diagnostics — NOT for session routing).
    /// Session routing is always based on workspace path: each ExecuteAsync call resolves its own session.
    /// </summary>
    private volatile string? _lastKnownSessionId;

    /// <summary>
    /// Per-workspace main session. The first session in a workspace is its main conversation, which
    /// <c>UseResume</c> continues; later fresh sessions are isolated calls.
    /// </summary>
    private readonly WorkspaceSessionRegistry _mainSessions = new();

    /// <summary>Test-only: sets _lastKnownSessionId for verifying diff/kill behavior.</summary>
    internal void SetLastKnownSessionIdForTest(string? sessionId) => _lastKnownSessionId = sessionId;

    public AgentProviderType ProviderType => AgentProviderType.OpenCode;

    /// <inheritdoc />
    public string? Model => _route.Model;

    /// <inheritdoc />
    public string? LightModel => _route.LightModel;

    /// <summary>The variant (OpenCode's effort) of every call's model; null for <c>auto</c>, which sets none.</summary>
    public string? Variant => _route.Variant;

    /// <summary>
    /// The light tier's effort as the route names it; null when the route has none, so a light call uses
    /// <see cref="Variant"/>. <c>auto</c> is a value: a light call then sets no variant.
    /// </summary>
    public string? LightEffort => _route.LightEffort;

    /// <inheritdoc />
    /// <remarks>
    /// OpenCode v2 reads the <c>.opencode</c> directories from a session's directory up to <c>/</c> when it first
    /// serves that directory, so a config in the workspaces' parent directory (<see cref="AgentDefaults.OpenCodeConfigDirectory"/>)
    /// reaches every workspace below it without touching the repository or the operator's
    /// <c>~/.config/opencode/opencode.json</c>. The agent's MCP config writer fills its <c>mcp</c> section.
    /// </remarks>
    public string McpConfigPath => AgentDefaults.OpenCodeConfigPath;

    /// <summary>Test-only: overrides <see cref="McpConfigPath"/> to avoid reading the real config directory.</summary>
    internal string? McpConfigPathOverride { get; set; }

    /// <summary>
    /// The credentials of the MCP servers in the config (<see cref="TriageSecretMasking.McpSecrets"/>). The logged error
    /// text of a failed MCP call is masked with them and with the request's environment secrets.
    /// </summary>
    public IReadOnlyDictionary<string, string> McpSecrets { get; init; } = new Dictionary<string, string>();

    /// <inheritdoc />
    public bool SupportsParallelExecution => true;

    /// <inheritdoc />
    public bool SupportsVisionInput => !AgentModelCapabilities.IsTextOnlyModel(_route.Model);

    /// <inheritdoc />
    /// <remarks>
    /// Pipeline steering lives outside the workspace (<see cref="AgentDefaults.OpenCodeConfigDirectory"/>), so the
    /// repository's own <c>AGENTS.md</c> is never touched. Listed is OpenCode's project config directory, whose new
    /// files are not committed.
    /// </remarks>
    public IReadOnlyList<string> PipelineInjectedPaths { get; } = [".opencode"];

    /// <param name="httpClientFactory">Provides the named OpenCode client (Basic auth, base address).</param>
    /// <param name="logger">Logger; defaults to the static Serilog logger.</param>
    /// <param name="model">Model in <c>provider/model</c> form, set on every call's session; null or <c>auto</c> leaves it to the server.</param>
    /// <param name="baseUrl">Server address overriding the named client's; null keeps the client's.</param>
    /// <param name="lightModel">Model, in <c>provider/model</c> form, of a call that starts a fresh session and asks for the light tier; null uses <paramref name="model"/>.</param>
    /// <param name="variant">The route's effort, set as the model's <c>variant</c>; null, blank or <c>auto</c> sets none.</param>
    /// <param name="lightEffort">The route's light effort; null or blank uses <paramref name="variant"/> for a light call.</param>
    public OpenCodeAgentProvider(
        IHttpClientFactory httpClientFactory,
        ILogger? logger = null,
        string? model = null,
        string? baseUrl = null,
        string? lightModel = null,
        string? variant = null,
        string? lightEffort = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _httpClientFactory = httpClientFactory;
        _logger = logger ?? Serilog.Log.Logger;
        _route = RouteSettings.From(model, lightModel, variant, lightEffort);
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : new Uri(baseUrl);
    }

    /// <summary>
    /// Spec 061 DD8: continues on <paramref name="fallback"/>'s model, effort and light tier. The server, the sessions
    /// and the usage totals stay; the next resumed call moves its session to the new model (EnsureSessionModelAsync).
    /// </summary>
    public void SwitchTo(ProviderConfig fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        _route = RouteSettings.From(
            ProviderConfigRoute.ModelOf(fallback),
            ProviderConfigRoute.LightModelOf(fallback),
            fallback.Settings.GetValueOrDefault(ProviderSettingKeys.Effort),
            fallback.Settings.GetValueOrDefault(ProviderSettingKeys.LightEffort));
        _logger.Information("OpenCode switched to model {Model}", _route.Model);
    }

    // ── Thread-safe state access ────────────────────────────────────────
    private DateTime? LastOutputTime
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastOutputTimeTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
        set => Interlocked.Exchange(ref _lastOutputTimeTicks, value?.Ticks ?? 0);
    }

    // ── IAgentProvider ──────────────────────────────────────────────────

    public AgentHealthStatus GetHealthStatus()
    {
        return new AgentHealthStatus
        {
            IsExecuting = Interlocked.CompareExchange(ref _activeExecutionCount, 0, 0) > 0,
            ProcessId = null,
            IsProcessAlive = null,
            LastOutputTime = LastOutputTime,
            SessionStatus = _sessionStatus,
            SessionStatusMessage = _sessionStatusMessage,
            AllSessionsSummary = _allSessionsSummary
        };
    }

    public async Task<AgentResult> ExecuteAsync(AgentRequest request, CancellationToken ct, Action<string>? onOutputLine = null)
    {
        Interlocked.Increment(ref _activeExecutionCount);
        ResetExecutionState();

        // Per-call SSE state (session tree, assistant messages seen, text already emitted): parallel calls must not share it.
        var sseState = new SseCallState();
        var workspacePath = Path.GetFullPath(request.WorkspacePath);

        var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pollTask = PollAllSessionStatusesAsync(sseState, pollCts.Token);
        string? sessionId = null;

        try
        {
            // 1. Session selection — always create/resolve per workspace path (stateless)
            sessionId = await ResolveSessionIdAsync(request, workspacePath, ct);
            if (sessionId is null)
            {
                return new AgentResult
                {
                    ExitCode = ExitCodes.GeneralFailure,
                    OutputLines = ["Failed to establish OpenCode session"]
                };
            }

            // Track for diagnostics/health only
            _lastKnownSessionId = sessionId;
            _activeSessions[sessionId] = workspacePath;
            sseState.SetRoot(sessionId);

            // 2. Start the event reader (always — needed for permission auto-approval) and give it a moment to
            //    connect: the prompt starts the agent at once, and events sent before the stream connects are lost.
            var sseCts = new CancellationTokenSource();
            var sseTask = ConnectAndProcessSseAsync(sessionId, onOutputLine, sseCts.Token, sseState);
            try
            {
                await sseState.WaitConnectedAsync(SseConnectWait, sseTask, ct);
            }
            catch
            {
                // Every exit after the reader starts must tear it down: sseCts is not linked to ct, so a
                // cancelled connect wait would otherwise leave GET /api/event open.
                await TearDownSseAsync(sseCts, sseTask);
                throw;
            }

            // 3. Send the prompt and wait until the session and its background jobs have settled.
            AgentResult result;
            try
            {
                result = await PromptWithTimeoutAsync(request, sessionId, workspacePath, sseState, onOutputLine, ct);
            }
            catch (OperationCanceledException oce)
            {
                // Stop on any cancellation: the server keeps running the session and its subagents after the
                // client gives up, and would go on editing the workspace while the pipeline moves on.
                // Use ct.IsCancellationRequested in the catch BODY rather than a when-filter to avoid
                // the timing race where IsCancellationRequested is momentarily false when the exception
                // is first caught but becomes true before the body executes.
                await StopSessionTreeAsync(sessionId);
                if (ct.IsCancellationRequested)
                {
                    _ = await CaptureSessionTokenDeltaAsync(sessionId);
                    throw; // finally block handles SSE cleanup
                }
                result = new AgentResult
                {
                    ExitCode = ExitCodes.GeneralFailure,
                    OutputLines = [$"Operation cancelled unexpectedly: {oce.GetType().Name}: {oce.Message}"]
                };
            }
            catch (HttpRequestException ex)
            {
                // The prompt is queued before it is waited for: a transport or 5xx failure here leaves the
                // session and its subagents running, for the same reason as the cancellation arm above.
                await StopSessionTreeAsync(sessionId);
                result = new AgentResult
                {
                    ExitCode = ExitCodes.GeneralFailure,
                    OutputLines = [$"HTTP error: {ex.Message}"]
                };
            }
            catch (Exception ex)
            {
                await StopSessionTreeAsync(sessionId);
                result = new AgentResult
                {
                    ExitCode = ExitCodes.GeneralFailure,
                    OutputLines = [$"Unexpected error: {ex.GetType().Name}: {ex.Message}"]
                };
            }
            finally
            {
                await TearDownSseAsync(sseCts, sseTask);
            }

            // Capture token usage delta on all paths (success, timeout, error)
            var (usage, cost) = await CaptureSessionTokenDeltaAsync(sessionId);

            // Build MCP tool-call metrics from SSE state + GET /api/mcp server statuses
            var (toolCalls, unavailableMcpServers) = await BuildMcpMetricsAsync(sseState, workspacePath, request, ct);

            return new AgentResult
            {
                ExitCode = result.ExitCode,
                OutputLines = result.OutputLines,
                Usage = usage,
                Cost = cost,
                // Forward the error category set by HandleHttpErrorResponseAsync or ReadOutcomeAsync.
                // Other result construction paths (timeout, exception) produce None by default,
                // which is correct — they are not provider HTTP classification failures.
                ErrorCategory = result.ErrorCategory,
                ProviderFailure = result.ProviderFailure,
                ToolCalls = toolCalls,
                UnavailableMcpServers = unavailableMcpServers,
                UsageDetails = !sseState.AssistantMessageIds.IsEmpty
                    ? new AgentUsageDetails
                    {
                        Turns = sseState.AssistantMessageIds.Count,
                        PeakContextTokens = sseState.PeakContextTokens,
                        StartContextTokens = sseState.StartContextTokens,
                        EndContextTokens = sseState.EndContextTokens
                    }
                    : null
            };
        }
        finally
        {
            if (sessionId is not null)
                _activeSessions.TryRemove(sessionId, out _);
            Interlocked.Decrement(ref _activeExecutionCount);
            // Stop polling
            try { await pollCts.CancelAsync(); } catch (OperationCanceledException) { /* expected during shutdown */ }
            try { await pollTask.ConfigureAwait(false); } catch (OperationCanceledException) { /* expected during shutdown */ }
            pollCts.Dispose();
        }
    }

    /// <summary>Resets per-call state before execution begins.</summary>
    private void ResetExecutionState()
    {
        _sessionStatus = null;
        _sessionStatusMessage = null;
        _allSessionsSummary = null;
        LastOutputTime = DateTime.UtcNow; // Reset so stall monitor measures from this call's start
    }

    /// <summary>
    /// Sends the prompt with timeout enforcement, waits until the session tree has settled and returns the
    /// outcome. On timeout, stops the session and its background jobs best-effort.
    /// </summary>
    private async Task<AgentResult> PromptWithTimeoutAsync(
        AgentRequest request,
        string sessionId,
        string workspacePath,
        SseCallState sseState,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        return await TimeoutHelper.ExecuteWithTimeoutAsync(
            request.Timeout,
            async linkedCt =>
            {
                using var client = CreateClient();
                var prompt = new PromptRequest
                {
                    Text = request.Prompt,
                    Files = await BuildImageFilesAsync(request.ImagePaths, linkedCt)
                };

                _logger.Debug("POST /api/session/{SessionId}/prompt", sessionId);
                using var response = await client.PostAsJsonAsync(
                    $"/api/session/{sessionId}/prompt", prompt, OpenCodeJson.JsonOptions, linkedCt);

                if (!response.IsSuccessStatusCode)
                    return await HandleHttpErrorResponseAsync(response, sessionId, workspacePath, onOutputLine);

                var accepted = await ReadDataAsync<PromptAccepted>(response, linkedCt);
                // The server's clock, so the comparison with the session's run times is exact. Without it,
                // anything that ran is accepted (0).
                var promptTime = accepted?.Time?.Created ?? 0;

                await SettleAsync(sessionId, promptTime, linkedCt);
                return await ReadOutcomeAsync(sessionId, promptTime, sseState, onOutputLine, linkedCt);
            },
            async () =>
            {
                await StopSessionTreeAsync(sessionId);
                return new AgentResult
                {
                    ExitCode = ExitCodes.Timeout,
                    OutputLines = ["Execution timed out"]
                };
            },
            ct);
    }

    /// <summary>
    /// The images as prompt attachments (<c>data:</c> URLs); null when there are none.
    /// Failures per image are logged and skipped; processing continues with remaining images.
    /// </summary>
    private async Task<IReadOnlyList<PromptFile>?> BuildImageFilesAsync(IReadOnlyList<string>? imagePaths, CancellationToken ct)
    {
        if (imagePaths is not { Count: > 0 })
            return null;

        var files = new List<PromptFile>();
        foreach (var imagePath in imagePaths)
        {
            try
            {
                byte[] bytes;
                try
                {
                    bytes = ImageResizer.DownscaleIfNeeded(imagePath);
                }
                catch
                {
                    // Fallback to raw bytes if resizer fails (e.g., NetVips unavailable)
                    bytes = await File.ReadAllBytesAsync(imagePath, ct);
                }
                var mime = GetMimeFromExtension(Path.GetExtension(imagePath));
                files.Add(new PromptFile
                {
                    Uri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}",
                    Name = Path.GetFileName(imagePath)
                });
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to encode image {Path} as a prompt file", imagePath);
            }
        }
        return files.Count > 0 ? files : null;
    }

    /// <summary>
    /// Handles a non-success HTTP response from the prompt endpoint.
    /// Evicts stale cached sessions on 404/410 and returns a failure result.
    /// </summary>
    private async Task<AgentResult> HandleHttpErrorResponseAsync(
        HttpResponseMessage response, string sessionId, string workspacePath, Action<string>? onOutputLine)
    {
        // 404/410: session no longer exists (e.g., opencode server restarted).
        // Evict the stale main session and let the caller retry via the pipeline retry logic.
        // A call that targeted another session (an isolated one, or an explicit ID) says nothing
        // about the workspace's main session, which is kept.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            var evicted = _mainSessions.TryEvict(workspacePath, sessionId);
            _logger.Warning("Session {SessionId} not found on server (HTTP {Status}); the workspace's main session is {Disposition}",
                sessionId, (int)response.StatusCode, evicted ? "evicted" : "left alone");
            if (_lastKnownSessionId == sessionId)
                _lastKnownSessionId = null;
        }

        var body = await response.Content.ReadAsStringAsync(CancellationToken.None);

        // Classify provider-side transient and permanent failures so callers (e.g. the QG retry
        // loop) can distinguish them from code-level failures without re-parsing OutputLines text.
        // 404/410 are handled above and fall through with ErrorCategory.None (the default).
        // Spec 056 req 5.4: a quota code or text in the body wins over the status code.
        var category = OpenCodeQuotaText.IsQuota(body) ? AgentErrorCategory.ProviderQuotaExhausted : response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => AgentErrorCategory.ProviderRateLimit,   // 429
            HttpStatusCode.ServiceUnavailable => AgentErrorCategory.ProviderOverload,    // 503
            HttpStatusCode.Unauthorized => AgentErrorCategory.PermanentAuthFailure, // 401
            HttpStatusCode.Forbidden => AgentErrorCategory.PermanentAuthFailure, // 403
            _ => AgentErrorCategory.None
        };

        // Shown live as well, like a failed run's error: the output would otherwise end without a reason.
        var line = $"HTTP {(int)response.StatusCode}: {body[..Math.Min(body.Length, 1000)]}";
        _logger.Warning("OpenCode prompt request failed: {Error}", line);
        onOutputLine?.Invoke(StripAnsiEscapes(line));
        return new AgentResult
        {
            ExitCode = ExitCodes.GeneralFailure,
            OutputLines = [line],
            ErrorCategory = category,
            ProviderFailure = OpenCodeQuotaText.Failure(category, line)
        };
    }

    /// <summary>
    /// Reads the call's reply (the text of the session's last assistant message) and its outcome (the last
    /// <c>idle</c> message), emitting the text items the event stream did not already show. A run that failed
    /// (bad key, quota, exhausted retries) ends with outcome <c>failed</c> and the error on both messages.
    /// </summary>
    private async Task<AgentResult> ReadOutcomeAsync(
        string sessionId, long promptTime, SseCallState sseState, Action<string>? onOutputLine, CancellationToken ct)
    {
        var assistant = await GetLatestMessageAsync(sessionId, "assistant", ct);
        var idle = await GetLatestMessageAsync(sessionId, "idle", ct);
        // Messages from before this call's prompt belong to an earlier call of a resumed session.
        if (assistant?.Time?.Created < promptTime)
            assistant = null;
        if (idle?.Time?.Created < promptTime)
            idle = null;

        var texts = ExtractAssistantTexts(assistant);
        var outputLines = BuildOutputLines(texts);

        // Dedup by text item: emit only the items the event stream did not already show.
        EmitNewTextItems(assistant, texts, sseState, onOutputLine);

        var error = idle?.Error ?? assistant?.Error;
        if (error is not null || string.Equals(idle?.Outcome, "failed", StringComparison.Ordinal))
        {
            var message = $"✖ OpenCode {error?.Type ?? "error"}: {error?.Message ?? "no message"}";
            _logger.Warning("OpenCode run failed: {Error}", message);
            onOutputLine?.Invoke(StripAnsiEscapes(message));
            outputLines.Add(message);
            var errorCategory = error is null ? AgentErrorCategory.None : ClassifyError(error);
            return new AgentResult
            {
                ExitCode = ExitCodes.GeneralFailure,
                OutputLines = outputLines,
                ErrorCategory = errorCategory,
                ProviderFailure = OpenCodeQuotaText.Failure(errorCategory,
                    string.IsNullOrWhiteSpace(error?.Response?.Body) ? message : $"{message} {error.Response.Body}")
            };
        }

        if (idle is null)
        {
            // Every finished run ends with an idle message; without it the outcome cannot be told.
            const string message = "✖ OpenCode run outcome unknown: the session's messages could not be read";
            _logger.Warning("OpenCode session {SessionId}: {Error}", sessionId, message);
            onOutputLine?.Invoke(message);
            outputLines.Add(message);
            return new AgentResult { ExitCode = ExitCodes.GeneralFailure, OutputLines = outputLines };
        }

        if (string.Equals(idle.Outcome, "interrupted", StringComparison.Ordinal))
        {
            // Someone else stopped the run (a kill from another call, a server shutdown): the work is not done.
            const string message = "✖ OpenCode run was interrupted";
            onOutputLine?.Invoke(message);
            outputLines.Add(message);
            return new AgentResult { ExitCode = ExitCodes.GeneralFailure, OutputLines = outputLines };
        }

        return new AgentResult
        {
            ExitCode = ExitCodes.Success,
            OutputLines = outputLines
        };
    }

    private static List<string> ExtractAssistantTexts(SessionMessage? assistant) =>
        assistant?.Content
            .Where(c => string.Equals(c.Type, "text", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Text ?? string.Empty)
            .ToList() ?? [];

    private static List<string> BuildOutputLines(IReadOnlyList<string> texts) =>
        string.Join("\n", texts)
            .ReplaceLineEndings("\n")
            .Split('\n')
            .Select(line => StripAnsiEscapes(line))
            .ToList();

    private static void EmitNewTextItems(
        SessionMessage? assistant, IReadOnlyList<string> texts, SseCallState state, Action<string>? onOutputLine)
    {
        if (onOutputLine is null || assistant?.Id is not { } messageId)
            return;
        for (var ordinal = 0; ordinal < texts.Count; ordinal++)
        {
            if (!state.EmittedTextItems.TryAdd(SseCallState.TextItemKey(messageId, ordinal), 0))
                continue;
            foreach (var line in texts[ordinal].ReplaceLineEndings("\n").Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)))
                onOutputLine(StripAnsiEscapes(line));
        }
    }

    /// <summary>
    /// Maps an OpenCode error to a provider-side failure category. Spec 056 req 5.4: the message and the
    /// provider's response body are read for the quota codes and texts, not only the status code.
    /// </summary>
    internal static AgentErrorCategory ClassifyError(OpenCodeError error)
    {
        if (error.Type == "provider.quota"
            || OpenCodeQuotaText.IsQuota(error.Message) || OpenCodeQuotaText.IsQuota(error.Response?.Body))
            return AgentErrorCategory.ProviderQuotaExhausted;
        if (error.Type == "provider.auth")
            return AgentErrorCategory.PermanentAuthFailure;
        if (error.Type == "provider.rate-limit")
            return AgentErrorCategory.ProviderRateLimit;
        return error.Status switch
        {
            401 or 403 => AgentErrorCategory.PermanentAuthFailure,
            429 => AgentErrorCategory.ProviderRateLimit,
            500 or 502 or 503 or 529 => AgentErrorCategory.ProviderOverload,
            _ => AgentErrorCategory.None
        };
    }

    public async Task KillAsync()
    {
        // Stop every session with a call in progress (isolated calls included), plus the workspace
        // sessions and the last one used, in case a call is between requests.
        var sessions = new HashSet<string>(_mainSessions.GetMainSessionIds(), StringComparer.Ordinal);
        if (_lastKnownSessionId is { } lastKnown)
            sessions.Add(lastKnown);
        foreach (var sessionId in _activeSessions.Keys)
            sessions.Add(sessionId);

        foreach (var sessionId in sessions)
            await StopSessionTreeAsync(sessionId);
    }

    public async Task ValidateAsync(CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var client = CreateClient();
        var serverUrl = client.BaseAddress?.ToString() ?? AgentDefaults.OpenCodeBaseUrl;

        try
        {
            _logger.Debug("GET /api/info");
            using var response = await client.GetAsync("/api/info", timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                throw new InvalidOperationException(
                    $"OpenCode server at {serverUrl} returned unhealthy response: HTTP {(int)response.StatusCode} — {body[..Math.Min(body.Length, 500)]}");
            }

            if (await ReadServerVersionAsync(response, timeoutCts.Token) is null)
            {
                // v2 serves its web app for any unknown path with HTTP 200, so a 200 alone proves nothing.
                throw new InvalidOperationException(
                    $"OpenCode server at {serverUrl} is not healthy: /api/info did not return the server info (not an OpenCode v2 server?).");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // propagate caller cancellation
        }
        catch (OperationCanceledException)
        {
            _logger.Error("OpenCode server at {ServerUrl} did not respond within 10 seconds (timeout)", serverUrl); // NOSONAR S6667 — expected timeout; the message says so
            throw new InvalidOperationException(
                $"OpenCode server at {serverUrl} did not respond within 10 seconds (timeout).");
        }
        catch (HttpRequestException ex)
        {
            _logger.Error(ex, "OpenCode server at {ServerUrl} is unreachable: {Message}", serverUrl, ex.Message);
            throw new InvalidOperationException(
                $"OpenCode server at {serverUrl} is unreachable: {ex.Message}", ex);
        }
        catch (InvalidOperationException)
        {
            throw; // re-throw our own exceptions
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "OpenCode server at {ServerUrl} health check failed: {Message}", serverUrl, ex.Message);
            throw new InvalidOperationException(
                $"OpenCode server at {serverUrl} health check failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The server version of a <c>GET /api/info</c> response, or null when the body is not the v2 server info
    /// (e.g. the web app's HTML that v2 serves for unknown paths, such as v1's <c>/global/health</c>).
    /// </summary>
    internal static async Task<string?> ReadServerVersionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var info = await response.Content.ReadFromJsonAsync<ServerInfoResponse>(OpenCodeJson.JsonOptions, ct);
            return string.IsNullOrWhiteSpace(info?.Version) ? null : info.Version;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>The workspace's main conversation; the last session used when the workspace has none.</remarks>
    public Task<string?> GetLatestSessionIdAsync(WorkspacePath workspacePath, CancellationToken ct)
    {
        return Task.FromResult(_mainSessions.GetMainSession(Path.GetFullPath(workspacePath)) ?? _lastKnownSessionId);
    }

    public ValueTask DisposeAsync()
    {
        _lastKnownSessionId = null;
        _mainSessions.Clear();
        return ValueTask.CompletedTask;
    }

    // ── Internal helpers ────────────────────────────────────────────────

    /// <summary>
    /// Creates an HttpClient for the server. v2 routes need no directory header: a session's routes run in the
    /// session's directory, and location-scoped routes take <see cref="LocationQuery"/>.
    /// </summary>
    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient(AgentDefaults.OpenCodeHttpClientName);
        if (_baseUrl is not null)
            client.BaseAddress = _baseUrl;
        return client;
    }

    /// <summary>The <c>location[directory]</c> query of a location-scoped route.</summary>
    internal static string LocationQuery(string directory) =>
        "location%5Bdirectory%5D=" + Uri.EscapeDataString(directory);

    /// <summary>Reads the <c>data</c> of a v2 response; null when the body is not the expected shape.</summary>
    private static async Task<T?> ReadDataAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var envelope = await response.Content.ReadFromJsonAsync<OpenCodeData<T>>(OpenCodeJson.JsonOptions, ct);
            return envelope is null ? default : envelope.Data;
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>The newest message of <paramref name="type"/> in the session; null when there is none or the read fails.</summary>
    private async Task<SessionMessage?> GetLatestMessageAsync(string sessionId, string type, CancellationToken ct)
    {
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlCallTimeout);
        using var response = await client.GetAsync($"/api/session/{sessionId}/message?type={type}&limit=1&order=desc", timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            _logger.Warning("GET /api/session/{SessionId}/message?type={Type} returned HTTP {Status}", sessionId, type, (int)response.StatusCode);
            return null;
        }
        return (await ReadDataAsync<List<SessionMessage>>(response, timeout.Token))?.FirstOrDefault();
    }

    /// <summary>
    /// Queries the call's session and all its descendant sessions for token usage, computes the delta from last
    /// known values, logs it, and returns the delta as (TokenUsage?, decimal? Cost).
    /// Best-effort — failures return (null, null).
    /// </summary>
    /// <remarks>
    /// Usage is the sum over the call's session and all its descendant sessions, read per session as a delta,
    /// so each child session's usage is counted once, in the call during which it was spent.
    /// </remarks>
    private async Task<(TokenUsage? Usage, decimal? Cost)> CaptureSessionTokenDeltaAsync(string sessionId)
    {
        try
        {
            long deltaInput = 0, deltaOutput = 0, deltaReasoning = 0, deltaCacheRead = 0, deltaCacheWrite = 0;
            double deltaCost = 0;
            var childSessions = 0;
            var childCost = 0d;
            var any = false;
            foreach (var id in await UsageSessionIdsAsync(sessionId))
            {
                (long Input, long Output, long Reasoning, long CacheRead, long CacheWrite, double Cost)? read;
                try
                {
                    read = await ReadSessionUsageDeltaAsync(id);
                }
                catch (Exception ex)
                {
                    // A descendant can be torn down while it is read, and ReadSessionUsageDeltaAsync throws on a
                    // timeout or a connection error. Keep the deltas already read instead of losing the whole capture.
                    _logger.Debug(ex, "Failed to read the usage of session {SessionId}", id);
                    continue;
                }
                if (read is not { } delta)
                    continue;
                any = true;
                deltaInput += delta.Input;
                deltaOutput += delta.Output;
                deltaReasoning += delta.Reasoning;
                deltaCacheRead += delta.CacheRead;
                deltaCacheWrite += delta.CacheWrite;
                deltaCost += delta.Cost;
                if (id != sessionId)
                {
                    childSessions++;
                    childCost += delta.Cost;
                }
            }
            if (!any)
                return (null, null);

            var usage = new TokenUsage
            {
                InputTokens = deltaInput,
                OutputTokens = deltaOutput,
                ReasoningTokens = deltaReasoning,
                CacheReadTokens = deltaCacheRead,
                CacheWriteTokens = deltaCacheWrite
            };

            // Cost is null when OpenCode reports 0 (unknown pricing)
            decimal? cost = deltaCost > 0 ? (decimal)deltaCost : null;

            _logger.Information(
                "Session {SessionId} token delta: input={Input}, output={Output}, reasoning={Reasoning}, cache_read={CacheRead}, cache_write={CacheWrite}, total={Total}, cost=${Cost:F4}, child sessions={ChildSessions}, child_cost=${ChildCost:F4}",
                sessionId, deltaInput, deltaOutput, deltaReasoning, deltaCacheRead, deltaCacheWrite,
                usage.TotalTokens, deltaCost, childSessions, childCost);

            return (usage, cost);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to capture token delta for session {SessionId}", sessionId);
            return (null, null);
        }
    }

    /// <summary>
    /// The sessions whose usage a call reports: the call's own session first, then every descendant session
    /// (children, grandchildren, …) in breadth-first order, without duplicates.
    /// </summary>
    /// <remarks>
    /// Usage is read per session as a delta, so each child session's usage is counted once, in the call during
    /// which it was spent.
    /// </remarks>
    private async Task<IReadOnlyList<string>> UsageSessionIdsAsync(string sessionId)
    {
        var ids = new List<string>(MaxTreeSessions) { sessionId };
        var seen = new HashSet<string>(StringComparer.Ordinal) { sessionId };
        var pending = new Queue<string>([sessionId]);
        while (pending.TryDequeue(out var parent) && ids.Count < MaxTreeSessions)
        {
            IReadOnlyList<string> children = [];
            try
            {
                children = await ListChildSessionsAsync(parent, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Failed to list the child sessions of session {SessionId}", parent);
            }

            foreach (var child in children.Take(MaxTreeSessions - ids.Count))
            {
                if (!seen.Add(child))
                    continue;
                ids.Add(child);
                pending.Enqueue(child);
            }
        }
        return ids;
    }

    /// <summary>
    /// One session's usage since the last read (cumulative totals from <c>GET /api/session/:id</c> minus the totals
    /// stored at the last read), or null when the session cannot be read.
    /// </summary>
    private async Task<(long Input, long Output, long Reasoning, long CacheRead, long CacheWrite, double Cost)?> ReadSessionUsageDeltaAsync(string sessionId)
    {
        using var client = CreateClient();
        using var timeout = new CancellationTokenSource(ControlCallTimeout);
        using var response = await client.GetAsync($"/api/session/{sessionId}", timeout.Token);
        if (!response.IsSuccessStatusCode) return null;

        var session = await ReadDataAsync<SessionInfo>(response, timeout.Token);
        if (session?.Tokens is not { } t) return null;

        var current = (t.Input, t.Output, t.Reasoning, t.Cache?.Read ?? 0, t.Cache?.Write ?? 0, session.Cost);
        var last = _lastSessionTokens.TryGetValue(sessionId, out var stored) ? stored : default;
        // Store current cumulative values for next delta calculation
        _lastSessionTokens[sessionId] = current;
        return (current.Item1 - last.Input, current.Item2 - last.Output, current.Item3 - last.Reasoning,
            current.Item4 - last.CacheRead, current.Item5 - last.CacheWrite, current.Item6 - last.Cost);
    }

    /// <summary>
    /// Strips ANSI escape sequences (CSI codes, OSC sequences, color codes) from output strings.
    /// Delegates to <see cref="KiroCliLib.Core.AnsiStripper.Strip"/> with null/empty guard.
    /// </summary>
    internal static string StripAnsiEscapes(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        return KiroCliLib.Core.AnsiStripper.Strip(input);
    }

    /// <summary>
    /// Maps a file extension to its MIME type for image attachments.
    /// </summary>
    internal static string GetMimeFromExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        _ => "application/octet-stream"
    };

    // ── MCP tool call tracking ────────────────────────────────────────────

    /// <summary>
    /// Calls <c>GET /api/mcp</c> for the workspace's location and returns
    /// a <c>name → status</c> dictionary, or null on failure.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>?> GetMcpStatusAsync(string workspacePath, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            using var response = await client.GetAsync($"/api/mcp?{LocationQuery(workspacePath)}", timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Debug("GET /api/mcp returned HTTP {Status}", (int)response.StatusCode);
                return null;
            }

            var entries = await ReadDataAsync<List<McpServerEntry>>(response, timeoutCts.Token);
            if (entries is null)
            {
                _logger.Debug("GET /api/mcp returned no server list");
                return null;
            }

            return entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .GroupBy(e => e.Name!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Status?.Status ?? "", StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "GET /api/mcp failed");
            return null;
        }
    }

    /// <summary>
    /// Builds the <see cref="AgentResult.ToolCalls"/> and <see cref="AgentResult.UnavailableMcpServers"/>
    /// from the SSE call state and the MCP server status endpoint.
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, McpCallCounts>? ToolCalls, IReadOnlyDictionary<string, string>? UnavailableMcpServers)>
        BuildMcpMetricsAsync(SseCallState sseState, string workspacePath, AgentRequest request, CancellationToken ct)
    {
        // --- server names from GET /api/mcp (primary) or config-file fallback ---
        var mcpStatus = await GetMcpStatusAsync(workspacePath, ct);
        var serverNames = ResolveServerNames(mcpStatus);

        var toolCalls = BuildToolCalls(sseState, serverNames, request);
        var unavailableMcpServers = BuildUnavailableServers(mcpStatus);

        return (
            toolCalls is { Count: > 0 } ? toolCalls : null,
            unavailableMcpServers is { Count: > 0 } ? unavailableMcpServers : null
        );
    }

    private IEnumerable<string> ResolveServerNames(IReadOnlyDictionary<string, string>? mcpStatus)
    {
        if (mcpStatus is { Count: > 0 })
            return mcpStatus.Keys;

        var configNames = TryReadConfigFileServerNames(McpConfigPathOverride ?? McpConfigPath);
        if (configNames is not null)
            return configNames;

        if (mcpStatus is not null)
            return mcpStatus.Keys;

        _logger.Warning("OpenCode MCP server names unavailable; MCP calls of this invocation are not counted");
        return [];
    }

    private Dictionary<string, McpCallCounts>? BuildToolCalls(
        SseCallState sseState, IEnumerable<string> serverNames, AgentRequest request)
    {
        var names = serverNames.ToList();
        Dictionary<string, McpCallCounts>? toolCalls = null;
        foreach (var (callId, toolName) in sseState.ToolCallNames)
        {
            var key = ToolKey(toolName, names);
            if (key is null)
                continue;

            toolCalls ??= new Dictionary<string, McpCallCounts>(StringComparer.Ordinal);
            var existing = toolCalls.TryGetValue(key, out var e) ? e : new McpCallCounts();
            var delta = new McpCallCounts { Calls = 1 };

            if (sseState.ToolCallErrors.TryGetValue(callId, out var error))
                delta = delta.Add(BuildFailureDelta(key, error, request));

            toolCalls[key] = existing.Add(delta);
        }

        return toolCalls;
    }

    private McpCallCounts BuildFailureDelta(string key, string error, AgentRequest request)
    {
        var category = McpFailureClassifier.Classify(error);
        var server = McpToolKeys.ServerOf(key);
        // ToolKey always returns slash-containing keys (web/fetch, web/search, or server/tool),
        // so server.Length + 1 < key.Length is guaranteed. Guard defensively against a future
        // ToolKey variant that might return a slash-free string.
        var tool = server.Length + 1 < key.Length ? key[(server.Length + 1)..] : key;
        McpCallLog.Failed(_logger, server, tool, category, error,
            TriageSecretMasking.RunSecrets(McpSecrets, request.EnvironmentVariables));
        return category switch
        {
            McpFailureCategory.Auth => new McpCallCounts { FailedAuth = 1 },
            McpFailureCategory.Connection => new McpCallCounts { FailedConnection = 1 },
            McpFailureCategory.Other => new McpCallCounts { FailedOther = 1 },
            _ => new McpCallCounts { FailedUnknown = 1 }
        };
    }

    private Dictionary<string, string>? BuildUnavailableServers(IReadOnlyDictionary<string, string>? mcpStatus)
    {
        if (mcpStatus is null)
            return null;

        Dictionary<string, string>? unavailableMcpServers = null;
        foreach (var (name, status) in mcpStatus)
        {
            var mapped = status switch
            {
                "failed" => McpServerStatuses.Failed,
                "needs_auth" => McpServerStatuses.NeedsAuth,
                "needs_client_registration" => McpServerStatuses.NeedsAuth,
                _ => null
            };
            if (mapped is null)
                continue;

            unavailableMcpServers ??= new Dictionary<string, string>(StringComparer.Ordinal);
            unavailableMcpServers[name] = mapped;
            McpCallLog.Unavailable(_logger, name, mapped);
        }

        return unavailableMcpServers;
    }

    /// <summary>
    /// Reads the MCP server names from the provider's own config file: the keys of <c>mcp.servers</c> (v2 shape) or,
    /// in a v1-shaped file, of <c>mcp</c>. Null if the file cannot be read or parsed.
    /// Never logs the file contents (it holds MCP credentials).
    /// </summary>
    private static List<string>? TryReadConfigFileServerNames(string configPath)
    {
        try
        {
            var content = File.ReadAllText(configPath);
            var mcpObject = JsonNode.Parse(content)?["mcp"]?.AsObject();
            if (mcpObject?["servers"] is JsonObject servers)
                return servers.Select(kv => kv.Key).ToList();
            return mcpObject?.Select(kv => kv.Key).ToList();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Maps an OpenCode tool name to a <c>server/tool</c> key using the provided server names.
    /// Returns <c>web/fetch</c> for <c>webfetch</c>, <c>web/search</c> for <c>websearch</c>,
    /// or tries the server names (longest sanitized prefix first) for MCP tool calls: <c>server_tool</c> as a direct
    /// tool, <c>server.tool</c> (or <c>tools.server.tool</c>) as a call Code Mode's <c>execute</c> made.
    /// Returns null for unrecognised built-in tools.
    /// </summary>
    internal static string? ToolKey(string tool, IEnumerable<string> serverNames)
    {
        if (string.Equals(tool, "webfetch", StringComparison.Ordinal))
            return McpToolKeys.WebFetch;
        if (string.Equals(tool, "websearch", StringComparison.Ordinal))
            return McpToolKeys.WebSearch;

        var name = tool.StartsWith("tools.", StringComparison.Ordinal) ? tool["tools.".Length..] : tool;

        // Build (sanitizedName, originalName) pairs sorted by sanitized length descending (longest match wins)
        var pairs = serverNames
            .Select(serverName => (sanitized: SanitizeServerNameRegex().Replace(serverName, "_"), original: serverName))
            .OrderByDescending(p => p.sanitized.Length)
            .ToList();

        foreach (var (sanitized, original) in pairs)
        {
            foreach (var prefix in new[] { sanitized + "_", sanitized + ".", sanitized.Replace('-', '_') + "." })
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length)
                    return McpToolKeys.Of(original, name[prefix.Length..]);
            }
        }

        return null;
    }

    /// <summary>Matches characters that are not allowed in an OpenCode sanitized server name.</summary>
    [GeneratedRegex(@"[^a-zA-Z0-9_\-]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SanitizeServerNameRegex();
}
