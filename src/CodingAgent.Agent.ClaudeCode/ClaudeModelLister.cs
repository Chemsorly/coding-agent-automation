using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.ClaudeCode;

/// <summary>
/// Spec 058 D2, req 2.6, DD7: lists Claude Code's models by starting
/// <c>claude -p --input-format stream-json --output-format stream-json --verbose</c>, sending one <c>initialize</c>
/// control request and reading its answer; no prompt is sent and no model call is made. The credential is the
/// subscription token when the pod has one, else the API key (Q2: a present token never falls back to the key).
/// Spec 061: an API-key list is fetched from Anthropic's models endpoint with the pod's API key instead.
/// </summary>
public sealed class ClaudeModelLister : IAgentModelLister
{
    private const int MaxLines = 200;
    private const int MaxBytes = 1024 * 1024;
    private const int MaxStderrLength = 300;
    private const int MaxPages = 20;
    internal const string NoAnswerText = "Claude Code did not answer the model request";
    internal const string ModelsEndpoint = "https://api.anthropic.com/v1/models";
    internal const string AnthropicVersion = "2026-10-21";
    internal const string NoApiKeyText = "No Claude API key in the pod: set claude-api-key in the agent Secret";

    private static readonly string[] EffortLevels = ["low", "medium", "high", "xhigh", "max"];

    private readonly string _cliPath;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly IClaudeProcessLauncher _launcher;
    private readonly HttpMessageHandler? _modelsHandler;

    public ClaudeModelLister(string cliPath, Func<string, string?> getEnvironmentVariable)
        : this(cliPath, getEnvironmentVariable, SystemClaudeProcessLauncher.Instance, null)
    {
    }

    internal ClaudeModelLister(string cliPath, Func<string, string?> getEnvironmentVariable, IClaudeProcessLauncher launcher)
        : this(cliPath, getEnvironmentVariable, launcher, null)
    {
    }

    internal ClaudeModelLister(
        string cliPath,
        Func<string, string?> getEnvironmentVariable,
        IClaudeProcessLauncher launcher,
        HttpMessageHandler? modelsHandler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliPath);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(launcher);
        _cliPath = cliPath;
        _getEnvironmentVariable = getEnvironmentVariable;
        _launcher = launcher;
        _modelsHandler = modelsHandler;
    }

    /// <summary>The tool's models; throws <see cref="AgentModelListException"/> on failure.</summary>
    public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct) => ListModelsAsync(null, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(string? authMode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(authMode))
        {
            var credential = ClaudeCodeCredentials.Resolve(ClaudeCodeAuthModes.Subscription, _getEnvironmentVariable)
                ?? ClaudeCodeCredentials.Resolve(ClaudeCodeAuthModes.ApiKey, _getEnvironmentVariable);
            return await ListWithHandshakeAsync(credential, ct);
        }

        if (string.Equals(authMode.Trim(), ClaudeCodeAuthModes.ApiKey, StringComparison.OrdinalIgnoreCase))
            return await ListApiKeyModelsAsync(ct);

        return await ListWithHandshakeAsync(
            ClaudeCodeCredentials.Resolve(ClaudeCodeAuthModes.Subscription, _getEnvironmentVariable), ct);
    }

    private async Task<IReadOnlyList<AgentModelInfo>> ListWithHandshakeAsync(ClaudeCredential? credential, CancellationToken ct)
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "caa-models-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        try
        {
            return await RunAsync(BuildStartInfo(workingDirectory, credential), ct);
        }
        finally
        {
            TryDelete(workingDirectory);
        }
    }

    private async Task<IReadOnlyList<AgentModelInfo>> ListApiKeyModelsAsync(CancellationToken ct)
    {
        var credential = ClaudeCodeCredentials.Resolve(ClaudeCodeAuthModes.ApiKey, _getEnvironmentVariable)
            ?? throw new AgentModelListException(NoApiKeyText);

        using var client = _modelsHandler is null ? new HttpClient() : new HttpClient(_modelsHandler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(20);

        var models = new List<AgentModelInfo>();
        string? lastId = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = ModelsEndpoint + "?limit=1000&lifecycle%5B%5D=active";
            if (page > 0)
                url += "&after_id=" + Uri.EscapeDataString(lastId!);
            var parsed = await ReadPageAsync(client, url, credential.Value, ct);
            models.AddRange(parsed.Models);
            if (!parsed.HasMore || string.IsNullOrEmpty(parsed.LastId))
                break;
            lastId = parsed.LastId;
        }

        return models;
    }

    private async Task<(List<AgentModelInfo> Models, bool HasMore, string? LastId)> ReadPageAsync(
        HttpClient client, string url, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Add("anthropic-version", AnthropicVersion);
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new AgentModelListException($"The Anthropic models endpoint answered HTTP {(int)response.StatusCode}");
            var json = await response.Content.ReadAsStringAsync(ct);
            return ParsePage(json);
        }
        catch (HttpRequestException ex)
        {
            throw new AgentModelListException($"Could not reach the Anthropic models endpoint: {ex.GetType().Name}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentModelListException("Could not reach the Anthropic models endpoint: timeout");
        }
        catch (JsonException)
        {
            throw new AgentModelListException("The Anthropic models endpoint sent an unreadable answer");
        }
    }

    internal static (List<AgentModelInfo> Models, bool HasMore, string? LastId) ParsePage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
            throw new AgentModelListException("The Anthropic models endpoint sent an unreadable answer");

        var models = new List<AgentModelInfo>();
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || Text(entry, "id") is not { Length: > 0 } id)
                continue;
            entry.TryGetProperty("capabilities", out var capabilities);
            models.Add(new AgentModelInfo
            {
                ModelId = id,
                Description = Text(entry, "display_name") ?? "",
                Efforts = EffortsOf(capabilities),
            });
        }

        var hasMore = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
        return (models, hasMore, Text(root, "last_id"));
    }

    internal static IReadOnlyList<string>? EffortsOf(JsonElement capabilities)
    {
        if (capabilities.ValueKind != JsonValueKind.Object
            || !capabilities.TryGetProperty("effort", out var effort)
            || effort.ValueKind != JsonValueKind.Object
            || !effort.TryGetProperty("supported", out var supported)
            || supported.ValueKind != JsonValueKind.True)
            return null;

        var levels = new List<string>();
        foreach (var level in EffortLevels)
        {
            if (effort.TryGetProperty(level, out var value)
                && value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("supported", out var levelSupported)
                && levelSupported.ValueKind == JsonValueKind.True)
                levels.Add(level);
        }

        return levels.Count > 0 ? levels : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private ProcessStartInfo BuildStartInfo(string workingDirectory, ClaudeCredential? credential)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _cliPath,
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
        foreach (var arg in new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose" })
            startInfo.ArgumentList.Add(arg);

        // Removes OTEL settings (the export token) and the pipeline's AGENT_CLAUDE_* credentials.
        ChildProcessEnvironment.StripTelemetry(startInfo);
        startInfo.Environment["DISABLE_AUTOUPDATER"] = "1";
        ClaudeCodeCredentials.Apply(startInfo.Environment, credential);
        return startInfo;
    }

    private async Task<IReadOnlyList<AgentModelInfo>> RunAsync(ProcessStartInfo startInfo, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<IReadOnlyList<AgentModelInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = 0;
        long bytes = 0;
        string? lastStderr = null;

        void OnStdout(string line)
        {
            if (answer.Task.IsCompleted)
                return;
            lines++;
            bytes += Encoding.UTF8.GetByteCount(line);
            try
            {
                if (ClaudeInitializeModels.Parse(line) is { } models)
                    answer.TrySetResult(models);
                else if (lines >= MaxLines || bytes > MaxBytes)
                    answer.TrySetException(new AgentModelListException(NoAnswerText));
            }
            catch (AgentModelListException ex)
            {
                answer.TrySetException(ex);
            }
        }

        using var process = _launcher.Start(startInfo, OnStdout, line => lastStderr = line);
        try
        {
            await process.WriteStdinAndCloseAsync(ClaudeInitializeModels.RequestLine, ct);
        }
        catch (IOException)
        {
            // The CLI exited before reading stdin; its stderr says why.
        }

        var exit = process.WaitForExitAsync(ct);
        if (await Task.WhenAny(answer.Task, exit) == answer.Task)
        {
            process.Terminate();
            return await answer.Task;
        }

        var exitCode = await exit;
        if (answer.Task.IsCompleted)
            return await answer.Task;
        if (string.IsNullOrWhiteSpace(lastStderr))
            throw new AgentModelListException($"Claude Code exited with code {exitCode} without answering the model request");
        throw new AgentModelListException(lastStderr.Length > MaxStderrLength ? lastStderr[..MaxStderrLength] : lastStderr);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: the pod is thrown away after the fetch.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort, as above.
        }
    }
}
