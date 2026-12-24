using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using LibGit2Sharp;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Infrastructure.Git;

/// <summary>
/// Handles brain repository change detection, validation, conflict resolution,
/// and commit/push operations. Receives the brain IRepositoryProvider at method
/// call time (not via constructor), matching the per-run provider pattern.
/// </summary>
public partial class BrainUpdateService : IBrainUpdateService
{
    private readonly ILogger _logger;
    private readonly IGitOperations _git;

    public BrainUpdateService(ILogger logger)
        : this(logger, new LibGit2SharpGitOperations(logger))
    {
    }

    public BrainUpdateService(ILogger logger, IGitOperations gitOperations)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(gitOperations);
        _logger = logger;
        _git = gitOperations;
    }

    /// <summary>
    /// Detects whether the agent made changes to files in the .brain/ directory.
    /// Returns the list of changed file paths (relative to brainPath).
    /// </summary>
    public Task<IReadOnlyList<string>> DetectChangesAsync(string brainPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(brainPath);

        return Task.Run(() => _git.GetChangedFiles(brainPath), ct);
    }

    /// <summary>
    /// Validates brain updates: checks for session log, log.md update,
    /// and proper entry format. Returns validation result with warnings.
    /// </summary>
    public BrainValidationResult Validate(string brainPath, RunId runId, IReadOnlyList<string> changedFiles)
    {
        ArgumentNullException.ThrowIfNull(brainPath);
        ArgumentNullException.ThrowIfNull(changedFiles);

        var warnings = new List<string>();

        // Check for session log file at sessions/{date}_{runId}.md
        var sessionLogCreated = changedFiles.Any(f =>
            f.Replace('\\', '/').Contains($"sessions/", StringComparison.OrdinalIgnoreCase) &&
            f.Contains(runId.Value, StringComparison.OrdinalIgnoreCase));

        if (!sessionLogCreated)
        {
            warnings.Add("session log");
            _logger.Warning("Brain update validation: session log not created for run {RunId}", runId.Value);
        }

        // Check whether log.md was modified
        var operationLogUpdated = changedFiles.Any(f =>
            f.Replace('\\', '/').Equals("log.md", StringComparison.OrdinalIgnoreCase) ||
            f.Replace('\\', '/').EndsWith("/log.md", StringComparison.OrdinalIgnoreCase));

        if (!operationLogUpdated)
        {
            warnings.Add("log.md entry");
            _logger.Warning("Brain update validation: log.md not updated for run {RunId}", runId.Value);
        }

        // Check whether new entries in knowledge files contain ### YYYY-MM-DD header format
        var entryFormatValid = true;
        var knowledgeFiles = changedFiles
            .Select(f => f.Replace('\\', '/'))
            .Where(f => !f.StartsWith("sessions/", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Equals("log.md", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase)
                     && !f.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase));

        foreach (var file in knowledgeFiles)
        {
            var fullPath = Path.Combine(brainPath, file);
            if (!File.Exists(fullPath)) continue;

            var content = File.ReadAllText(fullPath);
            // Check if any new entries have the ### YYYY-MM-DD header format
            if (content.Contains("###") && !DateHeaderRegex().IsMatch(content))
            {
                entryFormatValid = false;
                break;
            }
        }

        if (!entryFormatValid)
        {
            warnings.Add("proper entry format");
            _logger.Warning("Brain update validation: entry format invalid for run {RunId}", runId.Value);
        }

        return new BrainValidationResult
        {
            SessionLogCreated = sessionLogCreated,
            OperationLogUpdated = operationLogUpdated,
            EntryFormatValid = entryFormatValid,
            Warnings = warnings
        };
    }

    /// <summary>
    /// Appends a basic operation log entry to log.md when the agent didn't update it.
    /// Contains run ID and list of modified files.
    /// </summary>
    public async Task AppendFallbackLogEntryAsync(
        string brainPath, RunId runId,
        IReadOnlyList<string> modifiedFiles, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(brainPath);
        ArgumentNullException.ThrowIfNull(modifiedFiles);

        var logPath = Path.Combine(brainPath, "log.md");
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var entry = BuildFallbackLogEntry(runId.Value, today, modifiedFiles);

        await File.AppendAllTextAsync(logPath, entry, ct);
        _logger.Information("Appended fallback log entry for run {RunId} to {LogPath}", runId.Value, logPath);
    }

    /// <summary>
    /// Builds the fallback log entry string. Extracted as internal static for testability.
    /// </summary>
    internal static string BuildFallbackLogEntry(string runId, string date, IReadOnlyList<string> modifiedFiles)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- {date} | {runId} | auto-fallback | Files: {string.Join(", ", modifiedFiles)}");
        return sb.ToString();
    }

    /// <summary>
    /// Resolves merge conflicts by concatenating both sides with a separator.
    /// Knowledge files are append-mostly, so both contributions are valuable.
    /// </summary>
    internal static string ResolveConflictAcceptBoth(string oursContent, string theirsContent)
    {
        ArgumentNullException.ThrowIfNull(oursContent);
        ArgumentNullException.ThrowIfNull(theirsContent);

        var sb = new StringBuilder();
        sb.Append(oursContent);
        if (!oursContent.EndsWith('\n'))
            sb.AppendLine();
        sb.AppendLine("<!-- === merge: accepted both sides === -->");
        sb.Append(theirsContent);
        if (!theirsContent.EndsWith('\n'))
            sb.AppendLine();
        return sb.ToString();
    }

    /// <summary>
    /// Builds the commit message for brain repository changes.
    /// Extracted as internal static for testability (Property 4).
    /// </summary>
    internal static string BuildCommitMessage(string runId, string issueIdentifier)
    {
        return $"brain: update from run {runId} ({issueIdentifier})";
    }

    /// <summary>
    /// Commits brain changes using the provided repository provider.
    /// Owns the full conflict resolution cycle:
    /// (1) Stage all local changes and commit (clean local state first).
    /// (2) Push with retry-rebase on non-fast-forward failure.
    ///     The retry-rebase loop handles remote synchronization:
    ///     fetch → reset to remote → re-apply our changes → resolve conflicts → recommit → push.
    ///
    /// NOTE: No initial pull is performed. Pulling before commit corrupts the working tree
    /// when local files have been modified (CheckoutConflictException). The retry-rebase loop
    /// in PushWithRetryRebaseAsync handles all remote synchronization safely.
    ///
    /// NOTE: This retry-rebase approach is a local, self-healing solution that works across
    /// separate Docker containers without orchestrator involvement. If the system later requires
    /// coordination of additional shared resources beyond the brain repo, this could be superseded
    /// by a centralized semaphore managed by the orchestrator via SignalR (acquire-push-release protocol).
    /// </summary>
    public async Task<BrainSyncResult> CommitAndPushAsync(
        string brainPath, RunId runId, string issueIdentifier,
        IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(brainPath);
        ArgumentNullException.ThrowIfNull(issueIdentifier);
        ArgumentNullException.ThrowIfNull(brainProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxPushRetries, 0);

        try
        {
            // Commit local changes first — no initial pull.
            // PushWithRetryRebaseAsync handles remote synchronization via fetch-rebase-push.
            var commitMessage = BuildCommitMessage(runId.Value, issueIdentifier);
            try
            {
                await ResolveConflictsAndCommitAsync(brainPath, commitMessage, ct);
            }
            catch (EmptyCommitException)
            {
                _logger.Warning( // NOSONAR S6667 — expected empty commit; the message says so
                    "Brain repo has no changes to commit for run {RunId}, skipping push", runId.Value);
                return new BrainSyncResult
                {
                    Success = true,
                    FilesCommitted = 0
                };
            }

            // Push with retry-rebase loop on non-fast-forward failure
            await PushWithRetryRebaseAsync(brainPath, brainProvider, maxPushRetries,
                () => RebaseOntoRemoteAsync(brainPath, brainProvider, commitMessage, ct), ct);

            // Count committed files
            var filesCommitted = await Task.Run(() => _git.GetHeadCommitFileCount(brainPath), ct);

            _logger.Information("Brain repo committed and pushed {FileCount} files for run {RunId}",
                filesCommitted, runId.Value);

            return new BrainSyncResult
            {
                Success = true,
                FilesCommitted = filesCommitted
            };
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Brain repo commit/push failed for run {RunId}", runId.Value);
            return new BrainSyncResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Resolves any index conflicts and creates a commit with all staged changes.
    /// </summary>
    private async Task ResolveConflictsAndCommitAsync(string brainPath, string commitMessage, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            if (_git.HasConflicts(brainPath))
            {
                var conflicts = _git.GetConflicts(brainPath);
                _logger.Information("Resolving {ConflictCount} brain repo conflicts", conflicts.Count);

                foreach (var conflict in conflicts)
                {
                    try
                    {
                        var resolved = ResolveConflictAcceptBoth(conflict.OursContent, conflict.TheirsContent);

                        if (conflict.FilePath != null)
                        {
                            var fullPath = Path.Combine(brainPath, conflict.FilePath);
                            _git.WriteAllText(fullPath, resolved);
                            _git.StageFile(brainPath, conflict.FilePath);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(ex, "Failed to resolve conflict for {Path}", conflict.FilePath ?? "unknown");
                    }
                }
            }

            _git.StageAllAndCommit(brainPath, commitMessage);
        }, ct);
    }

    /// <inheritdoc />
    public async Task<int> PushConsolidationAsync(
        string brainPath, string commitMessage, IRepositoryProvider brainProvider,
        CancellationToken ct, int maxPushRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(brainPath);
        ArgumentNullException.ThrowIfNull(commitMessage);
        ArgumentNullException.ThrowIfNull(brainProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxPushRetries, 0);

        return await PushWithRetryRebaseAsync(brainPath, brainProvider, maxPushRetries,
            () => MergeConsolidationOntoRemoteAsync(brainPath, brainProvider, commitMessage, ct), ct);
    }

    /// <summary>
    /// Pushes the current branch with retry-rebase on non-fast-forward failure.
    /// On conflict: <paramref name="rebaseOntoRemote"/> fetches the remote, resets to it, re-applies the
    /// local changes and recommits; then the push is retried.
    /// </summary>
    private async Task<int> PushWithRetryRebaseAsync(
        string brainPath, IRepositoryProvider brainProvider,
        int maxRetries, Func<Task> rebaseOntoRemote, CancellationToken ct)
    {
        var remoteBranch = brainProvider.BaseBranch;
        ArgumentException.ThrowIfNullOrEmpty(remoteBranch);

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                await brainProvider.PushBranchAsync(brainPath, brainProvider.BaseBranch, ct);
                if (attempt > 1)
                {
                    _logger.Information(
                        "Brain push succeeded on attempt {Attempt}/{MaxRetries}",
                        attempt, maxRetries);
                }
                return attempt; // success
            }
            catch (InvalidOperationException ex) when (
                ex.Message.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase) &&
                attempt < maxRetries)
            {
                _logger.Warning( // NOSONAR S6667 — expected non-fast-forward push, rebased; the message says so
                    "Brain push attempt {Attempt}/{MaxRetries} failed (non-fast-forward), rebasing...",
                    attempt, maxRetries);

                // Random jitter to reduce collision probability
                await Task.Delay(Random.Shared.Next(200, 501), ct);

                // Rebase: fetch, reset to remote, re-apply our changes
                await rebaseOntoRemote();
            }
        }

        // Unreachable: the loop always returns on success or throws on the final failed attempt.
        // This throw exists only to satisfy the compiler's definite-assignment analysis.
        // PushConsolidationAsync already rejects maxPushRetries <= 0, so maxRetries >= 1 is guaranteed.
        throw new InvalidOperationException("Brain push failed after all attempts.");
    }

    /// <summary>
    /// Re-applies a brain consolidation on top of what other runs pushed since it cloned the brain:
    /// fetches, resets to the remote, writes each file the consolidation changed as merged by
    /// <see cref="MergeConsolidatedFile"/>, and recommits through the provider, which leaves the
    /// workspace's <c>.agent/</c> files out exactly like the consolidation's first commit.
    /// </summary>
    private async Task MergeConsolidationOntoRemoteAsync(
        string brainPath, IRepositoryProvider brainProvider, string commitMessage, CancellationToken ct)
    {
        var ourChanges = _git.GetHeadCommitChanges(brainPath);
        if (ourChanges.Count == 0)
        {
            throw new InvalidOperationException(
                "Cannot merge the brain consolidation: no changes detected in HEAD commit.");
        }

        var (ourFileContents, baseFileContents) = SnapshotHeadContents(brainPath, ourChanges);

        try
        {
            await brainProvider.PullAsync(brainPath, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Brain repo fetch during consolidation merge failed, resetting to the last fetched remote state");
        }

        _git.ResetHardToRemote(brainPath, brainProvider.BaseBranch);

        var filesWithAddedLines = 0;
        foreach (var change in ourChanges)
        {
            ct.ThrowIfCancellationRequested();

            var fullPath = Path.Combine(brainPath, change.Path);
            var remoteContent = _git.FileExists(fullPath) ? _git.ReadAllText(fullPath) : null;
            var consolidatedContent = change.Status == FileChangeStatus.Deleted
                ? null
                : ourFileContents.GetValueOrDefault(change.Path);
            var baseContent = baseFileContents.GetValueOrDefault(change.Path);

            var merged = MergeConsolidatedFile(baseContent, consolidatedContent, remoteContent);
            if (merged is null)
                _git.DeleteFile(fullPath);
            else
                _git.WriteAllText(fullPath, merged);

            if (merged != consolidatedContent)
                filesWithAddedLines++;
        }

        _logger.Information(
            "Brain consolidation merged onto the remote: {FileCount} of {ChangedCount} consolidated files got lines other runs added meanwhile",
            filesWithAddedLines, ourChanges.Count);

        await brainProvider.CommitAllAsync(brainPath, commitMessage, ct);
    }

    /// <summary>
    /// Merges one file of a brain consolidation with what other runs pushed since the consolidation
    /// cloned the brain. The consolidated version is kept, and the lines the other runs added are
    /// appended to it, so nothing they learned is lost and the next consolidation folds those lines in.
    /// A file the consolidation deleted comes back holding only those lines. Returns <c>null</c> when
    /// the file is to be deleted.
    /// </summary>
    /// <param name="baseContent">The file when the consolidation cloned the brain; null if it did not exist.</param>
    /// <param name="consolidatedContent">The consolidation's version; null if the consolidation deleted the file.</param>
    /// <param name="remoteContent">The file on the remote now; null if it does not exist there.</param>
    internal static string? MergeConsolidatedFile(string? baseContent, string? consolidatedContent, string? remoteContent)
    {
        if (remoteContent == baseContent)
            return consolidatedContent;

        var added = LinesAddedSince(baseContent, remoteContent);
        if (added.Count == 0)
            return consolidatedContent;

        var addedText = string.Join('\n', added) + "\n";
        if (string.IsNullOrEmpty(consolidatedContent))
            return addedText;

        var separator = consolidatedContent.EndsWith('\n') ? "\n" : "\n\n";
        return consolidatedContent + separator + addedText;
    }

    /// <summary>
    /// The lines of <paramref name="current"/> that are not in <paramref name="original"/>, in their order in
    /// <paramref name="current"/>. Repeated lines count: a line that occurs twice in <paramref name="current"/>
    /// but once in <paramref name="original"/> is added once. Blank lines at either end are dropped.
    /// </summary>
    internal static IReadOnlyList<string> LinesAddedSince(string? original, string? current)
    {
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in SplitLines(original))
            remaining[line] = remaining.GetValueOrDefault(line) + 1;

        var added = new List<string>();
        foreach (var line in SplitLines(current))
        {
            if (remaining.TryGetValue(line, out var count) && count > 0)
                remaining[line] = count - 1;
            else
                added.Add(line);
        }

        var start = 0;
        while (start < added.Count && string.IsNullOrWhiteSpace(added[start]))
            start++;
        var end = added.Count;
        while (end > start && string.IsNullOrWhiteSpace(added[end - 1]))
            end--;
        return added.GetRange(start, end - start);
    }

    private static IEnumerable<string> SplitLines(string? content) =>
        string.IsNullOrEmpty(content) ? [] : content.Split('\n').Select(line => line.TrimEnd('\r'));

    /// <summary>
    /// Fetches remote, resets local branch to remote HEAD, re-applies local changes
    /// from the saved commit, resolves conflicts, and recommits.
    /// </summary>
    private async Task RebaseOntoRemoteAsync(
        string brainPath, IRepositoryProvider brainProvider, string commitMessage, CancellationToken ct)
    {
        // Fetch latest via PullAsync (which does fetch internally).
        try
        {
            await brainProvider.PullAsync(brainPath, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Brain repo fetch during rebase failed, attempting manual rebase");
        }

        await Task.Run(() => ReapplyChangesAfterReset(brainPath, brainProvider.BaseBranch, commitMessage, ct), ct);
    }

    /// <summary>
    /// Synchronous rebase body (run inside <see cref="Task.Run"/> by <see cref="RebaseOntoRemoteAsync"/>):
    /// reads head-commit changes, resets to remote, re-applies each file with accept-both conflict
    /// resolution, then stages and recommits.
    /// </summary>
    private void ReapplyChangesAfterReset(
        string brainPath, string remoteBranch, string commitMessage, CancellationToken ct)
    {
        var ourChanges = _git.GetHeadCommitChanges(brainPath);

        if (ourChanges.Count == 0)
        {
            throw new InvalidOperationException(
                "Cannot rebase brain changes: no changes detected in HEAD commit.");
        }

        var (ourFileContents, baseFileContents) = SnapshotHeadContents(brainPath, ourChanges);

        _git.ResetHardToRemote(brainPath, remoteBranch);

        var conflictCount = ReapplyEachChange(brainPath, ourChanges, ourFileContents, baseFileContents, ct);

        if (conflictCount > 0)
        {
            _logger.Information(
                "Brain rebase resolved {ConflictCount} conflicts using accept-both strategy",
                conflictCount);
        }

        try
        {
            _git.StageAllAndCommit(brainPath, commitMessage);
        }
        catch (EmptyCommitException)
        {
            // Remote already has identical changes — nothing to recommit after rebase
            _logger.Warning("Brain rebase produced empty commit (remote already has identical changes), skipping"); // NOSONAR S6667 — expected empty commit; the message says so
        }
    }

    /// <summary>
    /// Snapshots the HEAD and HEAD-parent file contents for all changed files before the reset.
    /// Returns (ourContents, baseContents) dictionaries keyed by relative path.
    /// </summary>
    private (Dictionary<string, string?> OurContents, Dictionary<string, string?> BaseContents)
        SnapshotHeadContents(string brainPath, IReadOnlyList<FileChange> ourChanges)
    {
        var ourFileContents = new Dictionary<string, string?>();
        var baseFileContents = new Dictionary<string, string?>();
        foreach (var change in ourChanges)
        {
            if (change.Status != FileChangeStatus.Deleted)
            {
                ourFileContents[change.Path] = _git.GetFileContentFromHead(brainPath, change.Path);
            }
            baseFileContents[change.Path] = _git.GetFileContentFromHeadParent(brainPath, change.Path);
        }
        return (ourFileContents, baseFileContents);
    }

    /// <summary>
    /// Re-applies each changed file after the remote reset: deletes files that were deleted,
    /// uses accept-both merge for files modified on both sides, and applies our version for
    /// files only we modified. Returns the number of conflicts resolved.
    /// </summary>
    private int ReapplyEachChange(
        string brainPath,
        IReadOnlyList<FileChange> ourChanges,
        Dictionary<string, string?> ourFileContents,
        Dictionary<string, string?> baseFileContents,
        CancellationToken ct)
    {
        var conflictCount = 0;
        foreach (var change in ourChanges)
        {
            ct.ThrowIfCancellationRequested();

            var fullPath = Path.Combine(brainPath, change.Path);

            if (change.Status == FileChangeStatus.Deleted)
            {
                _git.DeleteFile(fullPath);
                continue;
            }

            var ourContent = ourFileContents.GetValueOrDefault(change.Path) ?? "";
            var baseContent = baseFileContents.GetValueOrDefault(change.Path) ?? "";
            var remoteContent = _git.FileExists(fullPath) ? _git.ReadAllText(fullPath) : "";

            if (remoteContent != baseContent && ourContent != baseContent)
            {
                // Both sides modified — resolve with accept-both
                conflictCount++;
                var resolved = ResolveConflictAcceptBoth(remoteContent, ourContent);
                _git.WriteAllText(fullPath, resolved);
            }
            else
            {
                // Only we modified — apply our version
                _git.WriteAllText(fullPath, ourContent);
            }
        }
        return conflictCount;
    }

    [GeneratedRegex(@"###\s+\d{4}-\d{2}-\d{2}")]
    private static partial Regex DateHeaderRegex();

    // ── Review git operations (spec 054 Task 7A.1) ─────────────────────────

    public Task<IReadOnlyList<string>> ListTrackedFilesAsync(string brainPath, CancellationToken ct)
        => Task.Run(() => _git.ListTrackedFiles(brainPath), ct);

    public string? ReadFileAtCommit(string brainPath, string commitSha, string relativePath)
        => _git.ReadFileAtCommit(brainPath, commitSha, relativePath);

    public string? ReadFileAtHead(string brainPath, string relativePath)
        => _git.ReadFileAtHead(brainPath, relativePath);

    public string GetReviewPatch(string brainPath)
        => _git.GetReviewPatch(brainPath);

    public IReadOnlyList<BrainCommitInfo> GetSkillCommitsSinceLastReview(string brainPath)
        => _git.GetSkillCommitsSinceLastReview(brainPath);

    // ── Review base commit ───────────────────────────────────────────────────
    // These open the repository themselves instead of going through IGitOperations, whose operations start from HEAD,
    // the index and the configured working tree: the agent of a consolidation can change all three in its clone.

    /// <inheritdoc />
    public string GetHeadCommitSha(string brainPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(brainPath);
        using var repo = OpenWorkspace(brainPath);
        return repo.Head.Tip?.Sha
            ?? throw new InvalidOperationException("The brain workspace has no commit checked out.");
    }

    /// <inheritdoc />
    public IReadOnlyList<BrainPathChange> GetWorkingTreeChanges(string brainPath, string baseCommitSha)
    {
        ArgumentException.ThrowIfNullOrEmpty(brainPath);
        ArgumentException.ThrowIfNullOrEmpty(baseCommitSha);
        using var repo = OpenWorkspace(brainPath);
        var baseTree = LookupCommit(repo, baseCommitSha).Tree;

        var changes = new List<BrainPathChange>();
        foreach (var change in repo.Diff.Compare<TreeChanges>(baseTree, DiffTargets.WorkingDirectory))
        {
            var path = change.Path.Replace('\\', '/');
            if (change.Status == ChangeKind.Deleted)
            {
                changes.Add(new BrainPathChange(path, BrainPathChangeKind.Deleted));
                continue;
            }

            // The validator reads a changed file's content through the file system, which follows a link, while the
            // commit would store the link itself. .agent/ is never committed.
            if (change.Mode is not (Mode.NonExecutableFile or Mode.ExecutableFile)
                && !path.StartsWith(CodingAgent.Pipeline.AgentWorkspacePaths.MetadataDirectory + "/", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The brain review changed {path} into something other than a regular file.");
            }

            changes.Add(new BrainPathChange(path,
                change.Status is ChangeKind.Added or ChangeKind.Untracked ? BrainPathChangeKind.Added : BrainPathChangeKind.Modified));
        }
        return changes;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string?> ReadFilesAtCommit(string brainPath, string commitSha)
    {
        ArgumentException.ThrowIfNullOrEmpty(brainPath);
        ArgumentException.ThrowIfNullOrEmpty(commitSha);
        using var repo = OpenWorkspace(brainPath);
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        CollectFiles(LookupCommit(repo, commitSha).Tree, "", files);
        return files;
    }

    private static void CollectFiles(Tree tree, string prefix, Dictionary<string, string?> files)
    {
        foreach (var entry in tree)
        {
            if (entry.TargetType == TreeEntryTargetType.Tree)
                CollectFiles((Tree)entry.Target, $"{prefix}{entry.Name}/", files);
            else if (entry.TargetType == TreeEntryTargetType.Blob)
                files[prefix + entry.Name] = ((Blob)entry.Target).GetContentText();
        }
    }

    /// <inheritdoc />
    public void ResetBranchToCommit(string brainPath, string branch, string baseCommitSha)
    {
        ArgumentException.ThrowIfNullOrEmpty(brainPath);
        ArgumentException.ThrowIfNullOrEmpty(branch);
        ArgumentException.ThrowIfNullOrEmpty(baseCommitSha);
        using var repo = OpenWorkspace(brainPath);
        var baseCommit = LookupCommit(repo, baseCommitSha);

        // The commit and the push open the repository without naming the working tree, so a configured one would make
        // them read another directory than the one validated.
        try
        {
            repo.Config.Unset("core.worktree", ConfigurationLevel.Local);
        }
        catch (LibGit2SharpException ex)
        {
            // libgit2 does not delete an entry that comes from an included file; the check below refuses it.
            _logger.Debug(ex, "Could not remove core.worktree from the brain workspace's configuration");
        }
        if (repo.Config.Get<string>("core.worktree") is not null)
            throw new InvalidOperationException("The brain workspace has another working tree configured; not committing.");

        repo.Refs.Add($"refs/heads/{branch}", baseCommit.Id, allowOverwrite: true);
        repo.Refs.Add("HEAD", $"refs/heads/{branch}", allowOverwrite: true);

        // A new index from the commit: entries the agent staged or flagged are gone, the working tree stays.
        repo.Index.Clear();
        repo.Index.Replace(baseCommit.Tree);
        repo.Index.Write();
        _logger.Information("Brain workspace reset to the review base commit {BaseCommit} on {Branch}", baseCommit.Sha, branch);
    }

    private static Repository OpenWorkspace(string brainPath) =>
        new(brainPath, new RepositoryOptions { WorkingDirectoryPath = brainPath });

    private static Commit LookupCommit(Repository repo, string sha) =>
        repo.Lookup<Commit>(sha) ?? throw new InvalidOperationException($"The brain commit {sha} is not in the workspace.");

    // ── Inbox write ──────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<BrainSyncResult> WriteInboxFileAsync(
        string relativePath, string text, string message,
        IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(brainProvider);

        try
        {
            for (var attempt = 1; ; attempt++) // NOSONAR S1994 — retry loop exits via catch-filter guard (when attempt < maxPushRetries), not the for-header condition
            {
                try
                {
                    var written = await brainProvider.WriteFileToBaseBranchAsync(relativePath, text, message, ct);
                    return new BrainSyncResult { Success = true, FilesCommitted = 1, CommitSha = written.CommitSha };
                }
                catch (RemoteFileConflictException) when (attempt < maxPushRetries)
                {
                    _logger.Warning( // NOSONAR S6667 — expected conflict, retried; the message says so
                        "Brain inbox write attempt {Attempt}/{MaxRetries} for {InboxFile} met a conflict, retrying",
                        attempt, maxPushRetries, relativePath);
                    await Task.Delay(Random.Shared.Next(200, 501), ct);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "WriteInboxFileAsync failed for {InboxFile}: {Error}", relativePath, ex.Message);
            return new BrainSyncResult { Success = false, ErrorMessage = ex.Message };
        }
    }
}
