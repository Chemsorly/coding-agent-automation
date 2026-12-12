using System.Net.Http.Headers;
using System.Text;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Spec 058 D4, req 2.7, DD7: lists the models of the OpenCode config the pod received (<c>OPENCODE_CONFIG_CONTENT</c>,
/// else the file the entrypoint wrote). Only <c>provider/model</c> names, model names and variant names leave the pod;
/// the config text is never logged.
/// <para>
/// Each model's efforts are its OpenCode variants, read from the pod's OpenCode server (<c>GET /api/model</c>, which
/// the entrypoint starts before the agent): OpenCode builds them from the provider and the config, so the config alone
/// does not name them. When that call fails, the models are listed without efforts.
/// </para>
/// </summary>
public sealed class OpenCodeConfigModelLister(
    Func<string, string?> getEnvironmentVariable,
    Func<string, string?> readFileOrNull,
    Func<CancellationToken, Task<string?>>? listServerModels = null) : IAgentModelLister
{
    /// <summary>The variable the job carries the config Secret key in.</summary>
    public const string ConfigContentVariable = "OPENCODE_CONFIG_CONTENT";

    /// <summary>Where the OpenCode entrypoint writes the config.</summary>
    public const string ConfigFilePath = "/home/ubuntu/.config/opencode/opencode.json";

    /// <summary>How long the server's model list may take.</summary>
    internal static readonly TimeSpan ServerCallTimeout = TimeSpan.FromSeconds(30);

    internal const string NoConfigText = "No OpenCode config in the pod";

    /// <summary>The production lister: the process environment, the entrypoint's file and the pod's OpenCode server.</summary>
    public static OpenCodeConfigModelLister ForPod() => new(
        Environment.GetEnvironmentVariable,
        path => File.Exists(path) ? File.ReadAllText(path) : null,
        GetServerModelsAsync);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var json = getEnvironmentVariable(ConfigContentVariable);
        if (string.IsNullOrWhiteSpace(json))
            json = readFileOrNull(ConfigFilePath);
        if (string.IsNullOrWhiteSpace(json))
            throw new AgentModelListException(NoConfigText);

        var models = OpenCodeConfigModels.Parse(json);
        if (listServerModels is null || await listServerModels(ct) is not { } serverModels)
            return models;

        var variants = OpenCodeModelVariants.Parse(serverModels);
        return models
            .Select(m => variants.TryGetValue(m.ModelId, out var names) && names.Count > 0 ? m with { Efforts = names } : m)
            .ToList();
    }

    /// <summary>
    /// <c>GET /api/model</c> on the pod's OpenCode server (<c>OPENCODE_BASE_URL</c>, else the default address, with the
    /// password the entrypoint generated); null when the server cannot be reached or fails (the list then has no
    /// efforts, which is not an error). The body is returned unread and never logged: it holds provider API keys.
    /// </summary>
    private static async Task<string?> GetServerModelsAsync(CancellationToken ct)
    {
        var baseUrl = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeBaseUrl);
        var password = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? AgentDefaults.OpenCodeBaseUrl : baseUrl) };
            if (!string.IsNullOrEmpty(password))
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{password}")));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ServerCallTimeout);
            using var response = await client.GetAsync("/api/model", timeout.Token);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(timeout.Token) : null;
        }
        catch (Exception ex) when ((ex is HttpRequestException or UriFormatException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
