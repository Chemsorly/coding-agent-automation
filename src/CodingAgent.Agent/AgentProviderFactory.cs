using KiroCliLib.Core;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Agent.KiroCli;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Agent;

/// <summary>
/// Agent-side provider factory that constructs providers from in-memory <see cref="ProviderConfig"/>
/// objects received in the <see cref="JobAssignmentMessage"/>. Uses short-lived tokens (the
/// <c>token</c> setting) instead of <c>privateKeyBase64</c> for GitHub API authentication.
/// <para>
/// This factory does NOT create <see cref="IIssueProvider"/> — all issue operations go through
/// <see cref="OrchestratorProxy"/> via SignalR.
/// </para>
/// </summary>
public sealed class AgentProviderFactory : IProviderFactory
{
    private readonly IKiroCliOrchestrator _orchestrator;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PipelineConfiguration _pipelineConfig;
    private readonly OrchestratorProxy? _orchestratorProxy;
    private readonly ProviderFailureRecorder? _failureRecorder;
    private readonly InRunFallbackSetup? _inRunFallback;
    private readonly IReadOnlyDictionary<string, string> _mcpSecrets;

    public AgentProviderFactory(
        IKiroCliOrchestrator orchestrator,
        IHttpClientFactory httpClientFactory,
        PipelineConfiguration pipelineConfig,
        OrchestratorProxy? orchestratorProxy = null,
        ProviderFailureRecorder? failureRecorder = null,
        InRunFallbackSetup? inRunFallback = null,
        IReadOnlyList<McpServerConfig>? mcpServers = null)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(pipelineConfig);

        _orchestrator = orchestrator;
        _httpClientFactory = httpClientFactory;
        _pipelineConfig = pipelineConfig;
        _orchestratorProxy = orchestratorProxy;
        _failureRecorder = failureRecorder;
        _inRunFallback = inRunFallback;
        _mcpSecrets = TriageSecretMasking.McpSecrets(mcpServers);
    }

    /// <summary>
    /// Not supported on the agent. All issue operations go through <see cref="OrchestratorProxy"/>.
    /// </summary>
    public IIssueProvider CreateIssueProvider(ProviderConfig config)
        => throw new NotSupportedException(
            "Agent workers do not create IIssueProvider instances. " +
            "All issue operations are proxied through the orchestrator via SignalR.");

    public IRepositoryProvider CreateRepositoryProvider(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.ProviderType.Equals(ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase))
            return CreateGitHubRepositoryProvider(config);

        if (config.ProviderType.Equals(ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
            return CreateGitLabRepositoryProvider(config);

        Serilog.Log.Error("Unsupported repository provider type: {ProviderType}", config.ProviderType);
        throw new NotSupportedException(
            $"Unsupported repository provider type: '{config.ProviderType}'");
    }

    /// <summary>
    /// Creates the agent provider <paramref name="config"/> names. With a failure recorder (spec 056 DD13) every
    /// provider is wrapped in <see cref="ProviderFailureRecordingAgentProvider"/>, so every agent call of the job
    /// records a used-up quota or a rejected login. With an in-run fallback for this config (spec 061), the provider
    /// is wrapped in a <see cref="FallbackSwitchingAgentProvider"/> inside the recorder, so the recorder sees only the
    /// final result of a call.
    /// </summary>
    public IAgentProvider CreateAgentProvider(ProviderConfig config)
    {
        var provider = CreateUnwrappedAgentProvider(config);
        if (_failureRecorder is null)
            return provider;
        if (SwitchesInRun(config, provider))
            provider = new FallbackSwitchingAgentProvider(provider, config, _inRunFallback!.Config, _failureRecorder);
        return new ProviderFailureRecordingAgentProvider(provider, _failureRecorder);
    }

    private bool SwitchesInRun(ProviderConfig config, IAgentProvider provider)
    {
        if (_inRunFallback is null || !string.Equals(config.Id, _inRunFallback.MainConfigId, StringComparison.Ordinal))
            return false;
        if (provider is ISwitchableAgentProvider
            && string.Equals(config.ProviderType, _inRunFallback.Config.ProviderType, StringComparison.OrdinalIgnoreCase))
            return true;
        Serilog.Log.Warning(
            "The fallback {FallbackProvider} cannot switch inside the run of {Provider}; the run ends and is queued again if its credential is refused",
            _inRunFallback.Config.ProviderType, config.ProviderType);
        return false;
    }

    private IAgentProvider CreateUnwrappedAgentProvider(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.ProviderType.Equals(ProviderTypes.KiroCli, StringComparison.OrdinalIgnoreCase))
            return CreateKiroCliAgentProvider(config);

        if (config.ProviderType.Equals(AgentDefaults.OpenCodeHttpClientName, StringComparison.OrdinalIgnoreCase))
            return CreateOpenCodeAgentProvider(config);

        if (config.ProviderType.Equals(ProviderTypes.ClaudeCode, StringComparison.OrdinalIgnoreCase))
            return CreateClaudeCodeAgentProvider(config);

        Serilog.Log.Error("Unsupported agent provider type: {ProviderType}", config.ProviderType);
        throw new NotSupportedException(
            $"Unsupported agent provider type: '{config.ProviderType}'");
    }

    public Task<IPipelineProvider> CreatePipelineProviderAsync(ProviderConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.ProviderType.Equals(ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<IPipelineProvider>(CreateGitHubPipelineProvider(config));

        if (config.ProviderType.Equals(ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<IPipelineProvider>(CreateGitLabPipelineProvider(config));

        Serilog.Log.Error("Unsupported pipeline provider type: {ProviderType}", config.ProviderType);
        throw new NotSupportedException(
            $"Unsupported pipeline provider type: '{config.ProviderType}'");
    }

    private GitHubRepositoryProvider CreateGitHubRepositoryProvider(ProviderConfig config)
    {
        ProviderFactory.ValidateRequiredSettings(config,
            ProviderSettingKeys.ApiUrl,
            ProviderSettingKeys.Owner,
            ProviderSettingKeys.Repo,
            ProviderSettingKeys.BaseBranch);
        var apiUrl = config.Settings[ProviderSettingKeys.ApiUrl];
        var owner = config.Settings[ProviderSettingKeys.Owner];
        var repo = config.Settings[ProviderSettingKeys.Repo];
        var baseBranch = config.Settings[ProviderSettingKeys.BaseBranch];
        var connection = new GitHubConnectionInfo(apiUrl, owner, repo);

        if (_orchestratorProxy is not null)
        {
            // Use the correct ProviderKind based on the config's role so the orchestrator
            // generates a token scoped to the correct repository.
            var kind = config.RepositoryRole == RepositoryRole.Brain
                ? ProviderKind.Brain
                : ProviderKind.Repository;

            Func<CancellationToken, Task<string>> tokenProvider =
                ct => _orchestratorProxy.RequestTokenRefreshAsync(kind, ct);
            return new GitHubRepositoryProvider(connection, tokenProvider, baseBranch);
        }

        ProviderFactory.ValidateRequiredSettings(config, ProviderSettingKeys.Token);
        return new GitHubRepositoryProvider(connection, config.Settings[ProviderSettingKeys.Token], baseBranch);
    }

    private KiroCliAgentProvider CreateKiroCliAgentProvider(ProviderConfig config)
    {
        var model = ProviderConfigRoute.ModelOf(config);
        var executablePath = ResolveCliPath(AgentDefaults.EnvKiroCliPath, AgentDefaults.KiroCliPath);
        var agentName = config.Settings.GetValueOrDefault(ProviderSettingKeys.AgentName);
        var effort = ProviderConfigRoute.EffortOf(config);
        var lightModel = ProviderConfigRoute.LightModelOf(config);
        var lightEffort = ProviderConfigRoute.LightEffortOf(config);

        // The injected orchestrator runs the default CLI path with no model, effort or agent flags. A
        // provider that sets any of them gets its own orchestrator, so every run, shared or isolated,
        // carries them.
        var runConfig = KiroCliAgentProvider.CreateRunConfiguration(executablePath, model, agentName, effort);
        var orchestrator = runConfig.Model is null && runConfig.Effort is null && runConfig.AgentName is null
                           && executablePath == AgentDefaults.KiroCliPath
            ? _orchestrator
            : new KiroCliOrchestrator(runConfig, Serilog.Log.Logger);
        return new KiroCliAgentProvider(orchestrator, Serilog.Log.Logger, model, executablePath, effort, agentName, lightModel, lightEffort);
    }

    /// <summary>
    /// Builds a <see cref="ClaudeCodeAgentProvider"/>. The executable path comes from
    /// <c>CLAUDE_CLI_PATH</c> when set, otherwise the image default. Credentials come from the pod environment.
    /// </summary>
    private ClaudeCodeAgentProvider CreateClaudeCodeAgentProvider(ProviderConfig config)
    {
        var executablePath = ResolveCliPath(AgentDefaults.EnvClaudeCliPath, AgentDefaults.ClaudeCliPath);

        return new ClaudeCodeAgentProvider(
            Serilog.Log.Logger,
            ProviderConfigRoute.ModelOf(config),
            executablePath,
            ProviderConfigRoute.EffortOf(config),
            config.Settings.GetValueOrDefault(ProviderSettingKeys.AuthMode),
            config.Settings.GetValueOrDefault(ProviderSettingKeys.McpConfigPath),
            ProviderConfigRoute.LightModelOf(config),
            ProviderConfigRoute.LightEffortOf(config))
        {
            McpSecrets = _mcpSecrets
        };
    }

    /// <summary>
    /// Returns the value of <paramref name="environmentVariable"/> when it is set and not whitespace,
    /// otherwise returns <paramref name="defaultPath"/>.
    /// </summary>
    internal static string ResolveCliPath(string environmentVariable, string defaultPath)
    {
        var envValue = Environment.GetEnvironmentVariable(environmentVariable);
        return !string.IsNullOrWhiteSpace(envValue) ? envValue : defaultPath;
    }

    private OpenCodeAgentProvider CreateOpenCodeAgentProvider(ProviderConfig config)
    {
        // A blank Base URL (the UI saves "" when the field is cleared) keeps the client's address.
        var configuredBaseUrl = config.Settings.GetValueOrDefault(ProviderSettingKeys.BaseUrl);
        if (string.IsNullOrWhiteSpace(configuredBaseUrl))
            configuredBaseUrl = null;
        var baseUrl = configuredBaseUrl ?? AgentDefaults.OpenCodeBaseUrl;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            Serilog.Log.Error("Provider '{DisplayName}' has invalid baseUrl: '{BaseUrl}'", config.DisplayName, baseUrl);
            throw new ArgumentException(
                $"Provider '{config.DisplayName}' has invalid baseUrl: '{baseUrl}'.",
                nameof(config));
        }

        // Validate password is available at construction time
        var openCodePassword = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        if (openCodePassword is null)
        {
            Serilog.Log.Error("OPENCODE_SERVER_PASSWORD not set");
            throw new InvalidOperationException("OPENCODE_SERVER_PASSWORD not set.");
        }

        var model = ProviderConfigRoute.ModelOf(config);
        // A configured Base URL overrides the client's address (OPENCODE_BASE_URL or the default).
        // The effort is the model's variant name, passed as-is (not an AgentEffortLevel: OpenCode names its own).
        return new OpenCodeAgentProvider(_httpClientFactory, Serilog.Log.Logger, model, configuredBaseUrl, ProviderConfigRoute.LightModelOf(config),
            config.Settings.GetValueOrDefault(ProviderSettingKeys.Effort),
            config.Settings.GetValueOrDefault(ProviderSettingKeys.LightEffort))
        {
            McpSecrets = _mcpSecrets
        };
    }

    private GitHubActionsPipelineProvider CreateGitHubPipelineProvider(ProviderConfig config)
    {
        ProviderFactory.ValidateRequiredSettings(config,
            ProviderSettingKeys.ApiUrl,
            ProviderSettingKeys.Owner,
            ProviderSettingKeys.Repo);
        var apiUrl = config.Settings[ProviderSettingKeys.ApiUrl];
        var owner = config.Settings[ProviderSettingKeys.Owner];
        var repo = config.Settings[ProviderSettingKeys.Repo];
        var connection = new GitHubConnectionInfo(apiUrl, owner, repo);

        if (_orchestratorProxy is not null)
        {
            Func<CancellationToken, Task<string>> tokenProvider =
                ct => _orchestratorProxy.RequestTokenRefreshAsync(ProviderKind.Pipeline, ct);
            return new GitHubActionsPipelineProvider(
                connection, tokenProvider, _pipelineConfig.ExternalCiPollInterval);
        }

        ProviderFactory.ValidateRequiredSettings(config, ProviderSettingKeys.Token);
        return new GitHubActionsPipelineProvider(
            connection, config.Settings[ProviderSettingKeys.Token], _pipelineConfig.ExternalCiPollInterval);
    }

    private GitLabRepositoryProvider CreateGitLabRepositoryProvider(ProviderConfig config)
    {
        ProviderFactory.ValidateRequiredSettings(config,
            ProviderSettingKeys.ApiUrl,
            ProviderSettingKeys.ProjectId);
        var apiUrl = config.Settings[ProviderSettingKeys.ApiUrl];
        var projectId = ProviderFactory.ParseProjectId(config);
        var baseBranch = config.Settings.TryGetValue(ProviderSettingKeys.BaseBranch, out var bb)
            && !string.IsNullOrWhiteSpace(bb) ? bb : ProviderSettingKeys.DefaultBaseBranch;

        if (_orchestratorProxy is not null)
        {
            var kind = config.RepositoryRole == RepositoryRole.Brain
                ? ProviderKind.Brain
                : ProviderKind.Repository;
            Func<CancellationToken, Task<string>> tokenProvider =
                ct => _orchestratorProxy.RequestTokenRefreshAsync(kind, ct);
            return new GitLabRepositoryProvider(apiUrl, tokenProvider, projectId, baseBranch);
        }

        ProviderFactory.ValidateRequiredSettings(config, ProviderSettingKeys.Token);
        return new GitLabRepositoryProvider(apiUrl, config.Settings[ProviderSettingKeys.Token], projectId, baseBranch);
    }

    private GitLabCiPipelineProvider CreateGitLabPipelineProvider(ProviderConfig config)
    {
        ProviderFactory.ValidateRequiredSettings(config,
            ProviderSettingKeys.ApiUrl,
            ProviderSettingKeys.ProjectId);
        var apiUrl = config.Settings[ProviderSettingKeys.ApiUrl];
        var projectId = ProviderFactory.ParseProjectId(config);

        if (_orchestratorProxy is not null)
        {
            Func<CancellationToken, Task<string>> tokenProvider =
                ct => _orchestratorProxy.RequestTokenRefreshAsync(ProviderKind.Pipeline, ct);
            return new GitLabCiPipelineProvider(apiUrl, tokenProvider, projectId, _pipelineConfig.ExternalCiPollInterval);
        }

        ProviderFactory.ValidateRequiredSettings(config, ProviderSettingKeys.Token);
        return new GitLabCiPipelineProvider(apiUrl, config.Settings[ProviderSettingKeys.Token], projectId, _pipelineConfig.ExternalCiPollInterval);
    }

}
