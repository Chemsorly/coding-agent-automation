using System.Diagnostics;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.ModelListing;

/// <summary>
/// Spec 058 DD7, req 2.5: lists Kiro's models with <c>kiro-cli chat --list-models --format json</c> (moved unchanged
/// from <c>ChatJobExecutor</c>).
/// </summary>
internal sealed class KiroModelLister(Func<ProcessStartInfo, Process?> processStarter) : IAgentModelLister
{
    private const int MaxStderrLength = 300;

    /// <summary>The tool's models; throws <see cref="AgentModelListException"/> on failure.</summary>
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable(AgentDefaults.EnvKiroCliPath) ?? AgentDefaults.KiroCliPath,
            Arguments = "chat --list-models --format json",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        ChildProcessEnvironment.StripTelemetry(psi);

        using var process = processStarter(psi)
            ?? throw new AgentModelListException("Failed to start kiro-cli process.");

        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
        {
            var stderr = await process.StandardError.ReadToEndAsync(CancellationToken.None); // intentional: process already exited; ct may be expired
            var trimmed = stderr.Length > MaxStderrLength ? stderr[..MaxStderrLength] : stderr;
            throw new AgentModelListException($"kiro-cli exited with code {process.ExitCode}: {trimmed}");
        }

        return KiroModelListParser.Parse(output);
    }

    /// <inheritdoc />
    Task<IReadOnlyList<AgentModelInfo>> IAgentModelLister.ListModelsAsync(string? authMode, CancellationToken ct) =>
        ListModelsAsync(ct);
}
