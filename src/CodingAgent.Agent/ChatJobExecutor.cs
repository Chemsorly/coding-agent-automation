using System.Diagnostics;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Agent.ModelListing;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using KiroCliLib.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.Agent;

/// <summary>
/// Executes chat session jobs, model-fetch requests, and related lifecycle concerns.
/// Extracted from <see cref="AgentWorkerService"/> to make chat logic independently testable.
/// </summary>
/// <remarks>
/// Receives job assignments via <see cref="AgentConnectionLifecycle"/> events wired in
/// <see cref="AgentWorkerService"/>. Uses <see cref="ChatSlotManager"/> for single-slot
/// concurrency control.
/// </remarks>
public sealed class ChatJobExecutor : IAsyncDisposable
{
    // The usage readings of the running prompt's Claude Code call (one chat slot, so one prompt at a time).
    private IReadOnlyList<AgentRateLimitObservation>? _lastChatRateLimits;

    private readonly AgentConnectionLifecycle _connectionLifecycle;
    private readonly ChatSlotManager _slotManager;
    private readonly IKiroCliOrchestrator _orchestrator;
    private readonly System.Net.Http.IHttpClientFactory _httpClientFactory;
    private readonly IHostApplicationLifetime _hostApplicationLifetime;
    private readonly Func<Task> _signalAgentReady;
    private readonly AgentProviderType _providerType;
    private readonly Func<ChatPromptMessage, IAgentProvider> _claudeCodeProviderFactory;
    private readonly string? _claudeRulesDirectory;
    private readonly string? _openCodeSteeringDirectory;
    private readonly Func<ChatPromptMessage, IAgentProvider> _openCodeProviderFactory;

    /// <summary>
    /// The current conversation's provider (Claude Code, OpenCode), which remembers the session that
    /// follow-ups resume, and the project secrets the first prompt carried: follow-ups carry none.
    /// </summary>
    private readonly Lock _chatProviderLock = new();
    private IAgentProvider? _chatProvider;
    private IReadOnlyDictionary<string, string>? _chatSecrets;
    private readonly bool _isChatMode;
    private readonly string? _chatSessionId;
    private readonly TimeSpan _chatTaskCompletionGracePeriod;
    private readonly Serilog.ILogger _logger;
    private readonly IAgentModelLister _modelLister;

    private readonly TimeSpan _modelListTimeout;

    public ChatJobExecutor(ChatJobExecutorDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(deps.ConnectionLifecycle);
        ArgumentNullException.ThrowIfNull(deps.SlotManager);
        ArgumentNullException.ThrowIfNull(deps.Orchestrator);
        ArgumentNullException.ThrowIfNull(deps.HttpClientFactory);
        ArgumentNullException.ThrowIfNull(deps.HostApplicationLifetime);
        ArgumentNullException.ThrowIfNull(deps.SignalAgentReady);
        ArgumentNullException.ThrowIfNull(deps.Logger);

        _connectionLifecycle = deps.ConnectionLifecycle;
        _slotManager = deps.SlotManager;
        _orchestrator = deps.Orchestrator;
        _httpClientFactory = deps.HttpClientFactory;
        _hostApplicationLifetime = deps.HostApplicationLifetime;
        _signalAgentReady = deps.SignalAgentReady;
        _providerType = deps.ProviderType
            ?? (deps.IsOpenCodeProvider ? AgentProviderType.OpenCode : AgentProviderType.KiroCli);
        _claudeCodeProviderFactory = deps.ClaudeCodeProviderFactory
            ?? (message => new ClaudeCodeAgentProvider(
                deps.Logger,
                deps.ChatModel,
                deps.ClaudeCliPath ?? AgentDefaults.ClaudeCliPath,
                AgentEffortLevelExtensions.ParseEffort(deps.ChatEffort),
                message.AgentAuthMode,
                message.McpConfigPath)
            {
                McpSecrets = TriageSecretMasking.McpSecrets(message.McpServers)
            });
        _openCodeProviderFactory = deps.OpenCodeProviderFactory
            ?? (message => new OpenCodeAgentProvider(_httpClientFactory, deps.Logger, deps.ChatModel, variant: deps.ChatEffort)
            {
                McpSecrets = TriageSecretMasking.McpSecrets(message.McpServers)
            });
        _claudeRulesDirectory = deps.ClaudeRulesDirectory;
        _openCodeSteeringDirectory = deps.OpenCodeSteeringDirectory;
        _isChatMode = deps.IsChatMode;
        _chatSessionId = deps.ChatSessionId;
        _chatTaskCompletionGracePeriod = deps.ChatTaskCompletionGracePeriod;
        _logger = deps.Logger;
        _modelLister = deps.ModelLister ?? new KiroModelLister(deps.ProcessStarter);
        _modelListTimeout = deps.ModelListTimeout;
    }

    public async Task HandleChatPromptAsync(ChatPromptMessage message)
    {
        if (!_slotManager.TryAcquireChatSlot(message.SessionId, out _))
        {
            _logger.Warning("Rejecting chat prompt for session {SessionId} — agent is busy",
                message.SessionId);
            return;
        }

        _logger.Information("Accepted chat prompt for session {SessionId}", message.SessionId);

        if (_slotManager.ChatCancellationToken is not { } chatToken)
        {
            _logger.Warning("ChatCancellationToken is null after TryAcquireChatSlot for session {SessionId} — releasing slot", message.SessionId);
            _slotManager.ReleaseChatSlot();
            return;
        }

        var activeTask = Task.Run(async () => await RunChatTaskAsync(message, chatToken), CancellationToken.None);
        _slotManager.SetActiveChatTask(activeTask);
    }

    public async Task RunChatTaskAsync(ChatPromptMessage message, CancellationToken chatToken)
    {
        int exitCode = ExitCodes.GeneralFailure;
        string? error = null;

        // Dispose the batcher before reporting completion — flushes any remaining buffered lines
        // to the orchestrator BEFORE the completion message signals the session is done.
        Volatile.Write(ref _lastChatRateLimits, null);
        (exitCode, error) = await ExecuteWithBatchedOutputAsync(message, chatToken);

        try
        {
            var readings = Volatile.Read(ref _lastChatRateLimits);
            await ReportChatCompletedAsync(message.SessionId, exitCode, error,
                readings is null ? null : ChatCredential(message), readings);
        }
        finally
        {
            // Always release the chat slot — runs even if ReportChatCompletedAsync throws
            // (e.g. SignalR connection dropped). Without this guarantee the agent would be
            // permanently stuck in Busy state.
            _slotManager.ReleaseChatSlot();
        }

        // Do NOT send AgentReady — the chat session is still active.
        // The agent will be released when CancelChat is received (End Chat / navigate away).
    }

    /// <summary>
    /// Creates an <see cref="OutputBatcher"/>, wires its flush handler to send chat response
    /// lines over SignalR, and delegates to <see cref="ExecuteChatWithOutputAsync"/>.
    /// Extracted from <see cref="RunChatTaskAsync"/> to satisfy S1199 (nested code block).
    /// </summary>
    private async Task<(int exitCode, string? error)> ExecuteWithBatchedOutputAsync(
        ChatPromptMessage message, CancellationToken chatToken)
    {
        await using var outputBatcher = new OutputBatcher();
        outputBatcher.OnFlush += async lines =>
        {
            try
            {
                var response = new ChatResponseMessage
                {
                    SessionId = message.SessionId,
                    Lines = lines.ToList()
                };
                await _connectionLifecycle.WaitForRegistrationAsync(CancellationToken.None);
                await _connectionLifecycle.Connection.InvokeAsync(HubMethodNames.ReportChatResponse, response, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to send chat response lines");
            }
        };

        return await ExecuteChatWithOutputAsync(message, outputBatcher, chatToken);
    }

    public async Task<(int exitCode, string? error)> ExecuteChatWithOutputAsync(
        ChatPromptMessage message, OutputBatcher outputBatcher, CancellationToken chatToken)
    {
        try
        {
            var chatWorkspace = string.IsNullOrEmpty(message.ChatWindowId)
                ? AgentDefaults.ChatWorkspacePath           // backward compat: old SignalR agents
                : Path.Combine(AgentDefaults.ChatWorkspacesRoot, message.ChatWindowId);
            Directory.CreateDirectory(chatWorkspace);

            if (!message.UseResume && message.McpServers is { Count: > 0 })
            {
                McpConfigWriter.WriteConfig(message.McpConfigPath, message.McpServers, _providerType);
                await outputBatcher.AddLineAsync(
                    $"🔌 Wrote MCP config with {message.McpServers.Count} server(s) to {message.McpConfigPath}",
                    chatToken);
            }
            else if (!message.UseResume)
            {
                McpConfigWriter.RemoveStaleConfig(message.McpConfigPath, _providerType, _logger);
            }

            // Write project steering before dispatching to the provider.
            // For Kiro CLI, this must precede the warm-up prompt which triggers session init
            // (and .kiro/steering/ loading). Only written on first prompt (UseResume = false).
            if (!message.UseResume && !string.IsNullOrEmpty(message.ProjectSteeringContent))
            {
                ChatSteeringWriter.Write(message.ProjectSteeringContent, chatWorkspace, _providerType, _claudeRulesDirectory, _openCodeSteeringDirectory);
                await outputBatcher.AddLineAsync("📋 Wrote project steering to workspace", chatToken);
            }
            else if (!message.UseResume && _providerType is (AgentProviderType.ClaudeCode or AgentProviderType.OpenCode))
            {
                // Claude Code's and OpenCode's steering lives in the user's home, outside the workspace:
                // clear the last conversation's, so a chat without steering does not load another project's.
                ChatSteeringWriter.Write(string.Empty, chatWorkspace, _providerType, _claudeRulesDirectory, _openCodeSteeringDirectory);
            }

            if (!message.UseResume && message.ProjectSecrets is { Count: > 0 })
            {
                await outputBatcher.AddLineAsync(ProjectSecretsLine(_providerType, message.ProjectSecrets.Count), chatToken);
            }

            var secrets = ConversationSecrets(message);
            return _providerType switch
            {
                AgentProviderType.OpenCode => await ExecuteChatViaOpenCodeAsync(message, chatWorkspace, outputBatcher, chatToken),
                AgentProviderType.ClaudeCode => await ExecuteChatViaClaudeCodeAsync(message, secrets, chatWorkspace, outputBatcher, chatToken),
                _ => await ExecuteChatViaKiroCliAsync(message, secrets, chatWorkspace, outputBatcher, chatToken)
            };
        }
        catch (OperationCanceledException)
        {
            return (ExitCodes.Cancelled, "Chat cancelled");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Chat execution failed for session {SessionId}", message.SessionId);
            return (ExitCodes.GeneralFailure, ex.Message);
        }
    }

    internal static string ProjectSecretsLine(AgentProviderType providerType, int count) =>
        providerType == AgentProviderType.OpenCode
            ? $"⚠️ OpenCode chats do not pass project secrets to the agent's commands: {count} secret(s) are not set"
            : $"🔐 Loaded {count} project secret(s) for process injection";

    /// <summary>
    /// The credential a Claude Code chat prompt is billed to, from the profile's auth mode the prompt carries (the API
    /// does not know a chat pod's auth mode).
    /// </summary>
    internal static string? ChatCredential(ChatPromptMessage message) =>
        AgentCredentials.For(ProviderTypes.ClaudeCode,
            new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = message.AgentAuthMode ?? string.Empty });

    public async Task ReportChatCompletedAsync(
        string sessionId, int exitCode, string? error,
        string? credential = null, IReadOnlyList<AgentRateLimitObservation>? rateLimits = null)
    {
        try
        {
            var completed = new ChatCompletedMessage
            {
                SessionId = sessionId,
                ExitCode = exitCode,
                Error = error,
                Credential = credential,
                RateLimits = rateLimits,
            };
            await _connectionLifecycle.WaitForRegistrationAsync(CancellationToken.None);
            await _connectionLifecycle.Connection.InvokeAsync(HubMethodNames.ReportChatCompleted, completed,
                CancellationToken.None); // intentional: completion report must reach orchestrator even when chatToken is cancelled
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to report chat completion for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// Runs a chat prompt on OpenCode. Like Claude Code, the provider lives as long as the chat
    /// conversation, because it remembers the session that follow-ups continue.
    /// </summary>
    private async Task<(int exitCode, string? error)> ExecuteChatViaOpenCodeAsync(
        ChatPromptMessage message, string chatWorkspace, OutputBatcher outputBatcher, CancellationToken ct)
    {
        var provider = await GetChatProviderAsync(message, _openCodeProviderFactory);

        var result = await provider.ExecuteAsync(
            new AgentRequest
            {
                Prompt = message.Prompt,
                WorkspacePath = chatWorkspace,
                UseResume = message.UseResume,
                // NOTE [WARNING]: EnvironmentVariables (message.ProjectSecrets) is not forwarded here.
                // Secrets are silently dropped for the OpenCode provider path; the chat prints a notice instead of the "Loaded N secret(s)" line.
                // This is a behavioral regression vs the old process-wide injection which applied to all
                // providers. Fix by adding EnvironmentVariables = message.ProjectSecrets once the
                // OpenCodeAgentProvider's AgentRequest→ProcessStartInfo chain supports per-process injection.
                Timeout = PipelineConstants.DefaultAgentTimeout
            },
            ct,
            onOutputLine: ForwardTo(outputBatcher, ct));

        var exitCode = result.ExitCode;

        // NOTE: Do NOT re-emit result.OutputLines here. The onOutputLine callback
        // already delivered content to the batcher during ExecuteAsync — either via
        // SSE streaming (message.part.updated) or via the HTTP response fallback
        // (when SSE didn't emit). Re-iterating OutputLines causes duplicate display.

        string? error = exitCode != ExitCodes.Success
            ? string.Join("\n", result.OutputLines.TakeLast(3))
            : null;

        return (exitCode, error);
    }

    /// <summary>
    /// Runs a chat prompt on the Claude Code CLI. The provider instance lives as long as the chat
    /// conversation, because it remembers the session to resume: the first prompt (no
    /// <c>UseResume</c>) starts a new provider, follow-ups reuse it. No warm-up is needed.
    /// Project secrets reach the CLI process per call, as with Kiro CLI.
    /// </summary>
    private async Task<(int exitCode, string? error)> ExecuteChatViaClaudeCodeAsync(
        ChatPromptMessage message, IReadOnlyDictionary<string, string>? secrets, string chatWorkspace,
        OutputBatcher outputBatcher, CancellationToken ct)
    {
        var provider = await GetChatProviderAsync(message, _claudeCodeProviderFactory);

        var result = await provider.ExecuteAsync(
            new AgentRequest
            {
                Prompt = message.Prompt,
                WorkspacePath = chatWorkspace,
                UseResume = message.UseResume,
                EnvironmentVariables = secrets,
                Timeout = PipelineConstants.DefaultAgentTimeout
            },
            ct,
            onOutputLine: ForwardTo(outputBatcher, ct));

        // Reported with the completion: a chat counts toward the subscription's usage thresholds.
        if (result.UsageDetails is { RateLimits.Count: > 0 } usage)
            Volatile.Write(ref _lastChatRateLimits, usage.RateLimits);

        string? error = result.ExitCode != ExitCodes.Success
            ? string.Join("\n", result.OutputLines.TakeLast(3))
            : null;

        return (result.ExitCode, error);
    }

    /// <summary>
    /// The conversation's provider: the first prompt (no <c>UseResume</c>) starts a new one,
    /// follow-ups reuse it.
    /// </summary>
    private async Task<IAgentProvider> GetChatProviderAsync(
        ChatPromptMessage message, Func<ChatPromptMessage, IAgentProvider> createProvider)
    {
        IAgentProvider? previous = null;
        IAgentProvider provider;
        lock (_chatProviderLock)
        {
            if (!message.UseResume || _chatProvider is null)
            {
                previous = _chatProvider;
                _chatProvider = createProvider(message);
            }
            provider = _chatProvider;
        }

        if (previous is not null)
            await previous.DisposeAsync();

        return provider;
    }

    /// <summary>
    /// The project secrets for this prompt. Only the first prompt carries them (to limit wire
    /// exposure), so they are kept for the follow-ups of the same conversation.
    /// </summary>
    private IReadOnlyDictionary<string, string>? ConversationSecrets(ChatPromptMessage message)
    {
        lock (_chatProviderLock)
        {
            if (!message.UseResume || message.ProjectSecrets is { Count: > 0 })
                _chatSecrets = message.ProjectSecrets;
            return _chatSecrets;
        }
    }

    /// <summary>
    /// Forwards a provider's output lines to the batcher. Providers call this on their output
    /// thread, where an exception escaping an async void lambda (AddLineAsync cancelled because
    /// the chat ended) would end the agent process.
    /// </summary>
    private Action<string> ForwardTo(OutputBatcher outputBatcher, CancellationToken ct) =>
        line => _ = AddLineSafelyAsync(outputBatcher, line, ct);

    private async Task AddLineSafelyAsync(OutputBatcher outputBatcher, string line, CancellationToken ct)
    {
        try
        {
            await outputBatcher.AddLineAsync(line, ct);
        }
        catch (OperationCanceledException)
        {
            // The chat ended; the line is no longer wanted.
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to forward a chat output line");
        }
    }

    /// <summary>
    /// Disposes the provider of the current chat conversation, if any, and forgets its secrets.
    /// Called when the chat ends and when the executor is disposed on shutdown.
    /// </summary>
    private async Task ReleaseChatProviderAsync()
    {
        IAgentProvider? provider;
        lock (_chatProviderLock)
        {
            provider = _chatProvider;
            _chatProvider = null;
            _chatSecrets = null;
        }

        if (provider is not null)
            await provider.DisposeAsync();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await ReleaseChatProviderAsync();

    private async Task<(int exitCode, string? error)> ExecuteChatViaKiroCliAsync(
        ChatPromptMessage message, IReadOnlyDictionary<string, string>? secrets, string chatWorkspace,
        OutputBatcher outputBatcher, CancellationToken ct)
    {
        // On the first prompt (no --resume), Kiro CLI suppresses response text because
        // tool trust isn't established yet. Send a lightweight warm-up prompt first to
        // establish the session, then send the real prompt with --resume.
        if (!message.UseResume)
        {
            _logger.Information("Sending warm-up prompt to establish chat session");
            // NOTE [WARNING]: Warm-up prompt does not forward environmentVariables (message.ProjectSecrets).
            // If secrets are required during session establishment (e.g. MCP server auth tokens),
            // the warm-up child process will not have them. Safe for now because the warm-up prompt
            // is a throwaway session-initialiser that should not need project secrets, but this
            // asymmetry should be re-evaluated if warm-up behaviour changes.
            await _orchestrator.ExecutePromptAsync(
                AgentDefaults.ChatWarmUpPrompt,
                chatWorkspace,
                useResume: false,
                ct);
        }

        // Execute the actual user prompt (always with --resume after warm-up).
        // Project secrets are passed per-process via environmentVariables — they are not
        // set on the parent process environment.
        var exitCode = await _orchestrator.ExecutePromptAsync(
            message.Prompt,
            chatWorkspace,
            useResume: true,
            ct,
            onOutputLine: async line =>
            {
                var clean = KiroCliLib.Core.AnsiStripper.Strip(line);
                await outputBatcher.AddLineAsync(clean, ct);
            },
            environmentVariables: secrets);

        return (exitCode, null);
    }

    public async Task HandleCancelChatAsync(string sessionId)
    {
        var (activeSessionId, chatTask) = _slotManager.GetChatSlotSnapshot();

        // The orchestrator stops a chat pod by the session ID it started the pod with. The chat slot never holds that
        // one: it holds the ID of the running prompt, which the UI makes anew for each prompt.
        var stopsThisPod = _isChatMode && !string.IsNullOrEmpty(_chatSessionId) && sessionId == _chatSessionId;

        if (!stopsThisPod && activeSessionId != sessionId)
        {
            _logger.Warning("Received CancelChat for {SessionId} but active session is {ActiveSessionId}",
                sessionId, activeSessionId);
            return;
        }

        _logger.Information("Cancelling chat session {SessionId}", sessionId);
        if (stopsThisPod)
            _slotManager.CancelCurrentChat();
        else
            _slotManager.CancelChatIfSession(sessionId);

        if (chatTask is not null)
        {
            // NOTE: [WARNING] Task.Delay(TimeSpan.FromSeconds(10), _hostApplicationLifetime.ApplicationStopping)
            // throws OperationCanceledException immediately if ApplicationStopping is already cancelled at
            // the point this executes (e.g. container SIGTERM races with orchestrator CancelChat message).
            // That OCE propagates out of HandleCancelChatAsync uncaught, skipping the SignalChatEnd() /
            // StopApplication() / _signalAgentReady() calls below and leaving the agent in an inconsistent state.
            // Consider wrapping the Task.WhenAny block with a try/catch(OperationCanceledException) that
            // falls through to the lifecycle completion calls.
            var completed = await Task.WhenAny(chatTask, Task.Delay(_chatTaskCompletionGracePeriod, _hostApplicationLifetime.ApplicationStopping));
            if (completed != chatTask)
                _logger.Warning("Chat task did not complete within timeout after cancellation for session {SessionId}", sessionId);
        }

        // The conversation is over: its Claude Code session must not be resumed by a later chat.
        await ReleaseChatProviderAsync();

        if (_isChatMode)
        {
            // Signal chat end source so ConnectAndRunAsync returns
            _connectionLifecycle.SignalChatEnd();
            // DO NOT call _signalAgentReady — chat pod must not return to idle pool
            _hostApplicationLifetime.StopApplication();
        }
        else
        {
            // Signal ready — the chat session is over, agent can accept jobs again
            await _signalAgentReady();
        }
    }

    /// <summary>
    /// Spec 058 DD7, req 2.4: answers a <c>RequestFetchModels</c> with the models of the tool the request names, which
    /// must be the pod's own tool. Errors are reported as text, never thrown.
    /// </summary>
    public async Task HandleFetchModelsAsync(FetchModelsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = await ListModelsAsync(request);
        try
        {
            await _connectionLifecycle.WaitForRegistrationAsync(CancellationToken.None);
            await _connectionLifecycle.Connection.InvokeAsync(HubMethodNames.ReportFetchModelsResult, response,
                CancellationToken.None); // intentional: the listing is done; the answer must reach the orchestrator
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to report FetchModels result for request {RequestId}", request.RequestId);
        }
    }

    /// <summary>
    /// Spec 058 DD7: the answer to <paramref name="request"/>, in a <c>FetchModels</c> span joined to the update's trace
    /// (<c>TRACEPARENT</c>). The models are normalised (caps, shape) so the answer stays below the hub's message limit
    /// (req 1.2, DV2); a lister gets 25 s.
    /// </summary>
    internal async Task<FetchModelsResponse> ListModelsAsync(FetchModelsRequest request)
    {
        var traceParent = Environment.GetEnvironmentVariable("TRACEPARENT");
        var parentContext = string.IsNullOrEmpty(traceParent)
            ? default
            : PipelineTelemetry.ExtractTraceContext(new Dictionary<string, string> { ["traceparent"] = traceParent });
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("FetchModels", ActivityKind.Internal, parentContext);
        var requested = request.Tool ?? JobTemplateProviderType.Kiro;
        activity?.SetTag("gen_ai.provider.name", requested);

        string error;
        if (AgentChatModeRegistration.ResolveChatProviderType(requested) != _providerType)
        {
            error = $"This pod runs {_providerType}, not {requested}";
        }
        else
        {
            using var timeoutCts = new CancellationTokenSource(_modelListTimeout);
            try
            {
                var models = await _modelLister.ListModelsAsync(request.AuthMode, timeoutCts.Token);
                var entries = AgentModelLists.Normalize(models, out var dropped);
                if (dropped > 0)
                    _logger.Information("Dropped {DroppedCount} of the {ModelCount} reported models before sending", dropped, models.Count);
                activity?.SetTag("model_list.count", entries.Count);
                return new FetchModelsResponse
                {
                    RequestId = request.RequestId,
                    Models = entries.Select(e => new AgentModelInfo { ModelId = e.Name, Description = e.Label ?? "", Efforts = e.Efforts }).ToList(),
                };
            }
            catch (AgentModelListException ex)
            {
                error = ex.Message;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                error = "Listing models timed out";
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to fetch models for request {RequestId}", request.RequestId);
                error = $"Failed to list models: {ex.GetType().Name}";
            }
        }

        activity?.SetStatus(ActivityStatusCode.Error, error);
        return new FetchModelsResponse { RequestId = request.RequestId, Models = [], Error = error };
    }

    public async Task ReportFetchModelsError(string requestId, string error)
    {
        try
        {
            await _connectionLifecycle.WaitForRegistrationAsync(CancellationToken.None);
            await _connectionLifecycle.Connection.InvokeAsync(HubMethodNames.ReportFetchModelsResult, new FetchModelsResponse
            {
                RequestId = requestId,
                Models = [],
                Error = error
            }, CancellationToken.None); // intentional: error report must reach orchestrator regardless of cancellation
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to report FetchModels error for request {RequestId}", requestId);
        }
    }
}
