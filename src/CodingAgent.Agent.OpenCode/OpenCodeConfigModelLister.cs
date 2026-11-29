using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Spec 058 D4, req 2.7, DD7: lists the models of the OpenCode config the pod received (<c>OPENCODE_CONFIG_CONTENT</c>,
/// else the file the entrypoint wrote). Only <c>provider/model</c> names and model names leave the pod; the config text
/// is never logged.
/// </summary>
public sealed class OpenCodeConfigModelLister(
    Func<string, string?> getEnvironmentVariable, Func<string, string?> readFileOrNull) : IAgentModelLister
{
    /// <summary>The variable the job carries the config Secret key in.</summary>
    public const string ConfigContentVariable = "OPENCODE_CONFIG_CONTENT";

    /// <summary>Where the OpenCode entrypoint writes the config.</summary>
    public const string ConfigFilePath = "/home/ubuntu/.config/opencode/opencode.json";

    internal const string NoConfigText = "No OpenCode config in the pod";

    /// <summary>The production lister: the process environment and the entrypoint's file.</summary>
    public static OpenCodeConfigModelLister ForPod() => new(
        Environment.GetEnvironmentVariable,
        path => File.Exists(path) ? File.ReadAllText(path) : null);

    /// <inheritdoc />
    public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var json = getEnvironmentVariable(ConfigContentVariable);
        if (string.IsNullOrWhiteSpace(json))
            json = readFileOrNull(ConfigFilePath);
        if (string.IsNullOrWhiteSpace(json))
            throw new AgentModelListException(NoConfigText);
        return Task.FromResult(OpenCodeConfigModels.Parse(json));
    }
}
