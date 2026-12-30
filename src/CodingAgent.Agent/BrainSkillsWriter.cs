using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent;

/// <summary>
/// Writes (or removes) the brain skills steering file for each supported agent provider type.
/// Spec 054, req 5.4.
/// </summary>
internal static class BrainSkillsWriter
{
    /// <summary>
    /// Writes the brain skills steering file and, when the write fails with a non-cancellation
    /// error, logs a warning and continues without it. Use this instead of <see cref="Write"/>
    /// so a steering-file IO error cannot fail the caller.
    /// </summary>
    /// <param name="providerType">The agent provider determining where the file lives.</param>
    /// <param name="workspacePath">Workspace root (Kiro CLI only).</param>
    /// <param name="text">The skills text to write. Null or empty removes the file only.</param>
    /// <param name="logger">The logger that receives the warning.</param>
    /// <param name="context">Identifies the run or scan in the warning (for example, "Pipeline r1").</param>
    /// <param name="claudeRulesDirectory">Override for Claude Code's rules directory (T8: use temp in tests).</param>
    /// <param name="openCodeDirectory">Override for OpenCode's directory (T8: use temp in tests).</param>
    /// <returns>True when a file was written; false when the text was empty or the write failed.</returns>
    /// <remarks>Never throws except <see cref="OperationCanceledException"/>.</remarks>
    internal static bool TryWrite(
        AgentProviderType providerType,
        string workspacePath,
        string? text,
        ILogger logger,
        string context,
        string? claudeRulesDirectory = null,
        string? openCodeDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(logger);

        // NOTE [WARNING]: No test exercises the `when (ex is not OperationCanceledException)` filter's
        // exclusion branch: no test makes the write throw OperationCanceledException, so nothing guards the
        // documented TryWrite contract ("Never throws except OperationCanceledException"). If the filter is
        // ever widened to a bare `catch (Exception)` (the very copy-paste mistake this issue is fixing),
        // cancellation would be swallowed and there is not a single test in the suite that fails. Covering
        // it needs a way for a test to make the write throw OCE — Write and the steering writers call
        // System.IO statics directly, so this requires an injection seam rather than a test-only change.
        try
        {
            return Write(providerType, workspacePath, text, claudeRulesDirectory, openCodeDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex,
                "{Context} failed to write brain skills steering file, continuing without it", context);
            return false;
        }
    }

    /// <summary>
    /// Deletes any stale brain skills file then writes the new text.
    /// </summary>
    /// <param name="providerType">The agent provider determining where the file lives.</param>
    /// <param name="workspacePath">Workspace root (Kiro CLI only).</param>
    /// <param name="text">The skills text to write. Null or empty removes the file only.</param>
    /// <param name="claudeRulesDirectory">Override for Claude Code's rules directory (T8: use temp in tests).</param>
    /// <param name="openCodeDirectory">Override for OpenCode's directory (T8: use temp in tests).</param>
    /// <returns>True when a file was written.</returns>
    internal static bool Write(
        AgentProviderType providerType,
        string workspacePath,
        string? text,
        string? claudeRulesDirectory = null,
        string? openCodeDirectory = null)
    {
        return providerType switch
        {
            AgentProviderType.KiroCli => WriteKiro(workspacePath, text),
            AgentProviderType.ClaudeCode => ClaudeSteeringFiles.WriteBrain(
                claudeRulesDirectory ?? ClaudeSteeringFiles.DefaultRulesDirectory, text),
            _ => OpenCodeSteeringFiles.WriteBrain(
                openCodeDirectory ?? OpenCodeSteeringFiles.DefaultDirectory, text),
        };
    }

    private static bool WriteKiro(string workspacePath, string? text)
    {
        var steeringDir = Path.Combine(workspacePath, ".kiro", "steering");
        var filePath = Path.Combine(workspacePath, AgentWorkspacePaths.KiroSteeringBrainFilePath);

        if (File.Exists(filePath))
            File.Delete(filePath);

        if (string.IsNullOrEmpty(text))
            return false;

        Directory.CreateDirectory(steeringDir);
        File.WriteAllText(filePath, PipelineSteeringWriter.FormatKiroFile(text));
        return true;
    }
}
