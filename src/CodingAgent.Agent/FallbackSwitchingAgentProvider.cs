using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Agent;

/// <summary>
/// Spec 061: a provider decorator that switches a refused call to the job's fallback route settings in place and
/// repeats the call once on that fallback. One switch per run, one repeat per refused call (R5).
/// </summary>
public sealed class FallbackSwitchingAgentProvider : IAgentProvider, IReportsRateLimits
{
    private readonly IAgentProvider _inner;
    private readonly ProviderConfig _fallbackConfig;
    private readonly ProviderFailureRecorder _recorder;
    private readonly string _fromName;
    private readonly string _toName;
    private readonly string _toModel;
    private readonly SemaphoreSlim _switchLock = new(1, 1);
    private int _generation;

    public FallbackSwitchingAgentProvider(
        IAgentProvider inner,
        ProviderConfig mainConfig,
        ProviderConfig fallbackConfig,
        ProviderFailureRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(mainConfig);
        ArgumentNullException.ThrowIfNull(fallbackConfig);
        ArgumentNullException.ThrowIfNull(recorder);
        if (inner is not ISwitchableAgentProvider)
            throw new ArgumentException("The provider cannot switch its settings.", nameof(inner));
        _inner = inner;
        _fallbackConfig = fallbackConfig;
        _recorder = recorder;
        _fromName = AgentCredentials.DisplayName(
            AgentCredentials.For(mainConfig.ProviderType, mainConfig.Settings) ?? "unknown");
        _toName = AgentCredentials.DisplayName(
            AgentCredentials.For(fallbackConfig.ProviderType, fallbackConfig.Settings) ?? "unknown");
        _toModel = ProviderConfigRoute.ModelOf(fallbackConfig) ?? "auto";
    }

    public const string SwitchNote = "The previous attempt stopped because the model provider refused it (quota or login); you now run on another model. Continue the task.\n\n";

    public IAgentProvider Inner => _inner;

    public AgentProviderType ProviderType => _inner.ProviderType;
    public string? Model => _inner.Model;
    public string? LightModel => _inner.LightModel;
    public string McpConfigPath => _inner.McpConfigPath;
    public bool SupportsParallelExecution => _inner.SupportsParallelExecution;
    public IReadOnlyList<string> PipelineInjectedPaths => _inner.PipelineInjectedPaths;
    public bool SupportsVisionInput => _inner.SupportsVisionInput;

    public Action<IReadOnlyList<AgentRateLimitObservation>>? RateLimitsObserved
    {
        get => (_inner as IReportsRateLimits)?.RateLimitsObserved;
        set
        {
            if (_inner is IReportsRateLimits reporting)
                reporting.RateLimitsObserved = value;
        }
    }

    public AgentHealthStatus GetHealthStatus() => _inner.GetHealthStatus();

    public Task EnsureSessionAsync(WorkspacePath workspacePath, CancellationToken ct) =>
        _inner.EnsureSessionAsync(workspacePath, ct);

    public async Task<AgentResult> ExecuteAsync(AgentRequest request, CancellationToken ct, Action<string>? onOutputLine = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var generation = Volatile.Read(ref _generation);
        var model = request.AppliesLightTier && _inner.LightModel is { } lightModel ? lightModel : _inner.Model;
        var result = await _inner.ExecuteAsync(request, ct, onOutputLine);
        if (generation != 0 || !IsRefusal(result))
            return result;
        await SwitchOnceAsync(new SwitchContext(request, result, model, onOutputLine), ct);
        return await _inner.ExecuteAsync(BuildSwitchRequest(request), ct, onOutputLine);
    }

    private static bool IsRefusal(AgentResult r) =>
        r.ErrorCategory is AgentErrorCategory.ProviderQuotaExhausted or AgentErrorCategory.PermanentAuthFailure;

    private sealed record SwitchContext(
        AgentRequest Request,
        AgentResult Result,
        string? Model,
        Action<string>? OnOutputLine);

    private async Task SwitchOnceAsync(SwitchContext context, CancellationToken ct)
    {
        await _switchLock.WaitAsync(ct);
        try
        {
            if (_generation != 0)
                return;
            ((ISwitchableAgentProvider)_inner).SwitchTo(_fallbackConfig);
            Volatile.Write(ref _generation, 1);
            var failure = ProviderFailureRecordingAgentProvider.FailureOf(context.Result, _inner.ProviderType) with
            {
                Model = context.Model
            };
            var step = Activity.Current?.GetTagItem("pipeline.phase") as string ?? "unknown";
            _recorder.ReportFallbackSwitch(
                new CredentialFallbackReport(failure, step, DateTimeOffset.UtcNow),
                context.Request.EnvironmentVariables);
            context.OnOutputLine?.Invoke(
                $"🔀 {_fromName} refused the call ({failure.Category}); continuing on {_toName} · {_toModel}.");
            Activity.Current?.AddEvent(new ActivityEvent("agent.fallback_switch", tags: new ActivityTagsCollection
            {
                ["gen_ai.request.model"] = _toModel,
                ["pipeline.phase"] = step
            }));
            Serilog.Log.ForContext("FallbackStage", "in_run").Information(
                "Switched to the fallback route with {Model} at {Step}: {FallbackReason}",
                _toModel,
                step,
                failure.Category);
        }
        finally
        {
            _switchLock.Release();
        }
    }

    internal static AgentRequest BuildSwitchRequest(AgentRequest original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return new AgentRequest
        {
            Prompt = original.UseResume || original.ResumeSessionId is not null
                ? SwitchNote + original.Prompt
                : original.Prompt,
            WorkspacePath = original.WorkspacePath,
            Timeout = original.Timeout,
            UseResume = original.UseResume,
            ResumeSessionId = original.ResumeSessionId,
            ImagePaths = original.ImagePaths,
            EnvironmentVariables = original.EnvironmentVariables,
            EffortOverride = original.EffortOverride,
            UseLightTier = original.UseLightTier
        };
    }

    public Task KillAsync() => _inner.KillAsync();

    public async Task ValidateAsync(CancellationToken ct) => await _inner.ValidateAsync(ct);

    public Task<string?> GetLatestSessionIdAsync(WorkspacePath workspacePath, CancellationToken ct) =>
        _inner.GetLatestSessionIdAsync(workspacePath, ct);

    // NOTE [WARNING] DisposeAsync disposes _switchLock with no guard for in-flight ExecuteAsync calls; if a call is
    // waiting in _switchLock.WaitAsync(ct) (line 95) or holding the lock in SwitchOnceAsync when DisposeAsync runs,
    // the Release() in the finally at line 125 (or WaitAsync) throws ObjectDisposedException on the disposed
    // SemaphoreSlim, masking the shutdown/cancellation result.
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _inner.DisposeAsync();
        }
        finally
        {
            _switchLock.Dispose();
        }
    }
}
