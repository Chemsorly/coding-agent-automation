using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CodingAgent.Pipeline;
using KiroCliLib.Core;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent.KiroCli;

/// <summary>
/// Agent provider that delegates to the existing KiroCliLib via IKiroCliOrchestrator.
/// Follows the same invocation pattern as KiroExecutionService.
/// The agent provider does NOT construct prompts — it receives pre-built prompts from the orchestrator.
/// </summary>
/// <remarks>
/// Sessions: the first session started in a workspace is its main conversation. <c>UseResume</c>
/// continues it by ID, never with <c>--resume</c>, which picks the newest session in the directory:
/// after an isolated reviewer, the reviewer's.
/// </remarks>
public partial class KiroCliAgentProvider : IAgentProvider
{
    private readonly IKiroCliOrchestrator _orchestrator;
    private readonly ILogger _logger;
    private readonly string? _model;
    private readonly AgentEffortLevel _effort;
    private readonly string? _lightModel;
    private readonly AgentEffortLevel? _lightEffort;
    private readonly string _executablePath;
    private readonly string? _agentName;
    private readonly IProcessStarter _processStarter;
    private readonly ConcurrentDictionary<string, byte> _establishedSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkspaceSessionRegistry _mainSessions = new();
    private readonly ConcurrentDictionary<IKiroCliOrchestrator, byte> _activeOrchestrators = new();
    private long _lastRunEndedTicks;

    internal const string WarmUpPrompt =
        "Briefly describe the project structure of this workspace. Do not make any changes.";

    /// <summary>Bounds the warm-up prompt, which runs outside any request timeout.</summary>
    internal static readonly TimeSpan WarmUpTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Bounds the session list, which runs after main-conversation runs.</summary>
    internal static readonly TimeSpan SessionListTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Bounds each login and health check (<c>whoami</c>, <c>doctor</c>) at the start of a run.</summary>
    internal static readonly TimeSpan CliCheckTimeout = TimeSpan.FromSeconds(60);

    public AgentProviderType ProviderType => AgentProviderType.KiroCli;

    /// <inheritdoc />
    public string McpConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kiro", "settings", "mcp.json");

    /// <inheritdoc />
    public bool SupportsParallelExecution => true;

    /// <inheritdoc />
    public IReadOnlyList<string> PipelineInjectedPaths { get; } = [".kiro"];

    /// <inheritdoc />
    public bool SupportsVisionInput => !AgentModelCapabilities.IsTextOnlyModel(_model);

    /// <summary>The model configured for this agent provider, or null/auto for default.</summary>
    public string? Model => _model;

    /// <summary>The effort level configured for this agent provider.</summary>
    public AgentEffortLevel Effort => _effort;

    /// <inheritdoc />
    public string? LightModel => _lightModel;

    /// <summary>The effort of an isolated call that applies the light tier; null when the route sets none.</summary>
    public AgentEffortLevel? LightEffort => _lightEffort;

    public KiroCliAgentProvider(IKiroCliOrchestrator orchestrator, ILogger? logger = null, string? model = null, string executablePath = AgentDefaults.KiroCliPath, AgentEffortLevel effort = AgentEffortLevel.High, string? agentName = null, string? lightModel = null, AgentEffortLevel? lightEffort = null)
        : this(orchestrator, logger, model, executablePath, effort, null, agentName, lightModel, lightEffort)
    {
    }

    internal KiroCliAgentProvider( // NOSONAR S107 — test seam; the public constructor delegates here
        IKiroCliOrchestrator orchestrator, ILogger? logger, string? model, string executablePath, AgentEffortLevel effort,
        IProcessStarter? processStarter, string? agentName = null, string? lightModel = null, AgentEffortLevel? lightEffort = null)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(executablePath);
        _orchestrator = orchestrator;
        _logger = logger ?? Log.Logger;
        _model = model;
        _effort = effort;
        _lightModel = lightModel;
        _lightEffort = lightEffort;
        _executablePath = executablePath;
        _agentName = agentName;
        _processStarter = processStarter ?? new DefaultProcessStarter();
        CreateEphemeralOrchestratorWith = config => new KiroCliOrchestrator(config, _logger);
    }

    /// <summary>Creates the orchestrator for an isolated call; tests replace it.</summary>
    internal Func<KiroCliLib.Configuration.Configuration, IKiroCliOrchestrator> CreateEphemeralOrchestratorWith { get; init; }

    /// <summary>Where kiro-cli writes its session files, read for the context peak; tests replace it.</summary>
    internal string SessionsDirectory { get; init; } = KiroSessionContext.SessionsDirectory();

    /// <summary>The current time; tests replace it.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// The context peak and window of the call that started at <paramref name="since"/>, from kiro-cli's session
    /// files; null when they do not say (no file, another format, the server sent no share, or parallel calls
    /// whose sessions cannot be told apart). Never throws: the call has already finished.
    /// </summary>
    /// <param name="workspacePath">The workspace as an absolute path: kiro-cli records its absolute working directory.</param>
    /// <param name="sessionId">The session the call resumed, when known.</param>
    private AgentUsageDetails? ReadContextUsage(string workspacePath, string? sessionId, DateTimeOffset since)
    {
        try
        {
            if (KiroSessionContext.Read(SessionsDirectory, workspacePath, since, sessionId) is not { } reading)
                return null;
            _logger.Debug("kiro-cli context peak {PeakContextTokens} of {ContextWindowTokens} tokens",
                reading.PeakTokens, reading.WindowTokens);
            return new AgentUsageDetails
            {
                PeakContextTokens = reading.PeakTokens,
                ContextWindowTokens = reading.WindowTokens
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Debug(ex, "Could not read kiro-cli session files in {SessionsDirectory}", SessionsDirectory);
            return null;
        }
    }

    /// <summary>
    /// The run settings for this provider's orchestrators: the CLI path, and the model, effort and agent
    /// that every run passes as flags. A blank or <c>auto</c> model, <c>Auto</c> effort and a blank or
    /// <c>default</c> agent are left out.
    /// </summary>
    public static KiroCliLib.Configuration.Configuration CreateRunConfiguration(
        string executablePath, string? model, string? agentName, AgentEffortLevel effort = AgentEffortLevel.Auto) => new()
        {
            KiroCliPath = executablePath,
            UseWsl = OperatingSystem.IsWindows(),
            Model = string.IsNullOrWhiteSpace(model) || model.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : model.Trim(),
            AgentName = IsNoAgentChosen(agentName) ? null : agentName!.Trim(),
            Effort = ToKiroEffort(effort)
        };

    /// <summary>
    /// When Kiro's quota resets: 00:00 UTC on the 1st of the UTC month after <paramref name="now"/>.
    /// Kiro bills by calendar month; plan credits reset at 00:00 UTC on the 1st
    /// (<see href="https://kiro.dev/docs/billing/related-questions/">Kiro billing</see>).
    /// </summary>
    internal static DateTimeOffset NextMonthlyReset(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
    }

    /// <summary>
    /// Whether an agent name setting means "the CLI's own agent". The provider form pre-filled
    /// <c>default</c>, which was not passed to the CLI until kiro-cli 2.29 support; that CLI knows no
    /// agent of that name and refuses every run (<c>Mode 'default' not found</c>), so a stored
    /// <c>default</c> is treated as no choice.
    /// </summary>
    internal static bool IsNoAgentChosen(string? agentName) =>
        string.IsNullOrWhiteSpace(agentName) || agentName.Trim().Equals("default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The <c>--effort</c> value for a level. kiro-cli 2.29 has no <c>xhigh</c> (it accepts low, medium,
    /// high and max), so <see cref="AgentEffortLevel.XHigh"/> runs at <c>high</c> rather than overspend
    /// at <c>max</c>.
    /// </summary>
    public static string? ToKiroEffort(AgentEffortLevel effort) =>
        effort == AgentEffortLevel.XHigh ? AgentEffortLevel.High.ToCliValue() : effort.ToCliValue();

    /// <inheritdoc />
    public async Task EnsureSessionAsync(WorkspacePath workspacePath, CancellationToken ct)
    {
        var normalizedPath = Path.GetFullPath(workspacePath);

        if (_establishedSessions.ContainsKey(normalizedPath))
            return;

        try
        {
            var warmUpLines = new List<string>();
            var exitCode = await TimeoutHelper.ExecuteWithTimeoutAsync(
                WarmUpTimeout,
                linkedCt => _orchestrator.ExecutePromptAsync(WarmUpPrompt, workspacePath, useResume: false, linkedCt,
                    onOutputLine: line => { warmUpLines.Add(AnsiStripper.Strip(line)); return Task.CompletedTask; }),
                () => Task.FromResult(ExitCodes.Timeout),
                ct);

            if (exitCode != ExitCodes.Success)
            {
                if (_orchestrator.LastRunRejectedConfiguration)
                {
                    var lastLine = warmUpLines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "no output";
                    throw new ProviderUnavailableException(AgentErrorCategory.ProviderMisconfigured,
                        $"kiro-cli refused its configuration: {lastLine}");
                }

                _logger.Warning("Warm-up prompt exited with code {ExitCode} for workspace {WorkspacePath}; session not established",
                    exitCode, normalizedPath);
                return;
            }

            _establishedSessions[normalizedPath] = 0;
            if (!_mainSessions.HasMainSession(normalizedPath))
                await TrackMainSessionAsync(workspacePath, normalizedPath, replace: false, ct);
            _logger.Information("Session established via warm-up prompt for workspace {WorkspacePath}", normalizedPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ProviderUnavailableException)
        {
            _logger.Warning(ex, "Warm-up prompt failed for workspace {WorkspacePath}; session not established", normalizedPath);
        }
    }

    /// <summary>
    /// Health of the most recently active run, including isolated calls on their own orchestrators;
    /// the shared orchestrator's when nothing runs.
    /// </summary>
    public AgentHealthStatus GetHealthStatus()
    {
        // A live process wins over one that has just exited and is still being cleaned up, which
        // would otherwise read as a dead agent to every parallel call's stall monitor.
        var orchestrator = _activeOrchestrators.Keys
            .Where(o => o.IsExecuting)
            .OrderByDescending(o => o.IsActiveProcessAlive == true)
            .ThenByDescending(o => o.LastOutputTime ?? DateTime.MinValue)
            .FirstOrDefault() ?? _orchestrator;

        // Between runs, e.g. while a call reads the session list after its run, the last run's end
        // counts as output; without it the stall monitor measures from the pipeline run's start.
        var lastOutput = orchestrator.LastOutputTime;
        var lastRunEnded = Interlocked.Read(ref _lastRunEndedTicks);
        if (lastOutput is null && !orchestrator.IsExecuting && lastRunEnded != 0)
            lastOutput = new DateTime(lastRunEnded, DateTimeKind.Utc);

        return new AgentHealthStatus
        {
            IsExecuting = orchestrator.IsExecuting,
            ProcessId = orchestrator.ActiveProcessId,
            IsProcessAlive = orchestrator.IsActiveProcessAlive,
            LastOutputTime = lastOutput
        };
    }

    public async Task<AgentResult> ExecuteAsync(
        AgentRequest request, CancellationToken ct, Action<string>? onOutputLine = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var normalizedPath = Path.GetFullPath(request.WorkspacePath);
        var (resumeSessionId, onMainConversation) =
            _mainSessions.Resolve(request.ResumeSessionId, request.UseResume, normalizedPath);
        var outputLines = new List<string>();
        var callStart = DateTimeOffset.UtcNow;

        // For isolated (non-resume) calls, create an ephemeral orchestrator with its own
        // process slot. This enables concurrent execution — each parallel review agent gets
        // its own kiro-cli process without conflicting on the shared _orchestrator's single
        // _activeProcess field. Resume calls must use the shared orchestrator to maintain
        // session continuity.
        var isIsolatedCall = !request.UseResume && resumeSessionId is null;
        var orchestrator = isIsolatedCall ? CreateEphemeralOrchestrator(request.EffortOverride, request.AppliesLightTier) : _orchestrator;
        _activeOrchestrators[orchestrator] = 0;

        try
        {
            var result = await TimeoutHelper.ExecuteWithTimeoutAsync(
                request.Timeout,
                async linkedCt =>
                {
                    try
                    {
                        var exitCode = await orchestrator.ExecutePromptAsync(
                            request.Prompt,
                            request.WorkspacePath,
                            useResume: false,
                            linkedCt,
                            onOutputLine: line =>
                            {
                                var clean = AnsiStripper.Strip(line);
                                outputLines.Add(clean);
                                onOutputLine?.Invoke(clean);
                                return Task.CompletedTask;
                            },
                            resumeSessionId: resumeSessionId,
                            environmentVariables: request.EnvironmentVariables);

                        return new AgentResult
                        {
                            ExitCode = exitCode,
                            OutputLines = outputLines.AsReadOnly(),
                            ErrorCategory = ToErrorCategory(orchestrator),
                            ProviderFailure = orchestrator.LastRunQuotaExhausted is { } quotaLine
                                ? new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, NextMonthlyReset(Time.GetUtcNow()), quotaLine)
                                : null,
                            ToolCalls = ToToolCalls(orchestrator.LastRunToolCalls),
                            UsageDetails = ReadContextUsage(normalizedPath, resumeSessionId, callStart)
                        };
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _lastRunEndedTicks, DateTime.UtcNow.Ticks);
                    }
                },
                () =>
                {
                    _logger.Warning("Agent execution timed out after {Timeout}", request.Timeout);
                    return Task.FromResult(new AgentResult { ExitCode = ExitCodes.Timeout, OutputLines = outputLines.AsReadOnly(), ToolCalls = ToToolCalls(orchestrator.LastRunToolCalls), UsageDetails = ReadContextUsage(normalizedPath, resumeSessionId, callStart) });
                },
                ct);

            if (result.ToolCalls is not null)
                LogUnknownToolFailures(result.ToolCalls);

            await TrackSessionAfterRunAsync(onMainConversation, resumeSessionId, orchestrator, request, normalizedPath, ct);
            return result;
        }
        finally
        {
            _activeOrchestrators.TryRemove(orchestrator, out _);
            if (isIsolatedCall && orchestrator is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private void LogUnknownToolFailures(IReadOnlyDictionary<string, McpCallCounts> toolCalls)
    {
        foreach (var (key, counts) in toolCalls)
        {
            var slash = key.IndexOf('/');
            var server = slash >= 0 ? key[..slash] : key;
            var tool = slash >= 0 ? key[(slash + 1)..] : string.Empty;
            for (var i = 0; i < counts.FailedUnknown; i++)
                McpCallLog.Failed(_logger, server, tool, McpFailureCategory.Unknown, null, null);
        }
    }

    private Task TrackSessionAfterRunAsync(
        bool onMainConversation,
        string? resumeSessionId,
        IKiroCliOrchestrator orchestrator,
        AgentRequest request,
        string normalizedPath,
        CancellationToken ct)
    {
        // A main-conversation run without an ID started a new session, which becomes the main one
        // unless another call got there first. One whose ID could not be loaded ran in a fresh
        // session, which replaces it. Any other run continued the known main session: the newest
        // listed session may then be an isolated call's, so the list is not asked.
        if (onMainConversation && resumeSessionId is null)
            return TrackMainSessionAsync(request.WorkspacePath, normalizedPath, replace: false, ct);

        if (onMainConversation && orchestrator.LastRunStartedFreshSession)
            return TrackMainSessionAsync(request.WorkspacePath, normalizedPath, replace: true, ct);

        return Task.CompletedTask;
    }

    /// <summary>
    /// The category of the last call (spec 056 req 5.2): a refused configuration, the monthly usage or overage limit,
    /// throttling, or nothing known.
    /// </summary>
    private static AgentErrorCategory ToErrorCategory(IKiroCliOrchestrator orchestrator)
    {
        if (orchestrator.LastRunRejectedConfiguration)
            return AgentErrorCategory.ProviderMisconfigured;
        if (orchestrator.LastRunQuotaExhausted is not null)
            return AgentErrorCategory.ProviderQuotaExhausted;
        return orchestrator.LastRunRateLimited ? AgentErrorCategory.ProviderRateLimit : AgentErrorCategory.None;
    }

    private static Dictionary<string, McpCallCounts>? ToToolCalls(
        IReadOnlyDictionary<string, KiroToolCallCount>? toolCounts)
    {
        if (toolCounts is null || toolCounts.Count == 0) return null;
        return toolCounts.ToDictionary(
            kvp => kvp.Key,
            kvp => new McpCallCounts { Calls = kvp.Value.Calls, FailedUnknown = kvp.Value.Failed });
    }

    /// <summary>
    /// Remembers the newest session the CLI lists as the workspace's main conversation: kept only
    /// when none is known, or replaced after a resumed run started a fresh session instead.
    /// </summary>
    private async Task TrackMainSessionAsync(string workspacePath, string normalizedPath, bool replace, CancellationToken ct)
    {
        if (await QueryNewestSessionIdAsync(workspacePath, ct) is not { } sessionId)
            return;
        if (replace)
            _mainSessions.ReplaceMainSession(normalizedPath, sessionId);
        else
            _mainSessions.TryAddMainSession(normalizedPath, sessionId);
    }

    /// <summary>
    /// Creates a lightweight orchestrator instance with its own process slot.
    /// Used for isolated (non-resume) calls to enable parallel execution.
    /// </summary>
    private IKiroCliOrchestrator CreateEphemeralOrchestrator(AgentEffortLevel? effortOverride = null, bool lightCall = false)
    {
        var effectiveEffort = effortOverride ?? (lightCall ? _lightEffort : null) ?? _effort;
        var config = CreateRunConfiguration(
            _executablePath, lightCall && _lightModel is not null ? _lightModel : _model, _agentName, effectiveEffort);
        _logger.Debug("Creating ephemeral orchestrator (path={KiroCliPath}, wsl={UseWsl})", _executablePath, config.UseWsl);
        return CreateEphemeralOrchestratorWith(config);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Checks the login first: <c>doctor --all --strict</c> exits 0 even when signed out, and every run
    /// would then wait about 10 minutes on a device login.
    /// </remarks>
    public async Task ValidateAsync(CancellationToken ct)
    {
        await RunCliCheckAsync("whoami", "kiro-cli is not logged in", signedOutPausesCredential: true, ct);
        await RunCliCheckAsync("doctor --all --strict", "kiro-cli doctor failed", signedOutPausesCredential: false, ct);
    }

    private async Task RunCliCheckAsync(string arguments, string failure, bool signedOutPausesCredential, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = _executablePath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        ChildProcessEnvironment.StripTelemetry(psi);

        using var process = _processStarter.Start(psi);
        if (process is null)
        {
            _logger.Error("Failed to start kiro-cli {Arguments} process", arguments);
            throw new InvalidOperationException($"Failed to start kiro-cli {arguments} process");
        }

        string stdout, stderr;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CliCheckTimeout);
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            stdout = await stdoutTask;
            stderr = await stderrTask;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{failure}: kiro-cli {arguments} did not finish within {CliCheckTimeout.TotalSeconds:0} s");
        }
        finally
        {
            StopIfRunning(process);
        }

        if (process.ExitCode != 0)
        {
            var details = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
            if (signedOutPausesCredential && IsSignedOut(stdout, stderr))
            {
                _logger.Error("kiro-cli is not logged in: {Details}", details);
                throw new ProviderCredentialMissingException(AgentCredentials.Kiro, $"{failure}: {details}");
            }
            _logger.Error("kiro-cli {Arguments} exited with code {ExitCode}. {Details}", arguments, process.ExitCode, details);
            throw new InvalidOperationException(
                $"{failure}: kiro-cli {arguments} exited with code {process.ExitCode}. {details}");
        }
    }

    /// <summary>True when kiro-cli's own output says the credential is signed out.</summary>
    internal static bool IsSignedOut(string stdout, string stderr) =>
        stdout.Contains(NotLoggedInText, StringComparison.OrdinalIgnoreCase)
        || stderr.Contains(NotLoggedInText, StringComparison.OrdinalIgnoreCase);

    private const string NotLoggedInText = "not logged in";

    /// <inheritdoc />
    /// <remarks>
    /// The workspace's main conversation when this provider tracks one; otherwise the newest session
    /// the CLI lists for the workspace.
    /// </remarks>
    public Task<string?> GetLatestSessionIdAsync(WorkspacePath workspacePath, CancellationToken ct)
    {
        return _mainSessions.GetMainSession(Path.GetFullPath(workspacePath)) is { } mainSessionId
            ? Task.FromResult<string?>(mainSessionId)
            : QueryNewestSessionIdAsync(workspacePath, ct);
    }

    private async Task<string?> QueryNewestSessionIdAsync(string workspacePath, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = _executablePath,
                // Same engine as the runs, so the list holds the sessions they created. The plain
                // list goes to stderr in a display format; the JSON one goes to stdout.
                Arguments = $"chat {ProcessWrapper.AgentEngineArgument} --list-sessions --format json",
                WorkingDirectory = workspacePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            ChildProcessEnvironment.StripTelemetry(psi);

            using var process = _processStarter.Start(psi);
            if (process == null) return null;

            string stdout;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SessionListTimeout);
            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                stdout = await stdoutTask;
                await stderrTask;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _logger.Warning(ex, "kiro-cli --list-sessions did not finish within {Timeout} for {WorkspacePath}",
                    SessionListTimeout, workspacePath);
                return null;
            }
            finally
            {
                StopIfRunning(process);
            }

            var id = ParseLatestSessionId(stdout);
            if (id is not null)
                _logger.Debug("Captured latest session ID: {SessionId}", id);
            else
                _logger.Debug("No session ID found in --list-sessions output for {WorkspacePath}", workspacePath);
            return id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Failed to retrieve session ID for workspace {WorkspacePath}", workspacePath);
            return null;
        }
    }

    /// <summary>Kills a CLI check left running by a cancellation or timeout, with anything it started.</summary>
    private void StopIfRunning(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.Debug(ex, "Could not stop kiro-cli process");
        }
    }

    /// <summary>
    /// The newest session in <c>kiro-cli chat --list-sessions --format json</c> output, which lists
    /// sessions newest first: <c>[{"cwd": "…", "sessions": [{"sessionId": "…", "updatedAt": "…"}]}]</c>.
    /// A later entry wins only with a newer <c>updatedAt</c>. Null when no session is listed or the
    /// output is not that JSON.
    /// </summary>
    internal static string? ParseLatestSessionId(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            string? latestId = null;
            DateTimeOffset? latestUpdatedAt = null;
            foreach (var session in document.RootElement.EnumerateArray().SelectMany(ListedSessions))
            {
                if (!TryReadSession(session, out var id, out var updatedAt))
                    continue;
                if (latestId is null || updatedAt > latestUpdatedAt)
                {
                    latestId = id;
                    latestUpdatedAt = updatedAt;
                }
            }
            return latestId;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<JsonElement> ListedSessions(JsonElement envelope) =>
        envelope.ValueKind == JsonValueKind.Object
        && envelope.TryGetProperty("sessions", out var sessions)
        && sessions.ValueKind == JsonValueKind.Array
            ? sessions.EnumerateArray()
            : [];

    private static bool TryReadSession(JsonElement session, out string id, out DateTimeOffset? updatedAt)
    {
        id = string.Empty;
        updatedAt = null;
        if (session.ValueKind != JsonValueKind.Object
            || !session.TryGetProperty("sessionId", out var idElement)
            || idElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(idElement.GetString()))
            return false;

        id = idElement.GetString()!;
        if (session.TryGetProperty("updatedAt", out var updatedElement)
            && updatedElement.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(updatedElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            updatedAt = parsed;
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Kills the shared orchestrator's process and every isolated call's.</remarks>
    public Task KillAsync()
    {
        _orchestrator.Kill();
        foreach (var orchestrator in _activeOrchestrators.Keys)
            orchestrator.Kill();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _mainSessions.Clear();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
