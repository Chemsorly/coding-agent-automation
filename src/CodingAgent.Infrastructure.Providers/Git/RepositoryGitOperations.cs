using LibGit2Sharp;
using LibGit2Sharp.Handlers;
using System.Diagnostics.CodeAnalysis;
using Polly;
using CodingAgent.Infrastructure.Resilience;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;
using Signature = LibGit2Sharp.Signature;
using Repository = LibGit2Sharp.Repository;
using MergeResult = CodingAgent.Pipeline.Models.MergeResult;

namespace CodingAgent.Infrastructure.Git;

/// <summary>
/// Inputs for <see cref="RepositoryGitOperations.Push"/> (S107 parameter object).
/// </summary>
internal sealed record GitPushRequest(
    WorkspacePath WorkspacePath,
    string CanonicalCloneUrl,
    BranchName BranchName,
    bool ForcePush,
    string TokenUsername,
    Func<CancellationToken, Task<string>> TokenFactory,
    ResiliencePipeline Pipeline);

/// <summary>
/// Shared LibGit2Sharp-based git operations used by both GitHub and GitLab repository providers.
/// Extracted to eliminate ~600 lines of duplication between the two providers.
/// </summary>
internal static class RepositoryGitOperations
{
    /// <summary>
    /// Where libgit2 looks for its global, XDG and system config. It does not exist, and it sits under the filesystem
    /// root, so the agent user cannot create it. The worker passes commit signatures explicitly and needs none of it.
    /// </summary>
    internal static readonly string NoConfigDirectory =
        Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, "caa-no-git-config");

    static RepositoryGitOperations()
    {
        // Disable libgit2's directory ownership validation. In Docker containers,
        // cloned workspace directories often have ownership mismatches (CVE-2022-24765
        // mitigation). Without this, Commands.Stage() silently fails.
        GlobalSettings.SetOwnerValidation(false);
        GlobalSettings.SetConfigSearchPaths(ConfigurationLevel.Global, NoConfigDirectory);
        GlobalSettings.SetConfigSearchPaths(ConfigurationLevel.Xdg, NoConfigDirectory);
        GlobalSettings.SetConfigSearchPaths(ConfigurationLevel.System, NoConfigDirectory);
    }

    public static async Task Clone(
        WorkspacePath workspacePath, string cloneUrl, BranchName baseBranch,
        string tokenUsername, string token, ResiliencePipeline pipeline, CancellationToken ct)
    {
        var options = new CloneOptions
        {
            BranchName = baseBranch,
            FetchOptions =
            {
                CredentialsProvider = GitRemoteBinding.CredentialsFor(cloneUrl, tokenUsername, token)
            }
        };

        await pipeline.ExecuteAsync(async _ =>
        {
            await Task.CompletedTask;
            Repository.Clone(cloneUrl, workspacePath, options);
        }, ct);
    }

    public static async Task Pull(
        WorkspacePath workspacePath, string canonicalCloneUrl, BranchName baseBranch,
        string tokenUsername, string token, ResiliencePipeline pipeline, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(canonicalCloneUrl);
        await pipeline.ExecuteAsync(async _ =>
        {
            await Task.CompletedTask;
            using var repo = new Repository(workspacePath);
            GitRemoteBinding.ResetRemoteConfig(repo, canonicalCloneUrl);
            var remote = repo.Network.Remotes["origin"];

            var fetchOptions = new FetchOptions
            {
                CredentialsProvider = GitRemoteBinding.CredentialsFor(canonicalCloneUrl, tokenUsername, token)
            };
            var refSpecs = remote.FetchRefSpecs.Select(x => x.Specification);
            Commands.Fetch(repo, remote.Name, refSpecs, fetchOptions, null);

            var trackingBranch = repo.Head.TrackedBranch
                ?? repo.Branches[$"origin/{baseBranch}"];
            if (trackingBranch != null)
            {
                var signature = new Signature(
                    GitConstants.CommitAuthorName, GitConstants.CommitAuthorEmail, DateTimeOffset.UtcNow);
                repo.Merge(trackingBranch, signature, new MergeOptions
                {
                    FastForwardStrategy = FastForwardStrategy.FastForwardOnly
                });
            }
        }, ct);
    }

    /// <summary>
    /// Holds, per branch, the remote commit this workspace last checked out or pushed. Outside the fetch refspec, so a
    /// fetch never moves it. When the remote moved past it, someone else pushed, and a force push merges their change
    /// first.
    /// </summary>
    internal static string LeaseRefName(BranchName branchName) => $"refs/coding-agent/lease/{branchName}";

    /// <summary>
    /// Holds, per branch, the remote tip that a force push merged into HEAD, until a push succeeds. The lease does not
    /// cover those commits, and someone can remove them again while HEAD still holds them.
    /// </summary>
    private static string MergedRefName(BranchName branchName) => $"refs/coding-agent/merged/{branchName}";

    public static string CreateBranch(WorkspacePath workspacePath, BranchName branchName)
    {
        using var repo = new Repository(workspacePath);
        var branch = repo.CreateBranch(branchName);
        Commands.Checkout(repo, branch);
        return branch.FriendlyName;
    }

    public static void CheckoutRemoteBranch(WorkspacePath workspacePath, BranchName branchName)
    {
        using var repo = new Repository(workspacePath);

        var remoteBranch = repo.Branches[$"origin/{branchName}"];
        if (remoteBranch == null)
        {
            Log.Error("Remote branch 'origin/{BranchName}' not found — branch may have been deleted", branchName);
            throw new InvalidOperationException(
                $"Remote branch 'origin/{branchName}' not found. " +
                $"The branch may have been deleted.");
        }

        var localBranch = repo.CreateBranch(branchName, remoteBranch.Tip);
        repo.Branches.Update(localBranch,
            b => b.TrackedBranch = remoteBranch.CanonicalName);
        Commands.Checkout(repo, localBranch, new CheckoutOptions
        {
            CheckoutModifiers = CheckoutModifiers.Force
        });
        repo.Refs.Add(LeaseRefName(branchName), remoteBranch.Tip.Id, allowOverwrite: true);
    }

    // NOTE [WARNING] Callers using var inference now receive a mutable List<string> and can call Add/Remove/Clear on the result — operations that were previously a compile error against IReadOnlyList<string>. SharedRepositoryOperations.CommitAllAsync preserves the read-only contract via Task.Run<IReadOnlyList<string>>(...); direct callers of CommitAll lose that guarantee.
    public static List<string> CommitAll(
        WorkspacePath workspacePath, string message,
        IReadOnlyList<string>? blacklistedPaths, bool allowEmpty,
        IReadOnlyList<string>? pipelineInjectedPaths = null)
    {
        using var repo = new Repository(workspacePath);

        var preStatus = repo.RetrieveStatus(new StatusOptions
        {
            DetectRenamesInIndex = false,
            DetectRenamesInWorkDir = false
        });

        foreach (var entry in preStatus)
        {
            Log.Debug("CommitAllAsync status: {FilePath} = {State}", entry.FilePath, entry.State);
        }

        StageAllChangedFiles(repo, preStatus);

        // Hardcoded: ALWAYS unstage pipeline-owned paths regardless of configured blacklist, including
        // the pipeline's own Kiro steering files: a repository that once committed one must not get
        // the pipeline's overwrite committed as an edit.
        var universalHardcoded = new[]
        {
            AgentWorkspacePaths.MetadataDirectory, AgentWorkspacePaths.BrainDirectory,
            AgentWorkspacePaths.KiroSteeringProjectFilePath, AgentWorkspacePaths.KiroSteeringRepoFilePath,
            AgentWorkspacePaths.KiroSteeringBrainFilePath
        };

        var unstaged = UnstageBlacklistedPaths(repo, universalHardcoded, pipelineInjectedPaths, blacklistedPaths);

        return ValidateStagedCountAndCommit(repo, workspacePath, message, allowEmpty, unstaged);
    }

    /// <summary>
    /// Stages all changed, new, deleted, renamed, type-changed, and conflicted files from
    /// <paramref name="preStatus"/> into the repository index.
    /// </summary>
    private static void StageAllChangedFiles(Repository repo, RepositoryStatus preStatus)
    {
        var stagedAny = false;
        foreach (var entry in preStatus)
        {
            if (entry.State.HasFlag(FileStatus.Conflicted))
            {
                Log.Debug("CommitAllAsync staging conflicted (resolved) file via Index.Add: {FilePath}", entry.FilePath);
                repo.Index.Add(entry.FilePath);
                stagedAny = true;
            }
            else if (entry.State.HasFlag(FileStatus.DeletedFromWorkdir))
            {
                Log.Debug("CommitAllAsync staging deleted file via Index.Remove: {FilePath}", entry.FilePath);
                repo.Index.Remove(entry.FilePath);
                stagedAny = true;
            }
            else if (entry.State.HasFlag(FileStatus.NewInWorkdir)
                || entry.State.HasFlag(FileStatus.ModifiedInWorkdir)
                || entry.State.HasFlag(FileStatus.RenamedInWorkdir)
                || entry.State.HasFlag(FileStatus.TypeChangeInWorkdir))
            {
                Log.Debug("CommitAllAsync staging workdir file via Index.Add: {FilePath}", entry.FilePath);
                repo.Index.Add(entry.FilePath);
                stagedAny = true;
            }
        }
        if (stagedAny)
            repo.Index.Write();
    }

    /// <summary>
    /// Unstages all index entries whose paths match <paramref name="hardcodedBlacklist"/> and,
    /// if provided, <paramref name="configurableBlacklist"/>. Returns the set of normalized
    /// paths that were unstaged (used to skip already-unstaged entries in the configurable pass).
    /// </summary>
    /// <param name="repo">The repository whose index is filtered.</param>
    /// <param name="hardcodedBlacklist">Pipeline-owned paths: every change under them is unstaged.</param>
    /// <param name="providerInjectedPaths">
    /// Paths the agent provider writes into (e.g. <c>.kiro</c>): only new files there are unstaged. A
    /// file the repository already tracks (its own steering, say) may be edited by the run, and that
    /// edit is committed.
    /// </param>
    /// <param name="configurableBlacklist">The configured blacklist: every change under it is unstaged.</param>
    private static HashSet<string> UnstageBlacklistedPaths(
        Repository repo,
        IReadOnlyList<string> hardcodedBlacklist,
        IReadOnlyList<string>? providerInjectedPaths,
        IReadOnlyList<string>? configurableBlacklist)
    {
        var unstaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var hardcodedChanges = repo.Diff.Compare<TreeChanges>(repo.Head.Tip?.Tree, DiffTargets.Index);
        var hardcodedPaths = hardcodedChanges
            .Where(c => PathBlacklist.IsPathBlacklisted(c.Path, hardcodedBlacklist)
                        || (c.Status == ChangeKind.Added && providerInjectedPaths is { Count: > 0 }
                            && PathBlacklist.IsPathBlacklisted(c.Path, providerInjectedPaths)))
            .Select(change => change.Path);
        foreach (var path in hardcodedPaths)
        {
            Commands.Unstage(repo, path);
            unstaged.Add(path.Replace('\\', '/'));
        }

        // Apply configurable blacklist (may overlap with hardcoded — skip already-unstaged paths)
        if (configurableBlacklist is { Count: > 0 })
        {
            var indexChanges = repo.Diff.Compare<TreeChanges>(repo.Head.Tip?.Tree, DiffTargets.Index);
            foreach (var path in indexChanges.Select(c => c.Path))
            {
                var normalized = path.Replace('\\', '/');
                if (!unstaged.Contains(normalized) && PathBlacklist.IsPathBlacklisted(path, configurableBlacklist))
                {
                    Commands.Unstage(repo, path);
                    unstaged.Add(normalized);
                }
            }
        }

        return unstaged;
    }

    /// <summary>
    /// Validates the final staged file count, throws if there is nothing to commit and
    /// <paramref name="allowEmpty"/> is false, then creates the commit and returns the list
    /// of unstaged (blacklisted) paths.
    /// </summary>
    private static List<string> ValidateStagedCountAndCommit(
        Repository repo,
        WorkspacePath workspacePath,
        string message,
        bool allowEmpty,
        HashSet<string> unstaged)
    {
        var stagedChanges = repo.Diff.Compare<TreeChanges>(repo.Head.Tip?.Tree, DiffTargets.Index);
        Log.Debug("CommitAllAsync final staged count (via Diff): {Count}", stagedChanges.Count);
        foreach (var change in stagedChanges)
        {
            Log.Debug("CommitAllAsync final staged: {FilePath} = {Status}", change.Path, change.Status);
        }

        if (stagedChanges.Count == 0 && !allowEmpty)
        {
            Log.Warning("No changes to commit in workspace {WorkspacePath} — agent did not modify any files", workspacePath);
            throw new InvalidOperationException("No changes to commit. The agent did not modify any files in the workspace.");
        }

        var signature = new Signature(GitConstants.CommitAuthorName, GitConstants.CommitAuthorEmail, DateTimeOffset.UtcNow);
        var commitOptions = allowEmpty ? new CommitOptions { AllowEmptyCommit = true } : new CommitOptions();
        repo.Commit(message, signature, signature, commitOptions);

        return unstaged.ToList();
    }

    // Excluded from coverage: this method is a thin adapter over PushWithTokenFactory
    // that opens a real LibGit2Sharp Repository and constructs push credentials.
    // Unit tests cover PushWithTokenFactory directly via injected pushAction.
    // Integration coverage is provided by end-to-end pipeline runs.
    [ExcludeFromCodeCoverage]
    public static async Task Push(GitPushRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (workspacePath, canonicalCloneUrl, branchName, forcePush, tokenUsername, tokenFactory, pipeline) = request;
        ArgumentException.ThrowIfNullOrEmpty(canonicalCloneUrl);
        using var repo = new Repository(workspacePath);

        // Force-push uses '+' prefix on refspec to allow non-fast-forward updates (required after rebase)
        var refSpec = forcePush
            ? $"+refs/heads/{branchName}"
            : $"refs/heads/{branchName}";

        if (forcePush)
            Log.Information("Force-pushing branch {BranchName} (post-rebase history rewrite)", branchName);

        await PushWithTokenFactory(
            tokenFactory: tokenFactory,
            tokenUsername: tokenUsername,
            pushAction: token =>
            {
                GitRemoteBinding.ResetRemoteConfig(repo, canonicalCloneUrl);
                var remote = repo.Network.Remotes["origin"];
                var credentials = GitRemoteBinding.CredentialsFor(canonicalCloneUrl, tokenUsername, token);
                if (forcePush)
                {
                    var remoteTipSha = repo.Network.ListReferences(remote, credentials)
                        .FirstOrDefault(r => r.CanonicalName == $"refs/heads/{branchName}")
                        ?.TargetIdentifier;
                    EnsureForcePushLease(repo, branchName, remoteTipSha, credentials);
                }
                // Declare pushError and PushOptions inside the lambda so each retry attempt
                // gets a fresh error slot, and so static analysis can track the callback assignment.
                string? pushError = null;
                var options = new PushOptions
                {
                    CredentialsProvider = credentials,
                    OnPushStatusError = error =>
                        pushError = $"Push failed for ref '{error.Reference}': {error.Message}"
                };

                repo.Network.Push(remote, refSpec, options);

                if (pushError != null)
                {
                    Log.Error("Push failed for branch {BranchName}: {PushError}", branchName, pushError);
                    throw new LibGit2SharpException(pushError);
                }

                // The pushed commit is the branch's tip, not HEAD: HEAD can be elsewhere.
                repo.Refs.Add(LeaseRefName(branchName), repo.Branches[$"refs/heads/{branchName}"].Tip.Id, allowOverwrite: true);
                // A push went through, so no merge is waiting to be sent.
                repo.Refs.Remove(MergedRefName(branchName));

                return Task.CompletedTask;
            },
            pipeline: pipeline,
            branchName: branchName,
            ct: ct);
    }

    /// <summary>
    /// Makes sure a force push drops no commits this workspace has not seen. A branch without a lease, or missing on the
    /// remote, is not checked. Throws <see cref="BranchPushRefusedException"/> when the branch history was rewritten
    /// during the run: the remote tip is behind the lease, or it no longer contains commits that an earlier call merged,
    /// that no push has sent since and that the branch still holds. Otherwise the push is safe when the remote tip is equal to
    /// the lease or part of HEAD's history. If it is neither, someone else pushed, and their change is merged into HEAD
    /// first. That throws too when it conflicts, or when the remote tip no longer contains the lease.
    /// </summary>
    internal static void EnsureForcePushLease(
        Repository repo, BranchName branchName, string? remoteTipSha, CredentialsHandler? credentials = null)
    {
        if (remoteTipSha is null) return;

        var lease = repo.Refs[LeaseRefName(branchName)];
        if (lease is null) return;

        var leaseCommit = repo.Lookup<Commit>(lease.TargetIdentifier);
        // Null when this workspace never fetched the remote tip. It is then behind neither the lease nor HEAD.
        var remoteCommit = repo.Lookup<Commit>(remoteTipSha);

        // Before both returns: the remote can be back at the lease, or at an older commit that HEAD has.
        if (remoteCommit is not null && RestoresRemovedCommit(repo, branchName, leaseCommit, remoteCommit))
            throw RefuseForcePush(branchName, remoteCommit, HistoryRewritten);

        if (remoteTipSha == lease.TargetIdentifier) return;

        if (remoteCommit is not null)
        {
            // Someone reset the branch to an older commit. HEAD has that commit too, so this check comes first.
            if (IsAncestor(repo, remoteCommit, leaseCommit))
                throw RefuseForcePush(branchName, remoteCommit, HistoryRewritten);

            // Passes without a look at the lease: after a push whose reply was lost, the remote tip is the run's own
            // rewritten commit and the lease is still the old one.
            if (IsAncestor(repo, remoteCommit, repo.Head.Tip)) return;
        }

        MergeRemoteTip(repo, branchName, leaseCommit, credentials);
    }

    /// <summary>A commit counts as its own ancestor.</summary>
    private static bool IsAncestor(Repository repo, Commit ancestor, Commit descendant) =>
        repo.ObjectDatabase.FindMergeBase(ancestor, descendant)?.Sha == ancestor.Sha;

    private static Commit? MergedButNotPushed(Repository repo, BranchName branchName) =>
        repo.Refs[MergedRefName(branchName)] is { } merged ? repo.Lookup<Commit>(merged.TargetIdentifier) : null;

    /// <summary>
    /// Whether a push would bring back a commit that was merged, not pushed, and is no longer on the remote. The branch
    /// the push sends holds it as a commit, or, after a rebase, as the same change. HEAD can be elsewhere.
    /// </summary>
    private static bool RestoresRemovedCommit(Repository repo, BranchName branchName, Commit leaseCommit, Commit remoteTip)
    {
        if (MergedButNotPushed(repo, branchName) is not { } merged || IsAncestor(repo, merged, remoteTip)) return false;

        var pushed = repo.Branches[$"refs/heads/{branchName}"].Tip;
        return IsAncestor(repo, merged, pushed) || HoldsChange(repo, pushed, leaseCommit, merged);
    }

    /// <summary>Whether <paramref name="tip"/> already has the change from <paramref name="from"/> to <paramref name="to"/>.</summary>
    private static bool HoldsChange(Repository repo, Commit tip, Commit from, Commit to)
    {
        // NOTE [WARNING] Removed content can still be force-pushed back: this is all-or-nothing (tree equality over the
        // whole lease-to-merged change). A person pushes a secret, the run merges it and that push fails, the run rebases
        // onto a moved base and then edits or deletes part of that change, and the person removes it by a reset or a new
        // commit. The change then reads as "not held", nothing is refused, BaseOfTheirChange falls back to the lease (so a
        // revert is a no-op) and the push succeeds with the secret. Not worse than before the guard. Consider refusing when
        // the branch no longer has the merged commit as an ancestor, still holds any part of its change and the remote
        // tip is no longer that commit.
        var applied = ApplyChange(repo, from, to, tip);
        return applied.Status == MergeTreeStatus.Succeeded && applied.Tree.Sha == tip.Tree.Sha;
    }

    /// <summary>
    /// Applies the whole change from <paramref name="from"/> to <paramref name="to"/> on top of
    /// <paramref name="onto"/>. Moves no ref and writes no file.
    /// </summary>
    private static MergeTreeResult ApplyChange(Repository repo, Commit from, Commit to, Commit onto)
    {
        // One commit that holds the whole change; it is never pushed. Picking `to` itself would take only its last
        // commit, and fails when that is a merge commit.
        var signature = new Signature(GitConstants.CommitAuthorName, GitConstants.CommitAuthorEmail, DateTimeOffset.UtcNow);
        var change = repo.ObjectDatabase.CreateCommit(
            signature, signature, "Changes since the lease", to.Tree, [from], prettifyMessage: false);
        return repo.ObjectDatabase.CherryPickCommit(change, onto, 0, new MergeTreeOptions());
    }

    /// <summary>
    /// The commit their change is measured from: the lease, or, after a merge whose push did not succeed, the last of
    /// their commits that HEAD already has, so that a revert of those is a change too.
    /// </summary>
    private static Commit BaseOfTheirChange(Repository repo, BranchName branchName, Commit leaseCommit, Commit? mergeBase)
    {
        var baseCommit = mergeBase is not null && IsAncestor(repo, leaseCommit, mergeBase) ? mergeBase : leaseCommit;

        // After a rebase HEAD has their change under a new commit, which no merge base shows.
        return MergedButNotPushed(repo, branchName) is { } merged
            && IsAncestor(repo, baseCommit, merged)
            && HoldsChange(repo, repo.Head.Tip, baseCommit, merged)
            ? merged
            : baseCommit;
    }

    /// <summary>
    /// Merges what someone else pushed since the lease into HEAD. The base of the merge is the lease commit, not the merge
    /// base of the two branches: after a rework rebase that is an old commit of the base branch, and a plain merge would
    /// bring back lines this run removed. <see cref="BaseOfTheirChange"/> moves the base forward after an earlier merge.
    /// Refuses when the remote tip no longer contains the lease or an earlier merge. On a refusal neither HEAD nor a file
    /// changes.
    /// </summary>
    private static void MergeRemoteTip(
        Repository repo, BranchName branchName, Commit leaseCommit, CredentialsHandler? credentials)
    {
        // Every branch, like MergeFromBase: "Update branch" brings commits of the base branch along, and the review diff
        // starts at the merge base with origin/<base>.
        Commands.Fetch(repo, "origin", Array.Empty<string>(), new FetchOptions { CredentialsProvider = credentials }, null);

        var head = repo.Head.Tip;
        var remoteTip = repo.Branches[$"origin/{branchName}"].Tip;
        var signature = new Signature(GitConstants.CommitAuthorName, GitConstants.CommitAuthorEmail, DateTimeOffset.UtcNow);

        // Someone amended, reset or rebased the branch. A merge would bring back what they removed.
        if (!IsAncestor(repo, leaseCommit, remoteTip) || RestoresRemovedCommit(repo, branchName, leaseCommit, remoteTip))
            throw RefuseForcePush(branchName, remoteTip, HistoryRewritten);

        // The push sends refs/heads/<branchName>. A merge into a detached HEAD or another branch would not move it, and
        // the force push would drop their commits.
        if (repo.Head.CanonicalName != $"refs/heads/{branchName}")
            throw RefuseForcePush(branchName, remoteTip, ChangesConflict);

        var target = remoteTip;
        var mergeBase = repo.ObjectDatabase.FindMergeBase(head, remoteTip);
        if (mergeBase?.Sha != head.Sha)
        {
            // NOTE [WARNING] With the lease as merge base, "Update branch" can be refused although a plain 3-way merge is
            // clean: main changes line 2, the rework run rebases onto it and the agent edits the adjacent line 3, a person
            // presses "Update branch" on the stale PR, and the next push throws BranchPushRefusedException, losing the
            // run's unpushed commits (an edit on a distant line merges cleanly; reproduced); the issue prescribes this base
            // literally, so record the limitation in the PR description, or deviate deliberately and add a test.
            var baseCommit = BaseOfTheirChange(repo, branchName, leaseCommit, mergeBase);
            var merged = ApplyChange(repo, baseCommit, remoteTip, head);
            if (merged.Status == MergeTreeStatus.Conflicts)
                throw RefuseForcePush(branchName, remoteTip, ChangesConflict);

            target = repo.ObjectDatabase.CreateCommit(
                signature, signature, $"Merge commits pushed to {branchName} during the run", merged.Tree,
                [head, remoteTip], prettifyMessage: false);
        }

        // The checkout below overwrites files and directories that git ignores, such as injected agent files, so look
        // for them first.
        if (repo.Diff.Compare<TreeChanges>(head.Tree, target.Tree)
            .Any(c => head[c.Path] is null && Path.Exists(Path.Combine(repo.Info.WorkingDirectory, c.Path))))
            throw RefuseForcePush(branchName, remoteTip, ChangesConflict);

        // The lease stays where it is until a push succeeds: HEAD can still be reset and lose this merge.
        try
        {
            // Moves HEAD and the files forward. Refuses before it writes when another uncommitted file is in the way.
            repo.Merge(target, signature, new MergeOptions { FastForwardStrategy = FastForwardStrategy.FastForwardOnly });
        }
        catch (CheckoutConflictException ex)
        {
            throw RefuseForcePush(branchName, remoteTip, ChangesConflict, ex);
        }

        repo.Refs.Add(MergedRefName(branchName), remoteTip.Id, allowOverwrite: true);

        Log.Information("Merged {RemoteSha}, pushed to {BranchName} during this run, before the force push (HEAD {OldSha} -> {NewSha})",
            remoteTip.Sha[..8], branchName, head.Sha[..8], target.Sha[..8]);
    }

    private const string ChangesConflict = "their changes conflict with the run's";

    // Passive on purpose: after a lost push reply, the run itself can have rewritten the history.
    private const string HistoryRewritten = "the branch history was rewritten during the run";

    private static BranchPushRefusedException RefuseForcePush(
        BranchName branchName, Commit remoteTip, string reason, Exception? cause = null)
    {
        Log.Error(cause, "Not force-pushing {BranchName}: someone pushed to the branch during this run (remote tip {RemoteSha}) and {Reason}",
            branchName, remoteTip.Sha[..8], reason);
        return new BranchPushRefusedException(
            $"Not pushing {branchName}: someone pushed to the branch during this run (remote tip {remoteTip.Sha[..8]}) and {reason}. Their commits are kept; the run's last commits were not pushed.",
            cause);
    }

    /// <summary>
    /// Core push retry loop with per-attempt token refresh.
    ///
    /// Accepts a <paramref name="tokenFactory"/> that is invoked on every Polly attempt, ensuring
    /// a fresh GitHub/GitLab installation token is used after expiry (tokens are valid for 1 hour;
    /// long pipeline runs exceed that window). When <paramref name="retryOnAuth"/> is true (the
    /// default), auth errors (403/401) are thrown as <see cref="LibGit2SharpException"/> so Polly
    /// can retry with a new token. When false (static-token path), auth errors propagate immediately
    /// as <see cref="InvalidOperationException"/>.
    ///
    /// The <paramref name="pushAction"/> receives the freshly-fetched token and performs the
    /// actual network push. It is separated from the token fetch so unit tests can inject a fake
    /// push without a real git repository.
    /// </summary>
    internal static async Task PushWithTokenFactory(
        Func<CancellationToken, Task<string>> tokenFactory,
        string tokenUsername,
        Func<string, Task> pushAction,
        ResiliencePipeline pipeline,
        CancellationToken ct,
        bool retryOnAuth = true,
        BranchName? branchName = null)
    {
        await pipeline.ExecuteAsync(async innerCt =>
        {
            // Fetch a fresh token on every attempt. For GitHub App installations the token
            // expires after 1 hour; GitHubAppAuthService caches it but renews transparently,
            // so this call is cheap on the happy path and returns a fresh token after expiry.
            var token = await tokenFactory(innerCt);

            try
            {
                await pushAction(token);
            }
            catch (LibGit2SharpException ex)
            {
                var category = PushErrorClassifier.Classify(ex.Message);
                var message = PushErrorClassifier.GetActionableMessage(category, branchName?.Value);
                Log.Error(ex, "Push failed for branch {BranchName}: {PushError} (category={Category})",
                    branchName?.Value ?? "unknown", ex.Message, category);

                switch (category)
                {
                    case PushErrorClassifier.PushFailureCategory.Auth when retryOnAuth:
                        // Token was stale — throw LibGit2SharpException so Polly retries;
                        // next attempt will re-invoke tokenFactory and get a fresh token.
                        throw new LibGit2SharpException(ex.Message);

                    case PushErrorClassifier.PushFailureCategory.Network:
                    case PushErrorClassifier.PushFailureCategory.Unknown:
                        // Transient network failures — let Polly retry as before.
                        throw new LibGit2SharpException(ex.Message);

                    default:
                        // Auth (static token), BranchProtection, Conflict — permanent failures.
                        throw new InvalidOperationException(message, ex);
                }
            }
        }, ct);
    }

    public static string GetHeadCommitSha(WorkspacePath workspacePath)
    {
        using var repo = new Repository(workspacePath);
        return repo.Head.Tip.Sha;
    }

    /// <summary>
    /// Returns a SHA-256 fingerprint for every changed or untracked file in the working tree,
    /// excluding any path that starts with one of <paramref name="excludedPaths"/>. Spec 054 DD5.
    /// </summary>
    // NOTE [WARNING] Callers using var inference now receive a mutable Dictionary<string,string> and can call Add/Remove on the returned fingerprint map. SharedRepositoryOperations.GetWorkingTreeFingerprintAsync is protected via an explicit Task.Run<IReadOnlyDictionary<string,string>?> type parameter; direct callers of GetWorkingTreeFingerprint lose that compile-time guard.
    public static Dictionary<string, string> GetWorkingTreeFingerprint(
        string repoPath, IReadOnlyList<string> excludedPaths)
    {
        using var repo = new Repository(repoPath);
        var status = repo.RetrieveStatus(new StatusOptions
        {
            IncludeUntracked = true,
            RecurseUntrackedDirs = true
        });

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in status)
        {
            if (entry.State is FileStatus.Ignored or FileStatus.Unaltered) continue;
            if (PathBlacklist.IsPathBlacklisted(entry.FilePath, excludedPaths)) continue;

            var fullPath = Path.Combine(repoPath, entry.FilePath);
            if (!File.Exists(fullPath))
            {
                result[entry.FilePath] = "<deleted>";
                continue;
            }

            using var sha256 = System.Security.Cryptography.SHA256.Create();
            using var stream = File.OpenRead(fullPath);
            var hash = sha256.ComputeHash(stream);
            result[entry.FilePath] = Convert.ToHexString(hash).ToLowerInvariant();
        }
        return result;
    }

    public static async Task<bool> HasCommitsAhead(
        WorkspacePath workspacePath, BranchName baseBranch, ResiliencePipeline pipeline, CancellationToken ct)
    {
        return await pipeline.ExecuteAsync(async _ =>
        {
            return await Task.Run(() =>
            {
                try
                {
                    using var repo = new Repository(workspacePath);
                    var head = repo.Head.Tip;
                    var baseBranchRef = repo.Branches[$"origin/{baseBranch}"]
                        ?? repo.Branches[baseBranch];
                    if (baseBranchRef == null) return true;
                    var mergeBase = repo.ObjectDatabase.FindMergeBase(head, baseBranchRef.Tip);
                    return mergeBase == null || mergeBase.Sha != head.Sha;
                }
                catch
                {
                    return true; // On error, assume there are changes and let PR creation decide
                }
            }, ct);
        }, ct);
    }

    public static IReadOnlyList<FileChangeSummary> GetFileChanges(WorkspacePath workspacePath, BranchName baseBranch)
    {
        try
        {
            using var repo = new Repository(workspacePath);
            var baseBranchRef = repo.Branches[$"origin/{baseBranch}"]
                ?? repo.Branches[baseBranch];
            if (baseBranchRef == null)
                return Array.Empty<FileChangeSummary>();

            var baseCommit = baseBranchRef.Tip;
            var headCommit = repo.Head.Tip;

            var changes = CollectChangesWithLineStats(repo, baseCommit.Tree, headCommit.Tree);

            if (changes.Count == 0)
            {
                var workingDiff = repo.Diff.Compare<TreeChanges>(
                    baseCommit.Tree, DiffTargets.WorkingDirectory);
                changes.AddRange(workingDiff.Select(entry => new FileChangeSummary(MapChangeKind(entry.Status), entry.Path)));
            }

            return changes;
        }
        catch
        {
            return Array.Empty<FileChangeSummary>();
        }
    }

    public static List<FileChangeSummary> CollectChangesWithLineStats(
        IRepository repo, Tree baseTree, Tree headTree)
    {
        var changes = new List<FileChangeSummary>();
        try
        {
            using var patch = repo.Diff.Compare<Patch>(baseTree, headTree);
            changes.AddRange(patch.Select(entry => new FileChangeSummary(MapChangeKind(entry.Status), entry.Path, entry.LinesAdded, entry.LinesDeleted)));
        }
        catch
        {
            var diff = repo.Diff.Compare<TreeChanges>(baseTree, headTree);
            changes.AddRange(diff.Select(entry => new FileChangeSummary(MapChangeKind(entry.Status), entry.Path)));
        }
        return changes;
    }

    public static async Task<MergeResult> MergeFromBase(
        WorkspacePath workspacePath, string canonicalCloneUrl, BranchName baseBranchName,
        string tokenUsername, string token, ResiliencePipeline pipeline, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(canonicalCloneUrl);
        using var repo = new Repository(workspacePath);

        var headBranchName = repo.Head.FriendlyName;
        var headSha = repo.Head.Tip.Sha[..8];

        Log.Information(
            "Rebase: starting for branch {BranchName} (HEAD={HeadSha}) onto origin/{BaseBranch}",
            headBranchName, headSha, baseBranchName);

        // Fetch latest origin/main to ensure we rebase onto the absolute latest base branch.
        // Wrapped in the resilience pipeline to retry transient network failures.
        GitRemoteBinding.ResetRemoteConfig(repo, canonicalCloneUrl);
        var remote = repo.Network.Remotes["origin"];
        var fetchOptions = new FetchOptions
        {
            CredentialsProvider = GitRemoteBinding.CredentialsFor(canonicalCloneUrl, tokenUsername, token)
        };
        var refSpecs = remote.FetchRefSpecs.Select(x => x.Specification);
        await pipeline.ExecuteAsync(async _ =>
        {
            await Task.CompletedTask;
            Commands.Fetch(repo, remote.Name, refSpecs, fetchOptions, null);
        }, ct);

        var baseBranch = repo.Branches[$"origin/{baseBranchName}"];
        if (baseBranch == null)
        {
            Log.Error("Base branch 'origin/{BaseBranchName}' not found after fetch", baseBranchName);
            throw new InvalidOperationException(
                $"Base branch 'origin/{baseBranchName}' not found after fetch.");
        }

        var baseSha = baseBranch.Tip.Sha[..8];
        Log.Debug(
            "Rebase: fetched origin/{BaseBranch} at {BaseSha}, branch HEAD at {HeadSha}",
            baseBranchName, baseSha, headSha);

        // If the base branch tip is already an ancestor of HEAD, no rebase needed.
        var mergeBase = repo.ObjectDatabase.FindMergeBase(repo.Head.Tip, baseBranch.Tip);
        if (mergeBase?.Sha == baseBranch.Tip.Sha)
        {
            Log.Information(
                "Rebase: branch {BranchName} is already up-to-date with origin/{BaseBranch} (base={BaseSha}), no rebase needed",
                headBranchName, baseBranchName, baseSha);
            return new MergeResult
            {
                Success = true,
                HasConflicts = false,
                ConflictFiles = Array.Empty<string>()
            };
        }

        if (mergeBase != null)
        {
            var mergeBaseSha = mergeBase.Sha[..8];
            var commitsAhead = repo.Commits.QueryBy(new CommitFilter
            {
                IncludeReachableFrom = repo.Head.Tip,
                ExcludeReachableFrom = mergeBase
            }).Take(500).Count();
            var commitsBehind = repo.Commits.QueryBy(new CommitFilter
            {
                IncludeReachableFrom = baseBranch.Tip,
                ExcludeReachableFrom = mergeBase
            }).Take(500).Count();

            Log.Information(
                "Rebase: branch {BranchName} is {CommitsAhead} ahead, {CommitsBehind} behind origin/{BaseBranch} (merge-base={MergeBaseSha})",
                headBranchName, commitsAhead, commitsBehind, baseBranchName, mergeBaseSha);
        }
        else
        {
            Log.Warning("Rebase: no common ancestor between {BranchName} and origin/{BaseBranch}, proceeding with rebase",
                headBranchName, baseBranchName);
        }

        var identity = new Identity(GitConstants.CommitAuthorName, GitConstants.CommitAuthorEmail);
        var previousHead = repo.Head.Tip;

        // Perform interactive-less rebase: replay branch commits on top of origin/main.
        var rebaseOptions = new RebaseOptions();
        var rebaseResult = repo.Rebase.Start(repo.Head, baseBranch, baseBranch, identity, rebaseOptions);
        var conflictFiles = rebaseResult.Status == RebaseStatus.Conflicts
            ? ForceResolveUntilRebaseCompletes(repo, workspacePath, rebaseResult, headBranchName, baseBranchName)
            : new List<string>();

        if (mergeBase is not null)
        {
            foreach (var path in DropBranchRenamesOfFilesMainChanged(repo, workspacePath, mergeBase, previousHead, baseBranch.Tip, identity)
                         .Where(path => !conflictFiles.Contains(path)))
                conflictFiles.Add(path);
        }

        if (conflictFiles.Count > 0)
        {
            return new MergeResult
            {
                Success = true,
                HasConflicts = true,
                ForceResolved = true,
                ConflictFiles = conflictFiles,
                MergeBaseSha = mergeBase?.Sha,
                PreviousHeadSha = previousHead.Sha,
                BaseHeadSha = baseBranch.Tip.Sha,
                ForceResolvedContext = mergeBase is null
                    ? Array.Empty<ForceResolvedFileContext>()
                    : BuildForceResolvedContext(repo, mergeBase, previousHead, baseBranch.Tip, conflictFiles)
            };
        }

        Log.Information(
            "Rebase: successfully rebased {BranchName} onto origin/{BaseBranch} ({TotalSteps} commits replayed, new HEAD={NewHeadSha})",
            headBranchName, baseBranchName, rebaseResult.TotalStepCount, repo.Head.Tip.Sha[..8]);

        return new MergeResult
        {
            Success = true,
            HasConflicts = false,
            ConflictFiles = Array.Empty<string>()
        };
    }

    /// <summary>
    /// Force-resolves the conflicts of the stopped rebase step and of every later step that
    /// conflicts, keeping main's side, until the rebase completes. Returns the conflicting files.
    /// </summary>
    private static List<string> ForceResolveUntilRebaseCompletes(
        Repository repo, WorkspacePath workspacePath, RebaseResult rebaseResult,
        string headBranchName, BranchName baseBranchName)
    {
        // Collect conflicting files
        var conflictFiles = repo.Index.Conflicts
            .Select(c => c.Ancestor?.Path ?? c.Ours?.Path ?? c.Theirs?.Path)
            .OfType<string>()
            .Distinct()
            .ToList();

        Log.Warning(
            "Rebase: branch {BranchName} onto origin/{BaseBranch} produced {ConflictCount} conflict(s) at step {CurrentStep}/{TotalSteps}. Force-resolving keeping main's version (main wins). Conflicts: {@ConflictFiles}",
            headBranchName, baseBranchName, conflictFiles.Count,
            rebaseResult.CompletedStepCount + 1, rebaseResult.TotalStepCount,
            conflictFiles);

        // Force-resolve all conflicts by keeping the base (main) side.
        ForceResolveConflictsKeepingBase(repo, workspacePath);

        // Continue the rebase after resolving conflicts
        var continueIdentity = new Identity(GitConstants.CommitAuthorName, GitConstants.CommitAuthorEmail);
        var continueResult = repo.Rebase.Continue(continueIdentity, new RebaseOptions());

        // Handle any further conflicts in subsequent rebase steps
        while (continueResult.Status == RebaseStatus.Conflicts)
        {
            var additionalConflicts = repo.Index.Conflicts
                .Select(c => c.Ancestor?.Path ?? c.Ours?.Path ?? c.Theirs?.Path)
                .OfType<string>()
                .Distinct()
                .ToList();

            foreach (var f in additionalConflicts.Where(f => !conflictFiles.Contains(f)))
                conflictFiles.Add(f);

            Log.Warning(
                "Rebase: additional conflict(s) at step {CurrentStep}/{TotalSteps}, force-resolving. New conflicts: {@AdditionalConflicts}",
                continueResult.CompletedStepCount + 1, continueResult.TotalStepCount, additionalConflicts);

            ForceResolveConflictsKeepingBase(repo, workspacePath);
            continueResult = repo.Rebase.Continue(continueIdentity, new RebaseOptions());
        }

        Log.Information(
            "Rebase: force-resolved {ConflictCount} file(s) keeping main's version (main wins), rebase completed. New HEAD={NewHeadSha}",
            conflictFiles.Count, repo.Head.Tip.Sha[..8]);
        return conflictFiles;
    }

    /// <summary>
    /// Resolves every conflict of the current rebase step by keeping the base (main) side.
    /// In a rebase, "ours" is the branch being rebased onto (main plus the commits already
    /// replayed) and "theirs" is the branch commit being replayed. Keeping "ours" makes main
    /// authoritative: the replayed commit's change to a conflicting file is dropped, for the
    /// rework agent to re-apply on top of main (issue #3093).
    /// </summary>
    public static void ForceResolveConflictsKeepingBase(Repository repo, WorkspacePath workspacePath)
    {
        var conflicts = repo.Index.Conflicts.ToList();
        var resolvedCount = 0;

        foreach (var conflict in conflicts)
        {
            var conflictPath = conflict.Ancestor?.Path ?? conflict.Ours?.Path ?? conflict.Theirs?.Path;
            if (conflictPath == null) continue;

            try
            {
                if (conflict.Ours != null)
                {
                    if (ApplyBaseVersion(repo, workspacePath, conflict.Ours))
                        resolvedCount++;
                }
                else
                {
                    if (AcceptBaseDeletion(repo, workspacePath, conflict.Theirs, conflict.Ancestor))
                        resolvedCount++;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to force-resolve conflict for {Path}, skipping", conflictPath);
            }
        }

        repo.Index.Write();
        Log.Information("Force-resolved {Count}/{Total} conflict(s) keeping main's version (main wins)",
            resolvedCount, conflicts.Count);
    }

    /// <summary>
    /// Writes and stages the base (main) version of a conflicting file. Returns true if the file
    /// was written and staged; false when the blob lookup returns null (e.g. corrupted pack or
    /// shallow clone), in which case the conflict is NOT resolved.
    /// </summary>
    private static bool ApplyBaseVersion(Repository repo, WorkspacePath workspacePath, IndexEntry baseEntry)
    {
        var blob = repo.Lookup<Blob>(baseEntry.Id);
        if (blob is null)
            return false;

        var filePath = Path.Combine(workspacePath, baseEntry.Path.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(filePath);
        if (dir != null && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        using (var contentStream = blob.GetContentStream())
        using (var fileStream = File.Create(filePath))
        {
            contentStream.CopyTo(fileStream);
        }

        Commands.Stage(repo, baseEntry.Path);
        return true;
    }

    /// <summary>
    /// The base (main) side deleted the file while the replayed commit changed it: keeps the
    /// deletion. Returns true if the deletion was accepted (file removed and index updated);
    /// false when both Theirs and Ancestor paths are null, meaning nothing was done.
    /// </summary>
    private static bool AcceptBaseDeletion(Repository repo, WorkspacePath workspacePath, IndexEntry? theirs, IndexEntry? ancestor)
    {
        var pathToRemove = theirs?.Path ?? ancestor?.Path;
        if (pathToRemove is null)
            return false;

        var filePath = Path.Combine(workspacePath, pathToRemove.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(filePath))
            File.Delete(filePath);
        repo.Index.Remove(pathToRemove);
        return true;
    }

    /// <summary>
    /// libgit2's rebase does no rename detection, so a branch rename replays as a deletion plus an
    /// addition. Where main changed, renamed or deleted the old path, main's side is kept for it (by
    /// the conflict resolution, or because both sides deleted it), but the branch's copy still lands
    /// at the new path: the file as it was before main's change, next to main's version, or code
    /// main deleted coming back. Main is authoritative for the whole file, so the copy is dropped as
    /// well and both paths are reported for the agent to re-apply. Commits the drop, if any, and
    /// returns the old and new path of each dropped rename.
    /// </summary>
    private static List<string> DropBranchRenamesOfFilesMainChanged(
        Repository repo, WorkspacePath workspacePath, Commit mergeBase, Commit previousHead, Commit baseHead, Identity identity)
    {
        var dropped = new List<string>();
        var renames = repo.Diff.Compare<TreeChanges>(mergeBase.Tree, previousHead.Tree,
            new CompareOptions { Similarity = SimilarityOptions.Renames }).Renamed;

        foreach (var rename in renames)
        {
            var mainChangedOldPath = mergeBase.Tree[rename.OldPath]?.Target.Id != baseHead.Tree[rename.OldPath]?.Target.Id;
            if (!mainChangedOldPath || baseHead.Tree[rename.Path] is not null || repo.Head.Tip.Tree[rename.Path] is null)
                continue;

            var filePath = Path.Combine(workspacePath, rename.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(filePath))
                File.Delete(filePath);
            repo.Index.Remove(rename.Path);
            dropped.Add(rename.OldPath);
            dropped.Add(rename.Path);
            Log.Warning(
                "Rebase: dropped the branch's rename {OldPath} -> {NewPath}, main changed the old path (main wins)",
                rename.OldPath, rename.Path);
        }

        if (dropped.Count > 0)
        {
            repo.Index.Write();
            var signature = new Signature(identity, DateTimeOffset.UtcNow);
            repo.Commit("Drop renamed copies of files main changed (rework rebase, main wins)", signature, signature);
        }

        return dropped;
    }

    private const int MaxContextCommitsPerFile = 20;

    /// <summary>
    /// For each force-resolved file, collects what the rework agent needs to re-apply its work:
    /// the branch's change since the merge base (dropped), main's change since the merge base
    /// (kept) and main's commits that touched the file. A file whose context cannot be read is
    /// skipped; the rework prompt still lists it.
    /// </summary>
    private static List<ForceResolvedFileContext> BuildForceResolvedContext(
        Repository repo, Commit mergeBase, Commit previousHead, Commit baseHead, List<string> files)
    {
        var contexts = new List<ForceResolvedFileContext>(files.Count);
        foreach (var path in files)
        {
            try
            {
                contexts.Add(new ForceResolvedFileContext
                {
                    Path = path,
                    BranchChange = repo.Diff.Compare<Patch>(mergeBase.Tree, previousHead.Tree, [path]).Content,
                    BaseChange = repo.Diff.Compare<Patch>(mergeBase.Tree, baseHead.Tree, [path]).Content,
                    BaseCommits = repo.Commits
                        .QueryBy(path, new CommitFilter { IncludeReachableFrom = baseHead, ExcludeReachableFrom = mergeBase })
                        .Take(MaxContextCommitsPerFile)
                        .Select(entry => $"{entry.Commit.Sha[..8]} {entry.Commit.MessageShort}")
                        .ToList()
                });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Rebase: could not collect rework context for {Path}", path);
            }
        }

        return contexts;
    }

    public static string MapChangeKind(ChangeKind kind) => kind switch
    {
        ChangeKind.Added => "Added",
        ChangeKind.Deleted => "Deleted",
        ChangeKind.Renamed => "Renamed",
        ChangeKind.Copied => "Copied",
        ChangeKind.TypeChanged => "Modified",
        _ => "Modified"
    };
}
