using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent;

/// <summary>
/// Writes the steering of the project and the repository for the agent tool, for pipeline runs
/// (<see cref="WriteSteeringStep"/>) and consolidation runs alike. Kiro CLI gets .kiro/steering/ files in
/// the workspace; Claude Code and OpenCode get files outside it (<see cref="ClaudeSteeringFiles"/>,
/// <see cref="OpenCodeSteeringFiles"/>).
/// </summary>
internal static class PipelineSteeringWriter
{
    /// <summary>Writes the steering where the agent tool reads it and returns the parts written ("project", "repo").</summary>
    internal static IReadOnlyList<string> Write(
        AgentProviderType providerType, string workspacePath, string? projectContent, string? repoContent,
        string? claudeRulesDirectory = null, string? openCodeDirectory = null)
    {
        var target = Target(providerType, claudeRulesDirectory, openCodeDirectory);

        // Claude Code and OpenCode are written without steering too: that deletes the files of an earlier job.
        return providerType switch
        {
            AgentProviderType.KiroCli => WriteKiro(workspacePath, projectContent, repoContent),
            AgentProviderType.ClaudeCode => ClaudeSteeringFiles.Write(target, projectContent, repoContent),
            _ => OpenCodeSteeringFiles.Write(target, projectContent, repoContent)
        };
    }

    /// <summary>The output line that reports which parts were written and where.</summary>
    internal static string DescribeWritten(
        IReadOnlyList<string> written, AgentProviderType providerType,
        string? claudeRulesDirectory = null, string? openCodeDirectory = null) =>
        $"📋 Wrote pipeline steering ({string.Join("+", written)}) to {Target(providerType, claudeRulesDirectory, openCodeDirectory)}";

    internal static string FormatKiroFile(string content) =>
        $"""
        ---
        inclusion: always
        ---

        <!-- Written by automation pipeline. Do not edit manually. -->

        {content}
        """;

    private static string Target(AgentProviderType providerType, string? claudeRulesDirectory, string? openCodeDirectory) =>
        providerType switch
        {
            AgentProviderType.KiroCli => ".kiro/steering/",
            AgentProviderType.ClaudeCode => claudeRulesDirectory ?? ClaudeSteeringFiles.DefaultRulesDirectory,
            _ => openCodeDirectory ?? OpenCodeSteeringFiles.DefaultDirectory
        };

    private static List<string> WriteKiro(string workspacePath, string? projectContent, string? repoContent)
    {
        var written = new List<string>();
        if (string.IsNullOrEmpty(projectContent) && string.IsNullOrEmpty(repoContent))
            return written;

        Directory.CreateDirectory(Path.Combine(workspacePath, ".kiro", "steering"));

        if (!string.IsNullOrEmpty(projectContent))
        {
            var path = Path.Combine(workspacePath, AgentWorkspacePaths.KiroSteeringProjectFilePath);
            File.WriteAllText(path, FormatKiroFile(projectContent));
            written.Add("project");
        }

        if (!string.IsNullOrEmpty(repoContent))
        {
            var path = Path.Combine(workspacePath, AgentWorkspacePaths.KiroSteeringRepoFilePath);
            File.WriteAllText(path, FormatKiroFile(repoContent));
            written.Add("repo");
        }

        return written;
    }
}
