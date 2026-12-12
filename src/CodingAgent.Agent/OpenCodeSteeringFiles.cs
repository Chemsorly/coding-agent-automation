using System.Text.Json.Nodes;

namespace CodingAgent.Agent;

/// <summary>
/// Writes pipeline steering for OpenCode outside the workspace, the way <see cref="ClaudeSteeringFiles"/>
/// does for Claude Code: <c>pipeline-project.md</c> and <c>pipeline-repo.md</c> in the pipeline's OpenCode config
/// directory (<see cref="Pipeline.AgentDefaults.OpenCodeConfigDirectory"/>, the parent of every workspace), listed
/// under <c>instructions</c> in its <c>opencode.json</c>. OpenCode reads that list when it first serves a workspace
/// below it and the files into every turn's system prompt, subagents' included. The repository's own
/// <c>AGENTS.md</c> is left untouched, so a run's edits to it are committed like any other.
/// </summary>
internal static class OpenCodeSteeringFiles
{
    internal const string ProjectFileName = "pipeline-project.md";
    internal const string RepoFileName = "pipeline-repo.md";
    internal const string BrainFileName = "pipeline-brain.md";
    internal const string ConfigFileName = "opencode.json";

    /// <summary>The pipeline's OpenCode config directory, <see cref="Pipeline.AgentDefaults.OpenCodeConfigDirectory"/>.</summary>
    internal static string DefaultDirectory => Pipeline.AgentDefaults.OpenCodeConfigDirectory;

    /// <summary>
    /// Deletes the pipeline's steering files left by an earlier job, writes the given content, and makes
    /// sure the config lists them. Null or empty content writes no file for that part.
    /// </summary>
    /// <returns>The parts written ("project", "repo").</returns>
    internal static IReadOnlyList<string> Write(string directory, string? projectContent, string? repoContent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);

        // A long-lived agent runs many jobs: steering from the last job must not leak into this one.
        foreach (var fileName in new[] { ProjectFileName, RepoFileName })
        {
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path))
                File.Delete(path);
        }

        var written = new List<string>();
        if (!string.IsNullOrEmpty(projectContent))
        {
            File.WriteAllText(Path.Combine(directory, ProjectFileName), $"# Project Instructions\n\n{projectContent}\n");
            written.Add("project");
        }
        if (!string.IsNullOrEmpty(repoContent))
        {
            File.WriteAllText(Path.Combine(directory, RepoFileName), $"# Repository Instructions\n\n{repoContent}\n");
            written.Add("repo");
        }

        EnsureInstructions(directory);

        return written;
    }

    /// <summary>
    /// Deletes any stale brain skills file, writes the text when non-empty, and ensures the instructions entry.
    /// </summary>
    /// <returns>True when a file was written.</returns>
    internal static bool WriteBrain(string directory, string? text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, BrainFileName);
        if (File.Exists(path))
            File.Delete(path);

        if (string.IsNullOrEmpty(text))
        {
            EnsureInstructions(directory);
            return false;
        }

        File.WriteAllText(path, $"# Brain Skills\n\n{text}\n");
        EnsureInstructions(directory);
        return true;
    }

    private static void EnsureInstructions(string directory)
    {
        var instructions = Path.Combine(directory, "pipeline-*.md");
        OpenCodeConfigFile.Update(Path.Combine(directory, ConfigFileName), root =>
        {
            if (root["instructions"] is not JsonArray list)
            {
                list = new JsonArray();
                root["instructions"] = list;
            }
            if (!list.Any(entry => entry is JsonValue value && value.TryGetValue<string>(out var p) && p == instructions))
                list.Add(instructions);
        });
    }
}
