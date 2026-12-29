using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using KiroCliLib.Core;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent.ClaudeCode;

/// <summary>How the Claude Code CLI is invoked: the agent provider config's settings.</summary>
/// <param name="Model">Model ID or alias; null or "auto" leaves the choice to the CLI.</param>
/// <param name="ExecutablePath">Path to the <c>claude</c> binary.</param>
/// <param name="Effort">Passed as <c>--effort</c> unless <see cref="AgentEffortLevel.Auto"/>.</param>
/// <param name="AuthMode">One of <see cref="ClaudeCodeAuthModes"/>; anything else means auto.</param>
/// <param name="McpConfigPath">MCP config file passed with <c>--mcp-config</c>; null means <c>~/.claude/pipeline-mcp.json</c>.</param>
/// <param name="LightModel">Model of a call that starts a fresh session and asks for the light tier; null uses <paramref name="Model"/>.</param>
/// <param name="LightEffort">Effort of such a call; null uses <paramref name="Effort"/>. <see cref="AgentEffortLevel.Auto"/> is a value, not "unset".</param>
internal sealed record ClaudeCodeSettings(
    string? Model,
    string ExecutablePath,
    AgentEffortLevel Effort,
    string? AuthMode,
    string? McpConfigPath,
    string? LightModel = null,
    AgentEffortLevel? LightEffort = null);

/// <summary>
/// When a CLI that keeps running after its answer is stopped. Since CLI 2.1.292, <c>claude -p</c> waits
/// for background commands the agent left running (a dev server, a watcher) until they end or reach
/// their own limit (30 minutes by default); before, it stopped them 5 seconds after the result.
/// </summary>
/// <param name="ResultExitGrace">How long the CLI may idle after a <c>result</c>, with no turn running,
/// before it is stopped. Leaves time to save the session for <c>--resume</c>.</param>
/// <param name="StopTimeout">How long a stopped CLI gets to exit after SIGTERM, and again after a kill.</param>
internal sealed record ClaudeExitTimings(TimeSpan ResultExitGrace, TimeSpan StopTimeout)
{
    public static readonly ClaudeExitTimings Default = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
}

/// <summary>
/// Agent provider that runs the Claude Code CLI headless (<c>claude -p --output-format stream-json</c>),
/// one process per call. The provider does not build prompts; it receives them from the pipeline.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The prompt goes in on stdin, so no argument escaping or length limit applies.</item>
/// <item>Sessions: the first session started in a workspace is its main conversation (later fresh
/// sessions are isolated calls); <c>UseResume</c> continues it with <c>--resume</c>; <c>ResumeSessionId</c> targets one.</item>
/// <item>Exactly one credential reaches the CLI; see <see cref="ClaudeCodeCredentials"/>.</item>
/// <item>A CLI still running well after its <c>result</c> event is stopped; see <see cref="ClaudeExitTimings"/>.</item>
/// <item>Steering is not written here: the pipeline puts it in the user rules directory
/// (<c>~/.claude/rules/</c>), which the CLI loads in every project, outside the workspace.</item>
/// </list>
/// </remarks>
public sealed class ClaudeCodeAgentProvider : IAgentProvider, IReportsRateLimits, ISwitchableAgentProvider
{
    internal const string ProviderTag = "claude";

    /// <inheritdoc />
    public Action<IReadOnlyList<AgentRateLimitObservation>>? RateLimitsObserved { get; set; }

    private const string ImagesNote = "Images attached to this task (open them with the Read tool):";
    private static readonly TimeSpan ValidateTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger;
    private volatile ClaudeCodeSettings _settings;
    private readonly IClaudeProcessLauncher _launcher;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly ClaudeExitTimings _timings;

    private readonly ConcurrentDictionary<IClaudeProcess, byte> _activeProcesses = new();
    private readonly WorkspaceSessionRegistry _mainSessions = new();
    private readonly ConcurrentDictionary<string, ClaudeUsageTotals> _sessionTotals = new(StringComparer.Ordinal);
    private volatile string? _lastKnownSessionId;

    public ClaudeCodeAgentProvider(
        ILogger? logger = null,
        string? model = null,
        string executablePath = AgentDefaults.ClaudeCliPath,
        AgentEffortLevel effort = AgentEffortLevel.Auto,
        string? authMode = null,
        string? mcpConfigPath = null,
        string? lightModel = null,
        AgentEffortLevel? lightEffort = null)
        : this(logger, new ClaudeCodeSettings(model, executablePath, effort, authMode, mcpConfigPath, lightModel, lightEffort), null, null)
    {
    }

    internal ClaudeCodeAgentProvider(
        ILogger? logger,
        ClaudeCodeSettings settings,
        IClaudeProcessLauncher? launcher,
        Func<string, string?>? getEnvironmentVariable,
        ClaudeExitTimings? timings = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.ExecutablePath);
        _logger = logger ?? Log.Logger;
        _settings = Normalize(settings);
        _launcher = launcher ?? SystemClaudeProcessLauncher.Instance;
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _timings = timings ?? ClaudeExitTimings.Default;
    }

    private static ClaudeCodeSettings Normalize(ClaudeCodeSettings settings) => settings with
    {
        AuthMode = ClaudeCodeAuthModes.Normalize(settings.AuthMode),
        McpConfigPath = string.IsNullOrWhiteSpace(settings.McpConfigPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "pipeline-mcp.json")
            : settings.McpConfigPath
    };

    /// <summary>
    /// Spec 061 DD8: continues on <paramref name="fallback"/>'s model, effort, credential and light tier. The executable,
    /// the MCP config, the sessions and the usage totals stay, so a resumed call continues the run's session under the
    /// new credential and reports only its own usage.
    /// </summary>
    public void SwitchTo(ProviderConfig fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        var current = _settings;
        _settings = Normalize(current with
        {
            Model = ProviderConfigRoute.ModelOf(fallback),
            Effort = ProviderConfigRoute.EffortOf(fallback),
            AuthMode = fallback.Settings.GetValueOrDefault(ProviderSettingKeys.AuthMode),
            LightModel = ProviderConfigRoute.LightModelOf(fallback),
            LightEffort = ProviderConfigRoute.LightEffortOf(fallback),
        });
        _logger.Information("Claude Code switched to model {Model} with auth mode {AuthMode}", _settings.Model, _settings.AuthMode);
    }

    public AgentProviderType ProviderType => AgentProviderType.ClaudeCode;

    /// <inheritdoc />
    public string? Model => _settings.Model;

    /// <summary>The effort level passed to the CLI with <c>--effort</c>.</summary>
    public AgentEffortLevel Effort => _settings.Effort;

    /// <inheritdoc />
    public string? LightModel => _settings.LightModel;

    /// <summary>The effort of a call that applies the light tier; null when the route sets none.</summary>
    public AgentEffortLevel? LightEffort => _settings.LightEffort;

    /// <summary>The configured credential mode (<see cref="ClaudeCodeAuthModes"/>).</summary>
    public string AuthMode => _settings.AuthMode!;

    /// <inheritdoc />
    /// <remarks>Passed to the CLI with <c>--mcp-config</c> when the file exists.</remarks>
    public string McpConfigPath => _settings.McpConfigPath!;

    /// <summary>
    /// The credentials of the MCP servers in the config (<see cref="TriageSecretMasking.McpSecrets"/>). The logged error
    /// text of a failed MCP call is masked with them and with the request's environment secrets.
    /// </summary>
    public IReadOnlyDictionary<string, string> McpSecrets { get; init; } = new Dictionary<string, string>();

    /// <inheritdoc />
    public bool SupportsParallelExecution => true;

    /// <inheritdoc />
    /// <remarks>
    /// The pipeline writes nothing into the workspace for Claude Code. These are the CLI's personal,
    /// never-committed files, listed so an agent can never commit them.
    /// </remarks>
    public IReadOnlyList<string> PipelineInjectedPaths { get; } = ["CLAUDE.local.md", ".claude/settings.local.json"];

    /// <inheritdoc />
    public bool SupportsVisionInput => true;

    /// <inheritdoc />
    /// <remarks>No-op: the CLI answers the first prompt of a session, so no warm-up is needed.</remarks>
    public Task EnsureSessionAsync(WorkspacePath workspacePath, CancellationToken ct) => Task.CompletedTask;

    public AgentHealthStatus GetHealthStatus()
    {
        var latest = _activeProcesses.Keys.OrderByDescending(p => p.LastOutputTime).FirstOrDefault();
        return new AgentHealthStatus
        {
            IsExecuting = latest is not null,
            ProcessId = latest?.ProcessId,
            IsProcessAlive = latest?.IsRunning,
            LastOutputTime = latest?.LastOutputTime
        };
    }

    public async Task<AgentResult> ExecuteAsync(
        AgentRequest request, CancellationToken ct, Action<string>? onOutputLine = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var settings = _settings;
        var credential = ClaudeCodeCredentials.Resolve(settings.AuthMode, _getEnvironmentVariable);
        if (credential is null)
            return MissingCredentialResult(settings.AuthMode!);

        var workspacePath = Path.GetFullPath(request.WorkspacePath);
        var resumeSessionId = _mainSessions.Resolve(request.ResumeSessionId, request.UseResume, workspacePath).ResumeSessionId;
        var state = new ClaudeStreamState();
        var outputLines = new List<string>();
        var stderrLines = new List<string>();

        void Emit(string line)
        {
            lock (outputLines)
                outputLines.Add(line);
            onOutputLine?.Invoke(line);
        }

        var startInfo = BuildStartInfo(request, workspacePath, resumeSessionId, credential, settings);
        var stopwatch = Stopwatch.StartNew();

        var exitCode = await TimeoutHelper.ExecuteWithTimeoutAsync(
            request.Timeout,
            linkedCt => RunProcessAsync(startInfo, BuildPrompt(request), state, Emit, stderrLines, linkedCt),
            () =>
            {
                // The answer is complete at a result with no turn after it; only the stop was cut short.
                if (state.ResultSeen && !state.TurnInProgress)
                {
                    _logger.Warning("Claude Code timed out after {Timeout} while it lingered after its result; the result stands", request.Timeout);
                    return Task.FromResult(ExitCodes.Success);
                }
                _logger.Warning("Claude Code execution timed out after {Timeout}", request.Timeout);
                return Task.FromResult(ExitCodes.Timeout);
            },
            ct);

        if (exitCode == ExitCodes.Success && state.ResultIsError)
            exitCode = ExitCodes.GeneralFailure;

        if (exitCode != ExitCodes.Success && !state.ResultIsError)
        {
            // Without a result event the reason is on stderr (bad flag, missing binary, crash).
            foreach (var line in stderrLines.TakeLast(5))
                Emit(line);
        }

        RememberSession(state.SessionId, workspacePath, resumeSessionId is null);
        SubtractEarlierCalls(state);
        var details = BuildUsage(state, credential, out var usage, out var cost);
        var errorCategory = exitCode == ExitCodes.Success ? AgentErrorCategory.None : state.ClassifyFailure();

        LogInvocation(state, exitCode, stopwatch.Elapsed, usage, cost, details, errorCategory);
        WarnOnSubstitution(RequestedModel(request, settings), state.Model);

        foreach (var (key, category, error) in state.ToolFailures)
        {
            var slash = key.IndexOf('/');
            var server = slash >= 0 ? key[..slash] : key;
            var tool = slash >= 0 ? key[(slash + 1)..] : string.Empty;
            McpCallLog.Failed(_logger, server, tool, category, error,
                TriageSecretMasking.RunSecrets(McpSecrets, request.EnvironmentVariables));
        }
        foreach (var (name, status) in state.UnavailableMcpServers)
            McpCallLog.Unavailable(_logger, name, status);

        IReadOnlyList<string> lines;
        lock (outputLines)
            lines = outputLines.ToList().AsReadOnly();

        return new AgentResult
        {
            ExitCode = exitCode,
            OutputLines = lines,
            Usage = usage,
            Cost = cost,
            ReportedModel = state.Model,
            UsageDetails = details,
            ErrorCategory = errorCategory,
            ProviderFailure = state.ProviderFailure(errorCategory),
            ToolCalls = state.ToolCalls.Count > 0
                ? new Dictionary<string, McpCallCounts>(state.ToolCalls)
                : null,
            UnavailableMcpServers = state.UnavailableMcpServers.Count > 0
                ? new Dictionary<string, string>(state.UnavailableMcpServers)
                : null
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Checks that the selected credential is configured and that the CLI starts (<c>claude --version</c>).
    /// Makes no model call, so validation costs nothing.
    /// </remarks>
    public async Task ValidateAsync(CancellationToken ct)
    {
        var settings = _settings;
        if (ClaudeCodeCredentials.Resolve(settings.AuthMode, _getEnvironmentVariable) is null)
        {
            // Spec 056 DD16: typed, so the provider failure decorator records auth_failed and the credential is paused.
            _logger.Error("Claude Code auth mode {AuthMode} is selected but its credential is not configured", settings.AuthMode);
            throw new ProviderCredentialMissingException(
                settings.AuthMode == ClaudeCodeAuthModes.ApiKey ? AgentCredentials.ClaudeApiKey : AgentCredentials.ClaudeSubscription,
                MissingCredentialMessage(settings.AuthMode!));
        }

        var startInfo = CreateStartInfo(Environment.CurrentDirectory);
        startInfo.ArgumentList.Add("--version");

        var output = new List<string>();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ValidateTimeout);

        using var process = _launcher.Start(startInfo, line => { lock (output) output.Add(line); }, line => { lock (output) output.Add(line); });
        try
        {
            await process.WriteStdinAndCloseAsync(string.Empty, timeoutCts.Token);
        }
        catch (IOException)
        {
            // The CLI exited before reading stdin; its exit code below tells whether it works.
        }
        var exitCode = await process.WaitForExitAsync(timeoutCts.Token);
        if (exitCode != ExitCodes.Success)
        {
            var details = string.Join(" ", output).Trim();
            _logger.Error("claude --version exited with code {ExitCode}. {Details}", exitCode, details);
            throw new InvalidOperationException($"claude --version exited with code {exitCode}. {details}");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The workspace's main conversation (the first session started there), as reported by the CLI. No process is started.
    /// </remarks>
    public Task<string?> GetLatestSessionIdAsync(WorkspacePath workspacePath, CancellationToken ct)
    {
        var normalizedPath = Path.GetFullPath(workspacePath);
        return Task.FromResult(_mainSessions.GetMainSession(normalizedPath) ?? _lastKnownSessionId);
    }

    /// <inheritdoc />
    public Task KillAsync()
    {
        foreach (var process in _activeProcesses.Keys)
            process.Kill();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        foreach (var process in _activeProcesses.Keys)
            process.Kill();
        _mainSessions.Clear();
        _lastKnownSessionId = null;
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Builds the CLI arguments. The prompt is not among them; it goes in on stdin.
    /// </summary>
    internal static IReadOnlyList<string> BuildArguments(
        string? model, AgentEffortLevel effort, string? resumeSessionId, string? mcpConfigPath)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose", // required by stream-json in print mode
            // Same trust level as kiro-cli --trust-all-tools: the pod is the sandbox.
            "--dangerously-skip-permissions"
        };

        if (!string.IsNullOrWhiteSpace(model) && !model.Equals("auto", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["--model", model]);

        if (effort.ToCliValue() is { } effortValue)
            args.AddRange(["--effort", effortValue]);

        // --allow-account-switch: since CLI 2.1.340 (rolling out), `claude -p` refuses to continue a session that
        // another account or API key started, which the first resumed call after SwitchTo does.
        if (resumeSessionId is not null)
            args.AddRange(["--resume", resumeSessionId, "--allow-account-switch"]);

        // Last: --mcp-config takes several values. Repo .mcp.json servers still load next to these.
        if (mcpConfigPath is not null)
            args.AddRange(["--mcp-config", mcpConfigPath]);

        return args;
    }

    /// <summary>
    /// The first session started in a workspace is its main conversation, which <c>UseResume</c>
    /// continues. Later fresh sessions are isolated calls (reviewers, review agents) and must not
    /// take its place.
    /// </summary>
    private void RememberSession(string? sessionId, string workspacePath, bool isFreshSession)
    {
        if (sessionId is null || !isFreshSession)
            return;
        if (_mainSessions.TryAddMainSession(workspacePath, sessionId))
            _lastKnownSessionId = sessionId;
    }

    private ProcessStartInfo BuildStartInfo(
        AgentRequest request, string workspacePath, string? resumeSessionId, ClaudeCredential? credential,
        ClaudeCodeSettings settings)
    {
        var startInfo = CreateStartInfo(workspacePath);
        var mcpConfigPath = File.Exists(settings.McpConfigPath) ? settings.McpConfigPath : null;
        var light = request.AppliesLightTier;
        var effectiveEffort = request.EffortOverride ?? (light ? settings.LightEffort : null) ?? settings.Effort;
        var effectiveModel = RequestedModel(request, settings);
        foreach (var arg in BuildArguments(effectiveModel, effectiveEffort, resumeSessionId, mcpConfigPath))
            startInfo.ArgumentList.Add(arg);

        if (request.EnvironmentVariables is { Count: > 0 } secrets)
        {
            foreach (var (key, value) in secrets)
            {
                if (ClaudeCodeCredentials.IsCredentialVariable(key))
                {
                    // A project secret must not decide which account the agent runs on.
                    _logger.Warning("Project secret {SecretName} is not passed to Claude Code: it would replace the agent's credential", key);
                    continue;
                }
                startInfo.Environment[key] = value;
            }
        }

        ClaudeCodeCredentials.Apply(startInfo.Environment, credential);
        return startInfo;
    }

    private ProcessStartInfo CreateStartInfo(string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _settings.ExecutablePath,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Removes OTEL settings (the export token) and the pipeline's AGENT_CLAUDE_* credentials.
        ChildProcessEnvironment.StripTelemetry(startInfo);
        startInfo.Environment["DISABLE_AUTOUPDATER"] = "1";
        // Pods are thrown away after the run, and the pipeline has its own memory (the brain).
        startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
        // The pipeline goes on when the agent's turn ends, so a command left in the background is cut off.
        // Commands run in the foreground instead, with time for a cold build.
        startInfo.Environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"] = "1";
        startInfo.Environment["BASH_DEFAULT_TIMEOUT_MS"] = "600000";
        startInfo.Environment["BASH_MAX_TIMEOUT_MS"] = "3600000";
        return startInfo;
    }

    private static string BuildPrompt(AgentRequest request)
    {
        if (request.ImagePaths is not { Count: > 0 } images)
            return request.Prompt;

        var prompt = new StringBuilder(request.Prompt)
            .AppendLine()
            .AppendLine()
            .AppendLine(ImagesNote);
        foreach (var image in images)
            prompt.Append("- ").AppendLine(image);
        return prompt.ToString();
    }

    private async Task<int> RunProcessAsync(
        ProcessStartInfo startInfo,
        string prompt,
        ClaudeStreamState state,
        Action<string> emit,
        List<string> stderrLines,
        CancellationToken ct)
    {
        IClaudeProcess process;
        var firstResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rateLimitVersion = state.RateLimitVersion;
        try
        {
            process = _launcher.Start(
                startInfo,
                line =>
                {
                    var readable = ClaudeStreamJsonParser.ProcessLine(line, state);
                    if (state.ResultCount > 0)
                        firstResult.TrySetResult();
                    // A new usage reading leaves at once (usage thresholds), not only with the call's result.
                    if (state.RateLimitVersion != rateLimitVersion)
                    {
                        rateLimitVersion = state.RateLimitVersion;
                        ReportRateLimits(state);
                    }
                    foreach (var text in readable)
                        emit(text);
                },
                line =>
                {
                    _logger.Debug("Claude (stderr): {Line}", line);
                    lock (stderrLines)
                        stderrLines.Add(AnsiStripper.Strip(line));
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error(ex, "Failed to start Claude Code CLI at {ExecutablePath}", _settings.ExecutablePath);
            emit($"Failed to start Claude Code CLI at {_settings.ExecutablePath}: {ex.Message}");
            return ExitCodes.GeneralFailure;
        }

        _activeProcesses[process] = 0;
        try
        {
            try
            {
                await process.WriteStdinAndCloseAsync(prompt, ct);
            }
            catch (IOException ex)
            {
                // The CLI exited before reading stdin (e.g. a bad flag); its exit code tells why.
                _logger.Warning(ex, "Claude Code CLI closed stdin before the prompt was written");
            }

            return await WaitForExitOrStopAfterResultAsync(process, state, firstResult.Task, ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        finally
        {
            _activeProcesses.TryRemove(process, out _);
            process.Dispose();
        }
    }

    /// <summary>
    /// Waits for the CLI to exit, or stops it once it has idled <see cref="ClaudeExitTimings.ResultExitGrace"/>
    /// after a <c>result</c> with no turn running (a background command that finishes starts another
    /// turn, which ends with its own result). The answer is complete at the last result, so a stopped
    /// CLI counts as a success; an error result still fails the call.
    /// </summary>
    private async Task<int> WaitForExitOrStopAfterResultAsync(
        IClaudeProcess process, ClaudeStreamState state, Task firstResult, CancellationToken ct)
    {
        var exit = process.WaitForExitAsync(ct);
        if (await Task.WhenAny(exit, firstResult) == exit)
            return await exit;

        while (true)
        {
            var wait = state.TurnInProgress
                ? _timings.ResultExitGrace
                : _timings.ResultExitGrace - state.SinceLastResult;
            if (wait <= TimeSpan.Zero)
                break;
            if (await Task.WhenAny(exit, Task.Delay(wait, ct)) == exit)
                return await exit;
            ct.ThrowIfCancellationRequested();
        }

        _logger.Warning(
            "Claude Code CLI still running {GraceSeconds:F0}s after its result, likely waiting for background commands; stopping it",
            _timings.ResultExitGrace.TotalSeconds);
        return await StopAfterResultAsync(exit, process, ct);
    }

    /// <summary>
    /// Stops a CLI whose answer is in: SIGTERM first, so it stops its background commands and closes
    /// the session itself, then a kill when it does not exit in time.
    /// </summary>
    private async Task<int> StopAfterResultAsync(Task<int> exit, IClaudeProcess process, CancellationToken ct)
    {
        if (process.Terminate() && await ExitsWithinStopTimeoutAsync(exit, ct))
            return ExitCodes.Success;

        process.Kill();
        await ExitsWithinStopTimeoutAsync(exit, ct);
        return ExitCodes.Success;
    }

    private async Task<bool> ExitsWithinStopTimeoutAsync(Task<int> exit, CancellationToken ct)
    {
        try
        {
            await exit.WaitAsync(_timings.StopTimeout, ct);
            return true;
        }
        catch (TimeoutException)
        {
            // A detached child can keep stdout open; the result is already in.
            return false;
        }
    }

    /// <summary>
    /// The result event reports the session's running total, so a resumed call's totals include the
    /// earlier calls'. Stores the running total for the session and, when this provider already ran
    /// the session, replaces <see cref="ClaudeStreamState.Totals"/> with this call's own share. A
    /// session this provider has not seen is reported as it is, as is one whose totals went backwards.
    /// </summary>
    private void SubtractEarlierCalls(ClaudeStreamState state)
    {
        if (state.Totals is not { } current || state.SessionId is not { } sessionId)
            return;

        var previous = ReplaceSessionTotals(sessionId, current);
        if (previous is null)
            return;

        if (WentBackwards(current, previous))
        {
            _logger.Warning(
                "Claude Code session {SessionId} reported smaller totals than its previous call; using them as they are",
                sessionId);
            return;
        }

        state.Totals = Subtract(current, previous);
    }

    /// <summary>
    /// Stores <paramref name="current"/> as the session's latest running total and returns the one it
    /// replaced, in one atomic step: calls that overlap on a session each replace a different total,
    /// so no earlier share is subtracted twice.
    /// </summary>
    internal ClaudeUsageTotals? ReplaceSessionTotals(string sessionId, ClaudeUsageTotals current)
    {
        ClaudeUsageTotals? previous = null;
        _sessionTotals.AddOrUpdate(sessionId, current, (_, stored) =>
        {
            previous = stored;
            return current;
        });
        return previous;
    }

    /// <summary>
    /// The usage of the call that moved a session's running total from <paramref name="previous"/> to
    /// <paramref name="current"/>. The context window is not a counter, so it stays as it is, and a
    /// cost missing on either side stays the current value.
    /// </summary>
    internal static ClaudeUsageTotals Subtract(ClaudeUsageTotals current, ClaudeUsageTotals previous) => current with
    {
        InputTokens = current.InputTokens - previous.InputTokens,
        OutputTokens = current.OutputTokens - previous.OutputTokens,
        ThinkingTokens = current.ThinkingTokens - previous.ThinkingTokens,
        CacheReadTokens = current.CacheReadTokens - previous.CacheReadTokens,
        CacheWriteTokens = current.CacheWriteTokens - previous.CacheWriteTokens,
        WebSearchRequests = current.WebSearchRequests - previous.WebSearchRequests,
        CostUsd = SubtractCost(current.CostUsd, previous.CostUsd),
        Turns = SubtractTurns(current.Turns, previous.Turns),
        ApiDurationMs = current.ApiDurationMs - previous.ApiDurationMs,
        Models = current.Models.ToDictionary(
            kvp => kvp.Key,
            kvp => previous.Models.TryGetValue(kvp.Key, out var earlier) ? SubtractModel(kvp.Value, earlier) : kvp.Value,
            StringComparer.Ordinal)
    };

    private static ClaudeModelTotals SubtractModel(ClaudeModelTotals current, ClaudeModelTotals previous) => current with
    {
        InputTokens = current.InputTokens - previous.InputTokens,
        OutputTokens = current.OutputTokens - previous.OutputTokens,
        ThinkingTokens = current.ThinkingTokens - previous.ThinkingTokens,
        CacheReadTokens = current.CacheReadTokens - previous.CacheReadTokens,
        CacheWriteTokens = current.CacheWriteTokens - previous.CacheWriteTokens,
        WebSearchRequests = current.WebSearchRequests - previous.WebSearchRequests,
        CostUsd = SubtractCost(current.CostUsd, previous.CostUsd)
    };

    private static decimal? SubtractCost(decimal? current, decimal? previous) =>
        current is { } now && previous is { } before ? now - before : current;

    // num_turns is not reliably a running total: a call can report fewer turns than an earlier one of
    // its session (widow's run a5a27313: 6, 6, 32, 3, 1 turns). A smaller count is the call's own.
    // TODO: the same evidence says num_turns is per call, so a count that is not smaller is understated
    // here (6 after 6 gives 0, 32 after 6 gives 26). Requirement 2 of #4293 subtracts it; the issue owner decides.
    private static int SubtractTurns(int current, int previous) =>
        current >= previous ? current - previous : current;

    /// <summary>
    /// True when a figure of <paramref name="current"/> is smaller than the stored one, which a running
    /// total never is. Compares the figures <see cref="Subtract"/> subtracts, except the turns (see
    /// <see cref="SubtractTurns"/>); a comparison with a missing cost is false.
    /// </summary>
    // TODO: Requirement 3 of #4293 lists the turns among the figures that trigger the warning and the
    // as-is fallback. They are left out because the issue's own evidence has num_turns going down (32, 3)
    // on a session whose cost kept growing, and the fallback would report that call's whole running total.
    internal static bool WentBackwards(ClaudeUsageTotals current, ClaudeUsageTotals previous) =>
        current.InputTokens < previous.InputTokens
        || current.OutputTokens < previous.OutputTokens
        || current.ThinkingTokens < previous.ThinkingTokens
        || current.CacheReadTokens < previous.CacheReadTokens
        || current.CacheWriteTokens < previous.CacheWriteTokens
        || current.WebSearchRequests < previous.WebSearchRequests
        || current.CostUsd < previous.CostUsd
        || current.ApiDurationMs < previous.ApiDurationMs
        || current.Models.Any(kvp => previous.Models.TryGetValue(kvp.Key, out var earlier) && ModelWentBackwards(kvp.Value, earlier));

    private static bool ModelWentBackwards(ClaudeModelTotals current, ClaudeModelTotals previous) =>
        current.InputTokens < previous.InputTokens
        || current.OutputTokens < previous.OutputTokens
        || current.ThinkingTokens < previous.ThinkingTokens
        || current.CacheReadTokens < previous.CacheReadTokens
        || current.CacheWriteTokens < previous.CacheWriteTokens
        || current.WebSearchRequests < previous.WebSearchRequests
        || current.CostUsd < previous.CostUsd;

    /// <summary>
    /// Turns the result event's totals into this call's usage. They are this call's own: for a session
    /// this provider already ran, the previous call's totals were subtracted first (the result event
    /// reports the session's running total; widow, 2026-11-07).
    /// </summary>
    private static AgentUsageDetails? BuildUsage(
        ClaudeStreamState state, ClaudeCredential? credential, out TokenUsage? usage, out decimal? cost)
    {
        usage = null;
        cost = null;
        var rateLimits = state.RateLimits.Values.ToList();
        var billingMode = credential?.BillingMode ?? AgentBillingModes.Unknown;

        if (state.Totals is not { } delta)
        {
            return rateLimits.Count == 0
                ? null
                : new AgentUsageDetails { BillingMode = billingMode, RateLimits = rateLimits };
        }

        usage = new TokenUsage
        {
            InputTokens = delta.InputTokens,
            OutputTokens = Math.Max(0, delta.OutputTokens - delta.ThinkingTokens),
            ReasoningTokens = delta.ThinkingTokens,
            CacheReadTokens = delta.CacheReadTokens,
            CacheWriteTokens = delta.CacheWriteTokens
        };
        cost = delta.CostUsd;

        return new AgentUsageDetails
        {
            BillingMode = billingMode,
            Turns = delta.Turns,
            ApiDurationSeconds = delta.ApiDurationMs / 1000d,
            WebSearchRequests = delta.WebSearchRequests,
            PeakContextTokens = state.PeakContextTokens,
            StartContextTokens = state.StartContextTokens,
            EndContextTokens = state.EndContextTokens,
            ContextWindowTokens = delta.ContextWindowTokens,
            ModelUsage = delta.Models.ToDictionary(
                kvp => kvp.Key,
                kvp => new AgentModelUsage
                {
                    InputTokens = kvp.Value.InputTokens,
                    OutputTokens = Math.Max(0, kvp.Value.OutputTokens - kvp.Value.ThinkingTokens),
                    ReasoningTokens = kvp.Value.ThinkingTokens,
                    CacheReadTokens = kvp.Value.CacheReadTokens,
                    CacheWriteTokens = kvp.Value.CacheWriteTokens,
                    WebSearchRequests = kvp.Value.WebSearchRequests,
                    CostUsd = kvp.Value.CostUsd
                }),
            RateLimits = rateLimits
        };
    }

    /// <summary>The model the call asks for: the light model when the request applies the light tier and one is set.</summary>
    private static string? RequestedModel(AgentRequest request, ClaudeCodeSettings settings) =>
        request.AppliesLightTier && settings.LightModel is not null ? settings.LightModel : settings.Model;

    /// <summary>
    /// Spec 058 req 6.1, F10, DD9: a restricted full model id runs silently as another model; warn when the reported model
    /// does not start with the requested full id (a dated id for an undated request is no substitution). Aliases and
    /// <c>auto</c> are not compared.
    /// </summary>
    private void WarnOnSubstitution(string? requestedModel, string? reportedModel)
    {
        if (requestedModel is null || reportedModel is null
            || !requestedModel.StartsWith("claude-", StringComparison.Ordinal)
            || reportedModel.StartsWith(requestedModel, StringComparison.Ordinal))
            return;
        _logger.Warning("Claude Code ran {ReportedModel} instead of {RequestedModel}", reportedModel, requestedModel);
    }

    private void LogInvocation(
        ClaudeStreamState state, int exitCode, TimeSpan elapsed, TokenUsage? usage, decimal? cost,
        AgentUsageDetails? details, AgentErrorCategory errorCategory)
    {
        _logger.Information(
            "Claude Code call finished: exit={ExitCode}, session={SessionId}, model={Model}, elapsed={ElapsedSeconds:F1}s, " +
            "input={InputTokens}, output={OutputTokens}, reasoning={ReasoningTokens}, cache_read={CacheReadTokens}, " +
            "cache_write={CacheWriteTokens}, cost_usd={CostUsd}, billing={BillingMode}, turns={Turns}, " +
            "api_seconds={ApiSeconds:F1}, web_searches={WebSearches}, start_context={StartContextTokens}, " +
            "peak_context={PeakContextTokens}, end_context={EndContextTokens}, context_window={ContextWindowTokens}, " +
            "error_category={ErrorCategory}",
            exitCode, state.SessionId, state.Model ?? _settings.Model, elapsed.TotalSeconds,
            usage?.InputTokens, usage?.OutputTokens, usage?.ReasoningTokens, usage?.CacheReadTokens,
            usage?.CacheWriteTokens, cost, details?.BillingMode, details?.Turns,
            details?.ApiDurationSeconds, details?.WebSearchRequests, state.StartContextTokens,
            state.PeakContextTokens, state.EndContextTokens, details?.ContextWindowTokens, errorCategory);

        if (details is null)
            return;

        foreach (var (model, modelUsage) in details.ModelUsage)
        {
            _logger.Information(
                "Claude Code model usage: session={SessionId}, model={Model}, input={InputTokens}, output={OutputTokens}, " +
                "reasoning={ReasoningTokens}, cache_read={CacheReadTokens}, cache_write={CacheWriteTokens}, " +
                "web_searches={WebSearches}, cost_usd={CostUsd}",
                state.SessionId, model, modelUsage.InputTokens, modelUsage.OutputTokens, modelUsage.ReasoningTokens,
                modelUsage.CacheReadTokens, modelUsage.CacheWriteTokens, modelUsage.WebSearchRequests, modelUsage.CostUsd);
        }

        foreach (var rateLimit in details.RateLimits)
        {
            _logger.Information(
                "Claude Code rate limit: window={Window}, status={Status}, utilization={Utilization}, resets_at={ResetsAt}",
                rateLimit.Window, rateLimit.Status, rateLimit.Utilization, rateLimit.ResetsAt);
        }
    }

    /// <summary>Passes every window's latest reading to <see cref="RateLimitsObserved"/>; never throws into the stream reader.</summary>
    private void ReportRateLimits(ClaudeStreamState state)
    {
        if (RateLimitsObserved is not { } observed)
            return;
        try
        {
            observed(state.RateLimits.Values.ToList());
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Passing on the Claude Code rate-limit readings failed");
        }
    }

    private AgentResult MissingCredentialResult(string authMode)
    {
        var message = MissingCredentialMessage(authMode);
        _logger.Error("Claude Code auth mode {AuthMode} is selected but its credential is not configured", authMode);
        return new AgentResult
        {
            ExitCode = ExitCodes.GeneralFailure,
            OutputLines = [message],
            ErrorCategory = AgentErrorCategory.PermanentAuthFailure
        };
    }

    private string MissingCredentialMessage(string authMode) => authMode == ClaudeCodeAuthModes.ApiKey
        ? $"Claude Code auth mode '{ClaudeCodeAuthModes.ApiKey}' needs an API key: set claude-api-key in the agent Secret " +
          $"({AgentDefaults.EnvClaudeApiKey}) or {ClaudeCodeCredentials.AnthropicApiKey}."
        : $"Claude Code auth mode '{ClaudeCodeAuthModes.Subscription}' needs a subscription token from `claude setup-token`: " +
          $"set claude-oauth-token in the agent Secret ({AgentDefaults.EnvClaudeOAuthToken}) or {ClaudeCodeCredentials.ClaudeCodeOAuthToken}.";
}
