using System.Net;
using System.Net.Http.Json;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Agent.OpenCode;

public sealed partial class OpenCodeAgentProvider
{
    /// <summary>How often the settle loop re-checks while a background job other than a subagent runs. Test seam.</summary>
    internal TimeSpan SettlePollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Interval of the diagnostics poll of running sessions and jobs. Test seam.</summary>
    internal TimeSpan StatusPollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The model each session was last given by this provider, so a resumed call switches only when it differs.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, OpenCodeModelRef?> _sessionModels = new(StringComparer.Ordinal);

    public Task EnsureSessionAsync(WorkspacePath workspacePath, CancellationToken ct)
    {
        // No-op: sessions are now created per-ExecuteAsync call based on the workspace path.
        // The opencode server manages session lifecycle internally.
        return Task.CompletedTask;
    }

    private async Task<string?> ResolveSessionIdAsync(AgentRequest request, string workspacePath, CancellationToken ct)
    {
        var model = await ResolveModelAsync(request, workspacePath, ct);
        var selection = _mainSessions.Resolve(request.ResumeSessionId, request.UseResume, workspacePath);

        // An explicit ResumeSessionId or UseResume-with-a-main-session targets a session that exists:
        // explicit session targeting (e.g. adversarial review refinement), or the workspace's main one.
        if (selection.ResumeSessionId is { } resumeSessionId)
        {
            if (string.IsNullOrEmpty(request.ResumeSessionId))
                _logger.Debug("Reusing cached session {SessionId} for workspace {WorkspacePath}",
                    resumeSessionId, workspacePath);
            await EnsureSessionModelAsync(resumeSessionId, model, ct);
            return resumeSessionId;
        }

        // Create a fresh session for this workspace (UseResume=false, or no cached session yet)
        var sessionId = await CreateIsolatedSessionAsync(workspacePath, model, ct);
        if (sessionId is not null)
        {
            // The first session in a workspace is its main conversation, which UseResume=true calls
            // reuse. Later fresh sessions are isolated calls (reviewers) and must not replace it.
            _mainSessions.TryAddMainSession(workspacePath, sessionId);
            _lastKnownSessionId = sessionId;
        }
        return sessionId;
    }

    /// <summary>
    /// The call's model with its variant: the configured provider/model, or the light tier's for a fresh session
    /// that asks for it. The route's effort is the model's variant; a light call uses the light effort when the route
    /// has one. EffortOverride (a fixed level) is not mapped: which variants exist depends on the model. With no model
    /// (<c>auto</c>) but an effort, the server's default model carries the variant; null leaves both to the server.
    /// </summary>
    private async Task<OpenCodeModelRef?> ResolveModelAsync(AgentRequest request, string workspacePath, CancellationToken ct)
    {
        var route = _route;
        var light = request.AppliesLightTier;
        var variant = light && route.LightEffort is not null ? OpenCodeModelRef.VariantOf(route.LightEffort) : route.Variant;
        var model = OpenCodeModelRef.Parse(light && route.LightModel is not null ? route.LightModel : route.Model, variant);
        if (model is not null || variant is null)
            return model;

        var defaultModel = await GetDefaultModelAsync(workspacePath, ct);
        if (defaultModel is null)
            _logger.Warning("OpenCode has no default model to apply the effort {Variant} to; the call runs without it", variant);
        return defaultModel is null ? null : defaultModel with { Variant = variant };
    }

    /// <summary>
    /// The server's default model for the workspace (<c>GET /api/model/default</c>); null when it has none or the call
    /// fails. A fresh OpenCode 2 location answers its first request with no model before it has booted, so an empty
    /// answer is asked for again a few times.
    /// </summary>
    private async Task<OpenCodeModelRef?> GetDefaultModelAsync(string workspacePath, CancellationToken ct)
    {
        try
        {
            using var client = CreateClient();
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ControlCallTimeout);
                using var response = await client.GetAsync($"/api/model/default?{LocationQuery(workspacePath)}", timeout.Token);
                if (!response.IsSuccessStatusCode)
                    return null;
                var info = await ReadDataAsync<ModelInfo>(response, timeout.Token);
                if (info is { ProviderId: { Length: > 0 } providerId, Id: { Length: > 0 } id })
                    return new OpenCodeModelRef { ProviderId = providerId, Id = id };
                if (attempt >= 4)
                    return null;
                await Task.Delay(SettlePollInterval / 2, ct);
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "GET /api/model/default failed");
            return null;
        }
    }

    /// <summary>
    /// Gives a reused session the call's model (<c>POST /api/session/:id/model</c>) unless it already has it. v2 takes
    /// the model per session, not per prompt. Best-effort: on failure the session keeps its model.
    /// </summary>
    private async Task EnsureSessionModelAsync(string sessionId, OpenCodeModelRef? model, CancellationToken ct)
    {
        if (model is null || (_sessionModels.TryGetValue(sessionId, out var current) && current == model))
            return;
        try
        {
            using var client = CreateClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ControlCallTimeout);
            using var response = await client.PostAsJsonAsync(
                $"/api/session/{sessionId}/model", new SwitchModelRequest { Model = model }, OpenCodeJson.JsonOptions, timeout.Token);
            if (response.IsSuccessStatusCode)
                _sessionModels[sessionId] = model;
            else
                _logger.Warning("Could not switch session {SessionId} to model {ProviderId}/{ModelId}: HTTP {Status}",
                    sessionId, model.ProviderId, model.Id, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not switch session {SessionId} to model {ProviderId}/{ModelId}", sessionId, model.ProviderId, model.Id);
        }
    }

    /// <summary>
    /// Creates a new session in the workspace and returns the ID without writing to shared instance fields.
    /// Used for isolated (non-resume) calls to enable safe parallel execution.
    /// </summary>
    private async Task<string?> CreateIsolatedSessionAsync(string workspacePath, OpenCodeModelRef? model, CancellationToken ct)
    {
        try
        {
            var title = Path.GetFileName(workspacePath) ?? workspacePath;

            using var client = CreateClient();
            var request = new CreateSessionRequest
            {
                Title = title,
                Location = new OpenCodeLocation { Directory = workspacePath },
                Model = model
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ControlCallTimeout);
            using var response = await client.PostAsJsonAsync("/api/session", request, OpenCodeJson.JsonOptions, timeout.Token);
            response.EnsureSuccessStatusCode();

            var session = await ReadDataAsync<SessionInfo>(response, timeout.Token);
            if (session is not null)
            {
                _logger.Debug("Created isolated session {SessionId} for workspace {WorkspacePath}",
                    session.Id, workspacePath);
                _sessionModels[session.Id] = model;
                return session.Id;
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Real cancellation — propagate
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to create isolated session for workspace {WorkspacePath}", workspacePath);
            return null;
        }
    }

    // ── Settling: the prompt returns at once; wait for the session and its background work ──────────

    /// <summary>
    /// Waits until the call's session has run its prompt and it and everything it started have stopped: subagents run
    /// as background jobs in child sessions, and each one that finishes wakes the parent for another round. The call
    /// must not return while any of them can still edit the workspace.
    /// </summary>
    /// <remarks>
    /// Race-free order: a subagent job turns <c>completed</c> only after its result is in the parent's inbox, and the
    /// parent starts running before the item leaves the inbox. So after the session is idle, no job of the tree runs,
    /// the inbox is empty and the session's run start did not move, nothing can wake it any more.
    /// </remarks>
    private async Task SettleAsync(string sessionId, long promptTime, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await WaitForSessionAsync(sessionId, ct);

            var before = await GetSessionAsync(sessionId, ct);

            var running = await GetRunningJobsAsync(sessionId, ct);
            if (running is { Count: > 0 })
            {
                _logger.Debug("Session {SessionId} is idle but {Count} background job(s) still run: {Jobs}",
                    sessionId, running.Count, string.Join(", ", running.Select(j => $"{j.Kind}:{j.Title}")));
                await WaitForJobsAsync(running, ct);
                continue;
            }

            if (await HasInboxItemsAsync(sessionId, ct))
            {
                await Task.Delay(SettlePollInterval / 4, ct);
                continue;
            }

            // A child can run again without a job (a follow-up joins its run), and so can a child's child.
            if (await WaitForBusySessionsInTreeAsync(sessionId, ct))
                continue;

            var after = await GetSessionAsync(sessionId, ct);
            if (before is null || after is null)
                return; // the session cannot be read: nothing more to wait for that can be told
            if (after.Time?.Busy != before.Time?.Busy || !HasRunSince(after, promptTime))
            {
                await Task.Delay(SettlePollInterval / 4, ct);
                continue;
            }

            return;
        }
    }

    /// <summary>Waits for any running session in the call's tree; true when one was found and waited for.</summary>
    private async Task<bool> WaitForBusySessionsInTreeAsync(string sessionId, CancellationToken ct)
    {
        var busy = await GetBusySessionsInTreeAsync(sessionId, ct);
        if (busy.Count == 0)
            return false;
        foreach (var busySession in busy)
            await WaitForSessionAsync(busySession, ct);
        return true;
    }

    /// <summary>
    /// True when a run ended at or after the prompt and none runs now. (A prompt steered into a run that was already
    /// going is answered by that run, which started before the prompt.)
    /// </summary>
    private static bool HasRunSince(SessionInfo session, long promptTime) =>
        session.Time is { Idle: { } idle } times && idle >= promptTime && (times.Busy is not { } busy || idle >= busy);

    /// <summary>
    /// Waits until the session's agent stops (<c>POST /api/experimental/session/:id/wait</c>, which returns at once
    /// when it is idle). Should the experimental route be gone, polls the running sessions instead.
    /// </summary>
    private async Task WaitForSessionAsync(string sessionId, CancellationToken ct)
    {
        using (var client = CreateClient())
        using (var response = await client.PostAsync($"/api/experimental/session/{sessionId}/wait", null, ct))
        {
            if (response.IsSuccessStatusCode)
                return;
            if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.ServiceUnavailable))
                response.EnsureSuccessStatusCode();
            _logger.Debug("Wait route for session {SessionId} answered HTTP {Status}; polling instead", sessionId, (int)response.StatusCode);
        }

        while (await IsSessionActiveAsync(sessionId, ct))
            await Task.Delay(SettlePollInterval, ct);
    }

    /// <summary>Waits for subagents' child sessions; other background jobs (a backgrounded shell, …) are re-checked after a pause.</summary>
    private async Task WaitForJobsAsync(IReadOnlyList<JobInfo> jobs, CancellationToken ct)
    {
        var children = jobs.Where(j => j.ChildSessionId is { Length: > 0 }).Select(j => j.ChildSessionId!).Distinct(StringComparer.Ordinal).ToList();
        foreach (var child in children)
            await WaitForSessionAsync(child, ct);
        if (children.Count < jobs.Count)
            await Task.Delay(SettlePollInterval, ct);
    }

    /// <summary>The session (<c>GET /api/session/:id</c>); null when it cannot be read.</summary>
    private async Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct)
    {
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlCallTimeout);
        using var response = await client.GetAsync($"/api/session/{sessionId}", timeout.Token);
        return response.IsSuccessStatusCode ? await ReadDataAsync<SessionInfo>(response, timeout.Token) : null;
    }

    /// <summary>
    /// The running background jobs of the session and its child sessions
    /// (<c>GET /api/experimental/job?sessionID=…&amp;descendants=true&amp;status=running</c>); null when the route fails.
    /// </summary>
    private async Task<IReadOnlyList<JobInfo>?> GetRunningJobsAsync(string sessionId, CancellationToken ct)
    {
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlCallTimeout);
        using var response = await client.GetAsync(
            $"/api/experimental/job?sessionID={Uri.EscapeDataString(sessionId)}&descendants=true&status=running", timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            _logger.Debug("GET /api/experimental/job returned HTTP {Status}", (int)response.StatusCode);
            return null;
        }
        return await ReadDataAsync<List<JobInfo>>(response, timeout.Token);
    }

    /// <summary>True when the session's inbox holds an item not yet delivered (a queued prompt or a subagent's result).</summary>
    private async Task<bool> HasInboxItemsAsync(string sessionId, CancellationToken ct)
    {
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlCallTimeout);
        using var response = await client.GetAsync($"/api/session/{sessionId}/inbox", timeout.Token);
        if (!response.IsSuccessStatusCode)
            return false;
        return (await ReadDataAsync<List<System.Text.Json.JsonElement>>(response, timeout.Token)) is { Count: > 0 };
    }

    /// <summary>True when the session's agent runs right now (<c>GET /api/session/active</c>).</summary>
    private async Task<bool> IsSessionActiveAsync(string sessionId, CancellationToken ct) =>
        (await GetActiveSessionsAsync(ct))?.ContainsKey(sessionId) == true;

    /// <summary>
    /// The sessions of the call's tree (the session and its descendants) that run right now; the tree is listed only
    /// when anything runs.
    /// </summary>
    private async Task<IReadOnlyList<string>> GetBusySessionsInTreeAsync(string sessionId, CancellationToken ct)
    {
        var active = await GetActiveSessionsAsync(ct);
        if (active is not { Count: > 0 })
            return [];
        if (active.ContainsKey(sessionId))
            return [sessionId];

        var busy = new List<string>();
        var pending = new Queue<string>([sessionId]);
        var seen = new HashSet<string>(StringComparer.Ordinal) { sessionId };
        while (pending.TryDequeue(out var parent) && seen.Count <= MaxTreeSessions)
        {
            foreach (var child in await ListChildSessionsAsync(parent, ct))
            {
                if (!seen.Add(child))
                    continue;
                if (active.ContainsKey(child))
                    busy.Add(child);
                pending.Enqueue(child);
            }
        }
        return busy;
    }

    /// <summary>Bound on the sessions one call's tree is searched through.</summary>
    private const int MaxTreeSessions = 200;

    /// <summary>The IDs of the session's direct children (<c>GET /api/session?parentID=…</c>); empty when the route fails.</summary>
    private async Task<IReadOnlyList<string>> ListChildSessionsAsync(string sessionId, CancellationToken ct)
    {
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlCallTimeout);
        using var response = await client.GetAsync($"/api/session?parentID={Uri.EscapeDataString(sessionId)}&limit={MaxTreeSessions}", timeout.Token);
        if (!response.IsSuccessStatusCode)
            return [];
        return (await ReadDataAsync<List<SessionInfo>>(response, timeout.Token))?.Select(s => s.Id).ToList() ?? [];
    }

    /// <summary>The sessions running right now, by ID; null when the route fails.</summary>
    private async Task<IReadOnlyDictionary<string, System.Text.Json.JsonElement>?> GetActiveSessionsAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ControlCallTimeout);
        using var response = await client.GetAsync("/api/session/active", timeout.Token);
        return response.IsSuccessStatusCode
            ? await ReadDataAsync<Dictionary<string, System.Text.Json.JsonElement>>(response, timeout.Token)
            : null;
    }

    /// <summary>
    /// Stops a session and everything it started, best-effort: interrupts the session, cancels its running background
    /// jobs (a subagent goes on after its parent is interrupted, and would edit the workspace while the pipeline moves
    /// on), then interrupts the session again, in case a cancelled subagent's result woke it.
    /// </summary>
    private async Task StopSessionTreeAsync(string sessionId)
    {
        await InterruptBestEffortAsync(sessionId);
        try
        {
            using var timeout = new CancellationTokenSource(ControlCallTimeout);
            var jobs = await GetRunningJobsAsync(sessionId, timeout.Token);
            if (jobs is not { Count: > 0 })
                return;

            using var client = CreateClient();
            foreach (var job in jobs.Where(j => !string.IsNullOrEmpty(j.Id)))
            {
                _logger.Debug("POST /api/experimental/job/{JobId}/cancel ({Kind} of session {SessionId})", job.Id, job.Kind, sessionId);
                using var response = await client.PostAsync($"/api/experimental/job/{Uri.EscapeDataString(job.Id!)}/cancel", null, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Best-effort cancel of the background jobs of session {SessionId} failed", sessionId);
        }
        await InterruptBestEffortAsync(sessionId);
    }

    private async Task InterruptBestEffortAsync(string sessionId)
    {
        try
        {
            using var client = CreateClient();
            using var timeout = new CancellationTokenSource(ControlCallTimeout);
            _logger.Debug("POST /api/session/{SessionId}/interrupt", sessionId);
            using var response = await client.PostAsync($"/api/session/{sessionId}/interrupt", null, timeout.Token);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Best-effort interrupt failed for session {SessionId}", sessionId);
        }
    }

    // ── Diagnostics: running sessions and the call's background jobs ─────────────────

    /// <summary>
    /// Background loop that refreshes a human-readable summary of the server's running sessions and the call's
    /// background jobs (subagents, backgrounded shells) every <see cref="StatusPollInterval"/>, for the stall monitor.
    /// </summary>
    private Task PollAllSessionStatusesAsync(SseCallState state, CancellationToken ct) =>
        PollAllSessionStatusesAsync(state, initialDelay: TimeSpan.FromSeconds(2), ct);

    private async Task PollAllSessionStatusesAsync(SseCallState? state, TimeSpan initialDelay, CancellationToken ct)
    {
        // Small initial delay to let the session start
        try { await Task.Delay(initialDelay, ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TryRefreshAllSessionStatusSummaryAsync(state?.RootSessionId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable S108 // Intentional: diagnostic polling is best-effort; failures must not affect agent execution.
            catch
            {
                // Intentional: diagnostic polling is best-effort; failures must not affect agent execution.
            }
#pragma warning restore S108

            try { await Task.Delay(StatusPollInterval, ct); } catch (OperationCanceledException) { break; }
        }
    }

    // Test seams — accessible to CodingAgent.Agent.UnitTests via InternalsVisibleTo

    /// <summary>Exposes TryRefreshAllSessionStatusSummaryAsync for unit testing.</summary>
    internal Task TryRefreshAllSessionStatusSummaryAsyncForTest(CancellationToken ct, string? rootSessionId = null) =>
        TryRefreshAllSessionStatusSummaryAsync(rootSessionId, ct);

    /// <summary>Exposes PollAllSessionStatusesAsync for unit testing with a configurable initial delay.</summary>
    internal Task PollAllSessionStatusesAsyncForTest(TimeSpan initialDelay, CancellationToken ct) =>
        PollAllSessionStatusesAsync(null, initialDelay, ct);

    /// <summary>Exposes _allSessionsSummary for unit testing.</summary>
    internal string? AllSessionsSummaryForTest => _allSessionsSummary;

    private async Task TryRefreshAllSessionStatusSummaryAsync(string? rootSessionId, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        var active = await GetActiveSessionsAsync(timeoutCts.Token);
        var jobs = rootSessionId is null ? null : await GetRunningJobsAsync(rootSessionId, timeoutCts.Token);
        _allSessionsSummary = BuildSessionStatusSummary(active, jobs);
    }

    /// <summary>
    /// <c>"2 running, background jobs: subagent "Map auth flow", shell "npm test""</c>; null when nothing runs.
    /// </summary>
    internal static string? BuildSessionStatusSummary(
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? active, IReadOnlyList<JobInfo>? jobs)
    {
        var parts = new List<string>();
        if (active is { Count: > 0 })
            parts.Add($"{active.Count} running");
        if (jobs is { Count: > 0 })
        {
            var listed = jobs.Take(3).Select(j => string.IsNullOrEmpty(j.Title) ? j.Kind ?? "job" : $"{j.Kind} \"{j.Title}\"");
            parts.Add($"background jobs: {string.Join(", ", listed)}{(jobs.Count > 3 ? $" (+{jobs.Count - 3} more)" : "")}");
        }
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }
}
