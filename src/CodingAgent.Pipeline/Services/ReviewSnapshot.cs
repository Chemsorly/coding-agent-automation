namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Captures a git tree of the reviewed working tree without touching the repository's own index,
/// and writes the delta diff and previous findings for a scoped review pass.
/// </summary>
internal static class ReviewSnapshot
{
    /// <summary>
    /// Captures the workspace's working tree (including uncommitted and untracked changes) as a git tree
    /// object, using a temporary index under <c>.agent/</c>. Returns null when the workspace is not a git
    /// repository or the snapshot fails.
    /// </summary>
    internal static async Task<string?> CaptureAsync(string workspacePath, Serilog.ILogger logger, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(workspacePath, ".git")))
        {
            logger.Debug("Pipeline review snapshot skipped: the workspace is not a git repository");
            return null;
        }

        var indexPath = Path.GetFullPath(Path.Combine(workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath));
        var environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = indexPath };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
            if (File.Exists(indexPath))
                File.Delete(indexPath);

            await GitProcessRunner.RunAsync(workspacePath, "read-tree HEAD", ct, throwOnNonZeroExit: true, environment: environment);

            var addArguments =
                $"add -A -- . \":(exclude){AgentWorkspacePaths.MetadataDirectory}\" \":(exclude){AgentWorkspacePaths.BrainDirectory}\"";
            // git add exits with 1 when an excluded directory is also in .gitignore; the files are added all the same.
            // Any other failure (128, for example a nested repository without a commit) adds nothing, and write-tree
            // would return the tree of HEAD as if the workspace had no changes.
            await GitProcessRunner.RunAsync(workspacePath, addArguments, ct, environment: environment, toleratedExitCode: 1);

            var output = (await GitProcessRunner.RunAsync(workspacePath, "write-tree", ct, throwOnNonZeroExit: true, environment: environment)).Trim();
            return (output.Length is 40 or 64 && output.All(Uri.IsHexDigit)) ? output : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex, "Pipeline review snapshot failed");
            return null;
        }
        finally
        {
            if (File.Exists(indexPath))
                File.Delete(indexPath);
        }
    }

    /// <summary>Writes the diff stat and full diff between two trees; returns true when the full diff is non-empty.</summary>
    internal static async Task<bool> WriteDeltaDiffAsync(string workspacePath, string fromTree, string toTree, CancellationToken ct)
    {
        if (fromTree == toTree)
            return false;

        var diffStat = await GitProcessRunner.RunAsync(workspacePath, $"diff --stat {fromTree} {toTree}", ct);
        var fullDiff = await GitProcessRunner.RunAsync(workspacePath, $"diff {fromTree} {toTree}", ct);

        Directory.CreateDirectory(Path.Combine(workspacePath, AgentWorkspacePaths.MetadataDirectory));
        await File.WriteAllTextAsync(Path.Combine(workspacePath, AgentWorkspacePaths.DeltaDiffStatFilePath), diffStat, ct);
        await File.WriteAllTextAsync(Path.Combine(workspacePath, AgentWorkspacePaths.DeltaDiffFilePath), fullDiff, ct);

        return !string.IsNullOrWhiteSpace(fullDiff);
    }

    /// <summary>Recreates the previous-findings directory and copies each per-reviewer findings file into it.</summary>
    internal static void KeepPreviousFindings(string workspacePath)
    {
        var previousDirectory = Path.Combine(workspacePath, AgentWorkspacePaths.PreviousReviewFindingsDirectory);
        if (Directory.Exists(previousDirectory))
            Directory.Delete(previousDirectory, recursive: true);
        Directory.CreateDirectory(previousDirectory);

        var metadataDirectory = Path.Combine(workspacePath, AgentWorkspacePaths.MetadataDirectory);
        if (!Directory.Exists(metadataDirectory))
            return;

        foreach (var file in Directory.GetFiles(metadataDirectory, "review-findings-*.md"))
            File.Copy(file, Path.Combine(previousDirectory, Path.GetFileName(file)), overwrite: true);
    }
}
