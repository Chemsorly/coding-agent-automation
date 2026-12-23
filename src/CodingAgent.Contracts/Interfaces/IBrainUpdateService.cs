using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Handles brain repository change detection, validation, conflict resolution,
/// and commit/push operations.
/// </summary>
public interface IBrainUpdateService
{
    Task<IReadOnlyList<string>> DetectChangesAsync(string brainPath, CancellationToken ct);
    BrainValidationResult Validate(string brainPath, RunId runId, IReadOnlyList<string> changedFiles);
    Task AppendFallbackLogEntryAsync(string brainPath, RunId runId, IReadOnlyList<string> modifiedFiles, CancellationToken ct);
    Task<BrainSyncResult> CommitAndPushAsync(string brainPath, RunId runId, string issueIdentifier, IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3);

    /// <summary>
    /// Writes one inbox file through the brain provider's API, with no local git. Retries when the provider
    /// reports a conflict. Non-fatal (T6). The result carries the commit.
    /// </summary>
    Task<BrainSyncResult> WriteInboxFileAsync(string relativePath, string text, string message, IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3);

    /// <summary>
    /// Pushes a committed brain consolidation to the brain's base branch. Retries on non-fast-forward.
    /// Returns the attempt number on success. Throws on failure.
    /// </summary>
    Task<int> PushConsolidationAsync(string brainPath, string commitMessage, IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3);

    // ── Review git operations (spec 054 Task 7A.1) ─────────────────────────

    Task<IReadOnlyList<string>> ListTrackedFilesAsync(string brainPath, CancellationToken ct);
    string? ReadFileAtCommit(string brainPath, string commitSha, string relativePath);
    string? ReadFileAtHead(string brainPath, string relativePath);
    string GetReviewPatch(string brainPath);
    IReadOnlyList<BrainCommitInfo> GetSkillCommitsSinceLastReview(string brainPath);

    // ── Review base commit ───────────────────────────────────────────────────
    // A brain consolidation records the commit its agent starts from and validates and commits against that commit, not
    // against HEAD, the index or the branch: the agent can commit, move them and stage files in its clone.

    /// <summary>Returns the commit checked out in the brain workspace. Throws when there is none.</summary>
    string GetHeadCommitSha(string brainPath);

    /// <summary>
    /// Returns every change of the working tree against <paramref name="baseCommitSha"/>: modified, deleted and new files,
    /// ignored files left out. Reads neither HEAD nor the index, and always the workspace directory itself. Throws when a
    /// changed path outside <c>.agent/</c> is not a regular file, such as a symbolic link.
    /// </summary>
    IReadOnlyList<BrainPathChange> GetWorkingTreeChanges(string brainPath, string baseCommitSha);

    /// <summary>Returns every file of the commit with its content, keyed by path (/ separators).</summary>
    IReadOnlyDictionary<string, string?> ReadFilesAtCommit(string brainPath, string commitSha);

    /// <summary>
    /// Points <paramref name="branch"/> at <paramref name="baseCommitSha"/>, checks the branch out and resets the index to
    /// the commit, keeping the working tree as it is. The next commit of the working tree then has that commit as its only
    /// parent and holds the changes <see cref="GetWorkingTreeChanges(string, string)"/> returns. Throws when a working tree
    /// other than the workspace stays configured.
    /// </summary>
    void ResetBranchToCommit(string brainPath, string branch, string baseCommitSha);

    /// <summary>Ensures a .gitignore entry exists in the given content. Pure string manipulation.</summary>
    static string EnsureGitignoreEntry(string gitignoreContent, string entry)
    {
        ArgumentNullException.ThrowIfNull(gitignoreContent);
        ArgumentNullException.ThrowIfNull(entry);

        var lines = gitignoreContent.Split('\n');
        var trimmedEntry = entry.Trim();

        if (lines.Any(l => l.Trim() == trimmedEntry))
            return gitignoreContent;

        var sb = new System.Text.StringBuilder(gitignoreContent);
        if (gitignoreContent.Length > 0 && !gitignoreContent.EndsWith('\n'))
            sb.Append('\n');
        sb.Append(trimmedEntry);
        sb.Append('\n');
        return sb.ToString();
    }
}
