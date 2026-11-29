using System.Diagnostics;
using System.Text;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.ClaudeCode;

/// <summary>
/// Spec 058 D2, req 2.6, DD7: lists Claude Code's models by starting
/// <c>claude -p --input-format stream-json --output-format stream-json --verbose</c>, sending one <c>initialize</c>
/// control request and reading its answer; no prompt is sent and no model call is made. The credential is the
/// subscription token when the pod has one, else the API key (Q2: a present token never falls back to the key).
/// </summary>
public sealed class ClaudeModelLister : IAgentModelLister
{
    private const int MaxLines = 200;
    private const int MaxBytes = 1024 * 1024;
    private const int MaxStderrLength = 300;
    internal const string NoAnswerText = "Claude Code did not answer the model request";

    private readonly string _cliPath;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly IClaudeProcessLauncher _launcher;

    public ClaudeModelLister(string cliPath, Func<string, string?> getEnvironmentVariable)
        : this(cliPath, getEnvironmentVariable, SystemClaudeProcessLauncher.Instance)
    {
    }

    internal ClaudeModelLister(string cliPath, Func<string, string?> getEnvironmentVariable, IClaudeProcessLauncher launcher)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliPath);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(launcher);
        _cliPath = cliPath;
        _getEnvironmentVariable = getEnvironmentVariable;
        _launcher = launcher;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        var credential = ClaudeCodeCredentials.Resolve(ClaudeCodeAuthModes.Subscription, _getEnvironmentVariable)
            ?? ClaudeCodeCredentials.Resolve(ClaudeCodeAuthModes.ApiKey, _getEnvironmentVariable);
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
