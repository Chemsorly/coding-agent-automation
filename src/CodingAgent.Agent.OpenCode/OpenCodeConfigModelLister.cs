using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Spec 058 D4, req 2.7, DD7: lists the models of the OpenCode config the pod received (<c>OPENCODE_CONFIG_CONTENT</c>,
/// else the file the entrypoint wrote). Only <c>provider/model</c> names, model names and variant names leave the pod;
/// the config text is never logged.
/// <para>
/// Each model's efforts are its OpenCode variants, read per provider from <c>opencode models &lt;provider&gt; --verbose</c>
/// (OpenCode builds them from the provider and the config, so the config alone does not name them). That call runs
/// with the pod's environment, so it sees the same config. When it fails, the models are listed without efforts.
/// </para>
/// </summary>
public sealed class OpenCodeConfigModelLister(
    Func<string, string?> getEnvironmentVariable,
    Func<string, string?> readFileOrNull,
    Func<string, CancellationToken, Task<string?>>? listProviderModels = null) : IAgentModelLister
{
    /// <summary>The variable the job carries the config Secret key in.</summary>
    public const string ConfigContentVariable = "OPENCODE_CONFIG_CONTENT";

    /// <summary>Where the OpenCode entrypoint writes the config.</summary>
    public const string ConfigFilePath = "/home/ubuntu/.config/opencode/opencode.json";

    /// <summary>The OpenCode CLI in the agent image (<c>dockerfiles/agent.Dockerfile</c> installs it there).</summary>
    public const string CliPath = "/usr/local/bin/opencode";

    internal const string NoConfigText = "No OpenCode config in the pod";

    /// <summary>The production lister: the process environment, the entrypoint's file and the OpenCode CLI.</summary>
    public static OpenCodeConfigModelLister ForPod() => new(
        Environment.GetEnvironmentVariable,
        path => File.Exists(path) ? File.ReadAllText(path) : null,
        RunModelsCommandAsync);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var json = getEnvironmentVariable(ConfigContentVariable);
        if (string.IsNullOrWhiteSpace(json))
            json = readFileOrNull(ConfigFilePath);
        if (string.IsNullOrWhiteSpace(json))
            throw new AgentModelListException(NoConfigText);

        var models = OpenCodeConfigModels.Parse(json);
        if (listProviderModels is null)
            return models;

        var variants = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var provider in models.Select(m => m.ModelId[..m.ModelId.IndexOf('/', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (await listProviderModels(provider, ct) is { } output)
            {
                foreach (var (name, names) in OpenCodeModelVariants.Parse(output))
                    variants[name] = names;
            }
        }

        return models
            .Select(m => variants.TryGetValue(m.ModelId, out var names) && names.Count > 0 ? m with { Efforts = names } : m)
            .ToList();
    }

    /// <summary>
    /// Runs <c>opencode models &lt;provider&gt; --verbose</c> and returns its output; null when it cannot start or fails
    /// (the list then has no efforts, which is not an error).
    /// </summary>
    private static async Task<string?> RunModelsCommandAsync(string provider, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = CliPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "models", provider, "--verbose" })
            psi.ArgumentList.Add(arg);
        ChildProcessEnvironment.StripTelemetry(psi);

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            await errors;
            return process.ExitCode == 0 ? await output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
