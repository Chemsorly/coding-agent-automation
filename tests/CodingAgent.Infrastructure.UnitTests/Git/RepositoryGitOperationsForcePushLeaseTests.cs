using AwesomeAssertions;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Infrastructure.Resilience;
using CodingAgent.Web.TestUtilities;
using LibGit2Sharp;
using Polly;
using BranchPushRefusedException = CodingAgent.Pipeline.Models.BranchPushRefusedException;

namespace CodingAgent.Infrastructure.UnitTests.Git;

/// <summary>
/// Tests for the force-push lease that protects commits a person pushed to an agent's branch
/// while a run was working on it.
/// </summary>
public sealed class RepositoryGitOperationsForcePushLeaseTests : IDisposable
{
    private const string FeatureBranch = "feature/auto-1-test";
    private const string ConflictRefusal = "*someone pushed to the branch during this run*their changes conflict with the run's*";

    private readonly BrainRepoFixture _fixture =
        BrainRepoFixture.Create(new Dictionary<string, string> { ["README.md"] = "seed\n" });
    private readonly string _workPath;

    public RepositoryGitOperationsForcePushLeaseTests() => _workPath = CreateWorkClone();

    public void Dispose() { _fixture.Dispose(); GC.SuppressFinalize(this); }

    private string CreateWorkClone()
    {
        var clonePath = _fixture.Clone("work");
        RepositoryGitOperations.CreateBranch(clonePath, FeatureBranch);
        return clonePath;
    }

    [Fact]
    public async Task ForcePush_AfterOwnPush_Succeeds()
    {
        CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);

        using (var repo = new Repository(_workPath))
            repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
        var rewrittenSha = CommitFile(_workPath, "second.txt", "second\n");

        await PushAsync(_workPath, forcePush: true);

        RemoteTipSha().Should().Be(rewrittenSha);
        LeaseSha(_workPath).Should().Be(rewrittenSha,
            "a successful force push must advance the lease to the rewritten tip");
    }

    [Fact]
    public async Task ForcePush_WhenSomeonePushedMeanwhile_ThrowsAndKeepsTheirCommit()
    {
        CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);

        var person = _fixture.Clone("person");
        RepositoryGitOperations.CheckoutRemoteBranch(person, FeatureBranch);
        var personSha = CommitFile(person, "first.txt", "person\n");
        await PushAsync(person, forcePush: false);

        using (var repo = new Repository(_workPath))
            repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
        CommitFile(_workPath, "first.txt", "run\n");

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*someone pushed to the branch during this run*");
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WhenSomeonePushedBeforeAFetch_StillThrows()
    {
        var firstSha = CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);

        var person = _fixture.Clone("person");
        RepositoryGitOperations.CheckoutRemoteBranch(person, FeatureBranch);
        var personSha = CommitFile(person, "first.txt", "person\n");
        await PushAsync(person, forcePush: false);

        using (var repo = new Repository(_workPath))
            repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
        CommitFile(_workPath, "first.txt", "run\n");

        using (var repo = new Repository(_workPath))
        {
            Commands.Fetch(repo, "origin", Array.Empty<string>(), new FetchOptions(), null);
            repo.Refs[$"refs/remotes/origin/{FeatureBranch}"].TargetIdentifier.Should().Be(personSha,
                "the fetch must advance the remote-tracking ref so this test exercises a divergent remote tip");
        }
        LeaseSha(_workPath).Should().Be(firstSha,
            "the fetch must not move the lease ref");

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*someone pushed to the branch during this run*");
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WithoutLease_Overwrites()
    {
        var person = _fixture.Clone("person");
        RepositoryGitOperations.CreateBranch(person, FeatureBranch);
        CommitFile(person, "person.txt", "person\n");
        await PushAsync(person, forcePush: false);

        var workSha = CommitFile(_workPath, "work.txt", "work\n");
        await PushAsync(_workPath, forcePush: true);

        RemoteTipSha().Should().Be(workSha);
    }

    [Fact]
    public async Task CheckoutRemoteBranch_SetsLeaseToRemoteTip()
    {
        CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);

        var other = _fixture.Clone("other");
        RepositoryGitOperations.CheckoutRemoteBranch(other, FeatureBranch);

        LeaseSha(other).Should().Be(RemoteTipSha());
    }

    [Fact]
    public void EnsureForcePushLease_WhenRemoteTipIsNull_Returns()
    {
        using var repo = new Repository(_workPath);
        repo.Refs.Add(RepositoryGitOperations.LeaseRefName(FeatureBranch), repo.Head.Tip.Id, allowOverwrite: true);

        var act = () => RepositoryGitOperations.EnsureForcePushLease(repo, FeatureBranch, remoteTipSha: null);

        act.Should().NotThrow("a branch missing on the remote is a new branch");
    }

    [Fact]
    public void EnsureForcePushLease_WhenRemoteTipIsAlreadyInHeadHistory_Returns()
    {
        var ancestor = CommitFile(_workPath, "a.txt", "a\n");
        var head = CommitFile(_workPath, "b.txt", "b\n");
        using var repo = new Repository(_workPath);
        repo.Refs.Add(RepositoryGitOperations.LeaseRefName(FeatureBranch), new ObjectId(ancestor), allowOverwrite: true);

        var act = () => RepositoryGitOperations.EnsureForcePushLease(repo, FeatureBranch, head);

        act.Should().NotThrow("the remote tip is already part of local HEAD's history");
    }

    [Fact]
    public async Task ForcePush_WhenSomeonePushedMeanwhile_MergesTheirCommit()
    {
        var personSha = await PersonPushesAsync("person.txt", "person\n");
        var runSha = CommitFile(_workPath, "second.txt", "second\n");

        await PushAsync(_workPath, forcePush: true);

        using var repo = new Repository(_workPath);
        repo.Head.Tip.Parents.Select(p => p.Sha).Should().Equal(runSha, personSha);
        RemoteTipSha().Should().Be(repo.Head.Tip.Sha);
        LeaseSha(_workPath).Should().Be(repo.Head.Tip.Sha);
        File.Exists(Path.Combine(_workPath, "first.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_workPath, "second.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_workPath, "person.txt")).Should().BeTrue();
        repo.RetrieveStatus().IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task ForcePush_AfterARewrite_MergesOnlyTheChangeSinceTheLease()
    {
        await PersonPushesAsync("person.txt", "person\n");

        using (var repo = new Repository(_workPath))
            repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
        CommitFile(_workPath, "second.txt", "second\n");

        await PushAsync(_workPath, forcePush: true);

        using var work = new Repository(_workPath);
        RemoteTipSha().Should().Be(work.Head.Tip.Sha);
        work.Head.Tip.Tree["second.txt"].Should().NotBeNull();
        work.Head.Tip.Tree["person.txt"].Should().NotBeNull();
        work.Head.Tip.Tree["first.txt"].Should().BeNull("the run removed it with its rewrite");
    }

    [Fact]
    public async Task ForcePush_AfterUpdateBranch_KeepsTheMergedBaseCommits()
    {
        var person = await StartWithPersonCloneAsync(
            beforeClone: () => _fixture.WriteFileOnRemote("main.txt", "main\n", "main moves on"));
        using (var repo = new Repository(person))
        {
            var signature = new Signature("test", "test@example.com", DateTimeOffset.UtcNow);
            repo.Merge(repo.Branches["origin/main"], signature,
                new MergeOptions { FastForwardStrategy = FastForwardStrategy.NoFastForward });
        }
        await PushAsync(person, forcePush: false);
        CommitFile(_workPath, "second.txt", "second\n");

        await PushAsync(_workPath, forcePush: true);

        using var work = new Repository(_workPath);
        using var remote = new Repository(_fixture.RemotePath);
        work.Head.Tip.Tree["main.txt"].Should().NotBeNull();
        work.Head.Tip.Tree["second.txt"].Should().NotBeNull();
        work.Branches["origin/main"].Tip.Sha.Should().Be(remote.Branches["main"].Tip.Sha);
    }

    [Fact]
    public async Task ForcePush_WithoutOwnCommits_FastForwardsToTheirCommit()
    {
        var personSha = await PersonPushesAsync("person.txt", "person\n");

        await PushAsync(_workPath, forcePush: true);

        using var repo = new Repository(_workPath);
        repo.Head.Tip.Sha.Should().Be(personSha);
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WithUncommittedFiles_KeepsThem()
    {
        await PersonPushesAsync("person.txt", "person\n");
        CommitFile(_workPath, "second.txt", "second\n");
        File.WriteAllText(Path.Combine(_workPath, "injected.txt"), "injected\n");
        File.WriteAllText(Path.Combine(_workPath, "README.md"), "local\n");

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().NotThrowAsync();
        File.ReadAllText(Path.Combine(_workPath, "injected.txt")).Should().Be("injected\n");
        File.ReadAllText(Path.Combine(_workPath, "README.md")).Should().Be("local\n");
        File.Exists(Path.Combine(_workPath, "person.txt")).Should().BeTrue("their commit was merged");
        using var repo = new Repository(_workPath);
        ((Blob)repo.Head.Tip["README.md"].Target).GetContentText().Should().Be("seed\n");
    }

    [Fact]
    public async Task ForcePush_WhenBothSidesChangedALine_ChangesNothing()
    {
        var personSha = await PersonPushesAsync("first.txt", "person\n");
        var runSha = CommitFile(_workPath, "first.txt", "run\n");

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<BranchPushRefusedException>().WithMessage(ConflictRefusal);
        using var repo = new Repository(_workPath);
        repo.Head.Tip.Sha.Should().Be(runSha);
        File.ReadAllText(Path.Combine(_workPath, "first.txt")).Should().Be("run\n");
        repo.RetrieveStatus().IsDirty.Should().BeFalse();
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WhenTheirChangeHitsAnUncommittedFile_IsRefusedAndNotRetried()
    {
        var personSha = await PersonPushesAsync("README.md", "person\n");
        var runSha = CommitFile(_workPath, "second.txt", "second\n");
        File.WriteAllText(Path.Combine(_workPath, "README.md"), "local text\n");
        var tokenCalls = 0;
        var request = new GitPushRequest(_workPath, _fixture.RemotePath, FeatureBranch, ForcePush: true, "user",
            _ =>
            {
                tokenCalls++;
                return Task.FromResult("token");
            },
            ResiliencePipelineFactory.CreateGitNetworkPipeline(Serilog.Log.Logger));

        var act = () => RepositoryGitOperations.Push(request, CancellationToken.None);

        await act.Should().ThrowAsync<BranchPushRefusedException>().WithMessage(ConflictRefusal);
        tokenCalls.Should().Be(1);
        using var repo = new Repository(_workPath);
        repo.Head.Tip.Sha.Should().Be(runSha);
        File.ReadAllText(Path.Combine(_workPath, "README.md")).Should().Be("local text\n");
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task EnsureForcePushLease_CalledAgainAfterAMerge_AddsNoSecondMerge()
    {
        var personSha = await PersonPushesAsync("person.txt", "person\n");
        var runSha = CommitFile(_workPath, "second.txt", "second\n");
        using var repo = new Repository(_workPath);

        RepositoryGitOperations.EnsureForcePushLease(repo, FeatureBranch, personSha);
        var mergedSha = repo.Head.Tip.Sha;
        RepositoryGitOperations.EnsureForcePushLease(repo, FeatureBranch, personSha);

        mergedSha.Should().NotBe(runSha, "the first call merges their commit");
        repo.Head.Tip.Sha.Should().Be(mergedSha);
    }

    [Fact]
    public async Task ForcePush_WhenHeadIsNotOnTheBranch_IsRefused()
    {
        var personSha = await PersonPushesAsync("person.txt", "person\n");
        CommitFile(_workPath, "second.txt", "second\n");
        using (var repo = new Repository(_workPath))
            Commands.Checkout(repo, repo.Head.Tip);

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<BranchPushRefusedException>().WithMessage(ConflictRefusal);
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WhenTheyAddAFileThatIsIgnoredHere_IsRefused()
    {
        var personSha = await PersonPushesAsync("agent.local", "person\n");
        CommitFile(_workPath, "second.txt", "second\n");
        File.AppendAllText(Path.Combine(_workPath, ".git", "info", "exclude"), "\nagent.local\n");
        File.WriteAllText(Path.Combine(_workPath, "agent.local"), "injected\n");
        using (var repo = new Repository(_workPath))
            repo.Ignore.IsPathIgnored("agent.local").Should().BeTrue();

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<BranchPushRefusedException>().WithMessage(ConflictRefusal);
        File.ReadAllText(Path.Combine(_workPath, "agent.local")).Should().Be("injected\n");
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WhenTheyAddAFileWhereAnIgnoredDirectoryIsHere_IsRefused()
    {
        var personSha = await PersonPushesAsync(".brain", "person\n");
        CommitFile(_workPath, "second.txt", "second\n");
        File.AppendAllText(Path.Combine(_workPath, ".git", "info", "exclude"), "\n.brain/\n");
        var note = Path.Combine(_workPath, ".brain", "note.md");
        Directory.CreateDirectory(Path.GetDirectoryName(note)!);
        File.WriteAllText(note, "injected\n");

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<BranchPushRefusedException>().WithMessage(ConflictRefusal);
        File.ReadAllText(note).Should().Be("injected\n");
        RemoteTipSha().Should().Be(personSha);
    }

    [Fact]
    public async Task ForcePush_WhenSomeonePushedAChangeToATrackedFile_MergesIt()
    {
        await PersonPushesAsync("README.md", "person\n");
        CommitFile(_workPath, "second.txt", "second\n");

        await PushAsync(_workPath, forcePush: true);

        using var repo = new Repository(_workPath);
        RemoteTipSha().Should().Be(repo.Head.Tip.Sha);
        ((Blob)repo.Head.Tip["README.md"].Target).GetContentText().Should().Be("person\n");
        File.ReadAllText(Path.Combine(_workPath, "README.md")).Should().Be("person\n");
    }

    [Fact]
    public async Task ForcePush_WhenSomeonePushedTwoCommits_MergesBoth()
    {
        var person = await StartWithPersonCloneAsync();
        CommitFile(person, "one.txt", "one\n");
        CommitFile(person, "two.txt", "two\n");
        await PushAsync(person, forcePush: false);
        CommitFile(_workPath, "second.txt", "second\n");

        await PushAsync(_workPath, forcePush: true);

        using var repo = new Repository(_workPath);
        repo.Head.Tip.Tree["one.txt"].Should().NotBeNull();
        repo.Head.Tip.Tree["two.txt"].Should().NotBeNull();
        repo.Head.Tip.Tree["second.txt"].Should().NotBeNull();
    }

    [Fact]
    public async Task ForcePush_AfterSomeoneAmendedTheRunsCommit_IsRefusedAndKeepsTheirs()
    {
        var person = await StartWithPersonCloneAsync();
        var amendedSha = CommitFile(person, "first.txt", "amended\n", amend: true);
        await PushAsync(person, forcePush: true);
        // Another file than the amended one: a merge would not conflict, so only the rewrite can refuse the push.
        CommitFile(_workPath, "second.txt", "second\n");

        await AssertPushRefusedForRewrittenHistoryAsync(amendedSha);
    }

    [Fact]
    public async Task ForcePush_AfterSomeoneResetTheBranchBehindTheLease_IsRefused()
    {
        var firstSha = CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);
        CommitFile(_workPath, "second.txt", "second\n");
        await PushAsync(_workPath, forcePush: false);
        var person = _fixture.Clone("person");
        RepositoryGitOperations.CheckoutRemoteBranch(person, FeatureBranch);
        ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(firstSha);
    }

    [Fact]
    public async Task ForcePush_AfterSomeoneRebasedTheBranch_IsRefused()
    {
        var person = await StartWithPersonCloneAsync(
            beforeClone: () => _fixture.WriteFileOnRemote("main.txt", "main\n", "main moves on"));
        var leaseSha = RemoteTipSha();
        await RepositoryGitOperations.MergeFromBase(
            person, _fixture.RemotePath, "main", "user", "token", ResiliencePipeline.Empty, CancellationToken.None);
        await PushAsync(person, forcePush: true);
        var rebasedSha = RemoteTipSha();
        rebasedSha.Should().NotBe(leaseSha, "the person rebased the branch onto the newer base commit");
        CommitFile(_workPath, "second.txt", "second\n");

        await AssertPushRefusedForRewrittenHistoryAsync(rebasedSha);
    }

    [Fact]
    public async Task ForcePush_AfterSomeoneRevertedACommitOfAnUnpushedMerge_DoesNotBringItBack()
    {
        var person = await StartWithPersonCloneAsync();
        var leaseSha = RemoteTipSha();
        var personSha = CommitFile(person, "README.md", "person\n");
        await PushAsync(person, forcePush: false);
        CommitFile(_workPath, "second.txt", "second\n");
        // The run merges their commit, but its push does not succeed: HEAD holds their change, the lease stays old.
        using (var repo = new Repository(_workPath))
            RepositoryGitOperations.EnsureForcePushLease(repo, FeatureBranch, personSha);
        File.ReadAllText(Path.Combine(_workPath, "README.md")).Should().Be("person\n");
        LeaseSha(_workPath).Should().Be(leaseSha);
        var revertSha = CommitFile(person, "README.md", "seed\n");
        await PushAsync(person, forcePush: false);

        await PushAsync(_workPath, forcePush: true);

        using var remote = new Repository(_fixture.RemotePath);
        var tip = remote.Branches[FeatureBranch].Tip;
        ((Blob)tip["README.md"].Target).GetContentText().Should().Be("seed\n", "they reverted their change");
        tip["second.txt"].Should().NotBeNull();
        tip.Parents.Select(p => p.Sha).Should().Contain(revertSha);
    }

    [Fact]
    public async Task ForcePush_AfterTheReplyOfARewrittenPushWasLost_Succeeds()
    {
        var firstSha = CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);
        ResetToParent(_workPath);
        CommitFile(_workPath, "second.txt", "second\n");
        await PushAsync(_workPath, forcePush: true);
        // The server took that push, but its reply was lost: the lease still names the old commit.
        using (var repo = new Repository(_workPath))
            repo.Refs.Add(RepositoryGitOperations.LeaseRefName(FeatureBranch), new ObjectId(firstSha), allowOverwrite: true);
        var thirdSha = CommitFile(_workPath, "third.txt", "third\n");

        await PushAsync(_workPath, forcePush: true);

        RemoteTipSha().Should().Be(thirdSha);
        LeaseSha(_workPath).Should().Be(thirdSha);
    }

    [Fact]
    public async Task ForcePush_WhileHeadIsOffTheBranch_KeepsTheLeaseOnThePushedCommit()
    {
        var pushedSha = CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);
        using (var repo = new Repository(_workPath))
            Commands.Checkout(repo, repo.Head.Tip);
        CommitFile(_workPath, "detached.txt", "detached\n");

        await PushAsync(_workPath, forcePush: true);

        LeaseSha(_workPath).Should().Be(pushedSha, "the push sends the branch, not the detached HEAD");
        using (var repo = new Repository(_workPath))
            Commands.Checkout(repo, repo.Branches[FeatureBranch]);
        var nextSha = CommitFile(_workPath, "second.txt", "second\n");
        await PushAsync(_workPath, forcePush: true);
        RemoteTipSha().Should().Be(nextSha);
    }

    [Theory]
    [InlineData(2)] // back to the lease
    [InlineData(1)] // back to their older commit, which is still newer than the lease
    public async Task ForcePush_AfterSomeoneResetAwayAMergedButUnpushedCommit_IsRefused(int commitsRemoved)
    {
        var person = await StartWithPersonCloneAsync();
        CommitFile(person, "kept.txt", "kept\n");
        var secretSha = CommitFile(person, "secret.txt", "secret\n");
        await PushAsync(person, forcePush: false);
        CommitFile(_workPath, "second.txt", "second\n");
        MergeWithoutPushing(secretSha);
        for (var i = 0; i < commitsRemoved; i++)
            ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(RemoteTipSha());
    }

    [Fact]
    public async Task ForcePush_AfterSomeoneAmendedAMergedButUnpushedCommit_IsRefused()
    {
        var (person, _) = await MergeTheirSecretWithoutPushingAsync();
        using (var repo = new Repository(person))
            Commands.Remove(repo, "secret.txt");
        var amendedSha = CommitFile(person, "other.txt", "other\n", amend: true);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(amendedSha);
    }

    [Fact]
    public async Task ForcePush_AfterSomeoneRemovedAMergedCommitWhoseFileTheRunDeleted_IsRefused()
    {
        var (person, _) = await MergeTheirSecretWithoutPushingAsync();
        CommitRemoval(_workPath, "secret.txt"); // the file is gone here, their commit is still in HEAD's history
        ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(RemoteTipSha());
    }

    // NOTE [WARNING] This test and the revert one below leave the person's file untouched, which hides that the guard stops
    // working once the run changes it: after the rebase the run edits secret.txt, HoldsChange returns false and the push
    // goes through. After a reset by the person the remote history holds "secret" again (the same if the run deleted the
    // file); after a revert the pushed tip still has secret.txt with the run's edit, with no refusal and no conflict. Not a
    // regression, but no test covers it. See the NOTE in RepositoryGitOperations.HoldsChange.
    [Fact]
    public async Task ForcePush_AfterSomeoneRemovedAMergedCommitTheRunThenRebased_IsRefused()
    {
        var (person, _) = await MergeTheirSecretWithoutPushingAsync();
        await RebaseRunOntoMovedMainAsync();
        ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(RemoteTipSha());
    }

    [Fact]
    public async Task ForcePush_AfterARevertOfAMergedCommitTheRunThenRebased_DoesNotBringItBack()
    {
        var (person, _) = await MergeTheirSecretWithoutPushingAsync();
        await RebaseRunOntoMovedMainAsync();
        CommitRemoval(person, "secret.txt");
        await PushAsync(person, forcePush: false);

        await PushAsync(_workPath, forcePush: true);

        using var remote = new Repository(_fixture.RemotePath);
        var tip = remote.Branches[FeatureBranch].Tip;
        tip["secret.txt"].Should().BeNull("they reverted their change");
        tip["second.txt"].Should().NotBeNull();
        tip["main.txt"].Should().NotBeNull();
    }

    [Fact]
    public async Task ForcePush_WhenTheRunEditedAMergedFileAfterARebase_IsRefusedAsAConflict()
    {
        var (person, _) = await MergeTheirSecretWithoutPushingAsync();
        await RebaseRunOntoMovedMainAsync();
        var runSha = CommitFile(_workPath, "secret.txt", "edited\n"); // their change no longer applies to HEAD
        var moreSha = CommitFile(person, "more.txt", "more\n");
        await PushAsync(person, forcePush: false);

        var act = () => PushAsync(_workPath, forcePush: true);

        await act.Should().ThrowAsync<BranchPushRefusedException>().WithMessage(ConflictRefusal);
        RemoteTipSha().Should().Be(moreSha);
        using var work = new Repository(_workPath);
        work.Head.Tip.Sha.Should().Be(runSha);
    }

    [Fact]
    public async Task ForcePush_AfterAPushThatFailed_StillRefusesARemovedCommit()
    {
        var person = await StartWithPersonCloneAsync();
        CommitFile(person, "secret.txt", "secret\n");
        await PushAsync(person, forcePush: false);
        CommitFile(_workPath, "second.txt", "second\n");
        // The server cannot lock the branch, so the push itself fails, after the merge.
        var refLock = Path.Combine([_fixture.RemotePath, "refs", "heads", .. $"{FeatureBranch}.lock".Split('/')]);
        File.WriteAllText(refLock, "");
        var failedPush = () => PushAsync(_workPath, forcePush: true);
        await failedPush.Should().ThrowAsync<LibGit2SharpException>();
        File.Exists(Path.Combine(_workPath, "secret.txt")).Should().BeTrue("their commit was merged before the push");
        File.Delete(refLock);
        ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(RemoteTipSha());
    }

    [Fact]
    public async Task ForcePush_WhileHeadIsOffTheBranch_DoesNotBringBackARemovedCommit()
    {
        var (person, runSha) = await MergeTheirSecretWithoutPushingAsync();
        // HEAD no longer has their commit, but the branch that the push sends still does.
        using (var repo = new Repository(_workPath))
            Commands.Checkout(repo, repo.Lookup<Commit>(runSha));
        ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await AssertPushRefusedForRewrittenHistoryAsync(RemoteTipSha());
    }

    [Fact]
    public async Task ForcePush_AfterTheRunDroppedItsMerge_AppliesTheirChangeAgain()
    {
        var (person, runSha) = await MergeTheirSecretWithoutPushingAsync();
        ResetTo(_workPath, runSha);
        CommitFile(person, "more.txt", "more\n");
        await PushAsync(person, forcePush: false);

        await PushAsync(_workPath, forcePush: true);

        using var remote = new Repository(_fixture.RemotePath);
        var tip = remote.Branches[FeatureBranch].Tip;
        tip["secret.txt"].Should().NotBeNull("they did not remove it");
        tip["more.txt"].Should().NotBeNull();
        tip["second.txt"].Should().NotBeNull();
    }

    [Fact]
    public async Task ForcePush_AfterBothSidesDroppedAMergedCommit_Succeeds()
    {
        var (person, runSha) = await MergeTheirSecretWithoutPushingAsync();
        ResetTo(_workPath, runSha);
        ResetToParent(person);
        await PushAsync(person, forcePush: true);

        await PushAsync(_workPath, forcePush: true);

        RemoteTipSha().Should().Be(runSha);
    }

    [Fact]
    public async Task ForcePush_AfterTheReplyOfAPushedMergeWasLost_KeepsWhatTheRunRemovedSince()
    {
        await MergeTheirSecretWithoutPushingAsync();
        // The server takes the merge, but its reply is lost: the run records no push.
        using (var repo = new Repository(_workPath))
            repo.Network.Push(repo.Network.Remotes["origin"], $"refs/heads/{FeatureBranch}");
        var later = _fixture.Clone("later");
        RepositoryGitOperations.CheckoutRemoteBranch(later, FeatureBranch);
        CommitFile(later, "more.txt", "more\n");
        await PushAsync(later, forcePush: false);
        CommitRemoval(_workPath, "second.txt");

        await PushAsync(_workPath, forcePush: true);

        using var remote = new Repository(_fixture.RemotePath);
        var tip = remote.Branches[FeatureBranch].Tip;
        tip["second.txt"].Should().BeNull("the run removed it after the server had its merge");
        tip["more.txt"].Should().NotBeNull();
    }

    [Fact]
    public async Task ForcePush_AfterAMergeWasPushed_AllowsALaterRewriteByTheRun()
    {
        await PersonPushesAsync("person.txt", "person\n");
        var firstSha = LeaseSha(_workPath);
        CommitFile(_workPath, "second.txt", "second\n");
        await PushAsync(_workPath, forcePush: true); // merges their commit and sends it
        // The run rewrites its history: their commit is gone, commits of its own end with the same content.
        // Two commits, because one made in the same second could be their commit again, SHA and all.
        ResetTo(_workPath, firstSha);
        CommitFile(_workPath, "person.txt", "draft\n");
        CommitFile(_workPath, "person.txt", "person\n");
        await PushAsync(_workPath, forcePush: true);
        var nextSha = CommitFile(_workPath, "third.txt", "third\n");

        await PushAsync(_workPath, forcePush: true);

        RemoteTipSha().Should().Be(nextSha);
    }

    /// <summary>
    /// The person pushes a commit that adds <c>secret.txt</c> and the run merges it, but the run's push does not succeed:
    /// HEAD holds their commit and the lease stays old. Returns the person's clone and the run's commit before the merge.
    /// </summary>
    private async Task<(string Person, string RunSha)> MergeTheirSecretWithoutPushingAsync()
    {
        var person = await StartWithPersonCloneAsync();
        var secretSha = CommitFile(person, "secret.txt", "secret\n");
        await PushAsync(person, forcePush: false);
        var runSha = CommitFile(_workPath, "second.txt", "second\n");
        MergeWithoutPushing(secretSha);
        return (person, runSha);
    }

    /// <summary>What a force push does before it sends: a push that then fails leaves the workspace like this.</summary>
    private void MergeWithoutPushing(string remoteTipSha)
    {
        using var repo = new Repository(_workPath);
        RepositoryGitOperations.EnsureForcePushLease(repo, FeatureBranch, remoteTipSha);
    }

    /// <summary>The run rebases onto a newer base commit, which replays their change as a new commit.</summary>
    private async Task RebaseRunOntoMovedMainAsync()
    {
        _fixture.WriteFileOnRemote("main.txt", "main\n", "main moves on");
        await RepositoryGitOperations.MergeFromBase(
            _workPath, _fixture.RemotePath, "main", "user", "token", ResiliencePipeline.Empty, CancellationToken.None);
        using var repo = new Repository(_workPath);
        repo.Head.Commits.Should().NotContain(c => c.Parents.Count() > 1, "the rebase drops the merge");
        repo.Head.Tip["secret.txt"].Should().NotBeNull("the rebase keeps their change");
    }

    /// <summary>
    /// The run's force push is refused because the branch history was rewritten: the message claims no conflict, the
    /// remote keeps what the person pushed and the workspace stays as it was.
    /// </summary>
    private async Task AssertPushRefusedForRewrittenHistoryAsync(string remoteSha)
    {
        string headSha;
        using (var repo = new Repository(_workPath))
            headSha = repo.Head.Tip.Sha;

        var act = () => PushAsync(_workPath, forcePush: true);

        (await act.Should().ThrowAsync<BranchPushRefusedException>()
                .WithMessage("*someone pushed to the branch during this run*history was rewritten*"))
            .Which.Message.Should().NotContainEquivalentOf("conflict");
        RemoteTipSha().Should().Be(remoteSha);
        using var work = new Repository(_workPath);
        work.Head.Tip.Sha.Should().Be(headSha);
        work.RetrieveStatus().IsDirty.Should().BeFalse();
    }

    /// <summary>The work clone pushes one commit to the branch, then a second clone ("person") checks it out.</summary>
    private async Task<string> StartWithPersonCloneAsync(Action? beforeClone = null)
    {
        CommitFile(_workPath, "first.txt", "first\n");
        await PushAsync(_workPath, forcePush: false);
        beforeClone?.Invoke();

        var person = _fixture.Clone("person");
        RepositoryGitOperations.CheckoutRemoteBranch(person, FeatureBranch);
        return person;
    }

    /// <summary>The person commits one file on the branch and pushes it. Returns the person's commit SHA.</summary>
    private async Task<string> PersonPushesAsync(string name, string content)
    {
        var person = await StartWithPersonCloneAsync();
        var sha = CommitFile(person, name, content);
        await PushAsync(person, forcePush: false);
        return sha;
    }

    private Task PushAsync(string repoPath, bool forcePush) =>
        RepositoryGitOperations.Push(
            new GitPushRequest(repoPath, _fixture.RemotePath, FeatureBranch, forcePush,
                "user", _ => Task.FromResult("token"), ResiliencePipeline.Empty), CancellationToken.None);

    /// <summary>Writes, stages and commits one file on the checked-out branch. Returns the new HEAD SHA.</summary>
    private static string CommitFile(string repoPath, string name, string content, bool amend = false)
    {
        using var repo = new Repository(repoPath);
        File.WriteAllText(Path.Combine(repoPath, name), content);
        Commands.Stage(repo, name);
        var signature = new Signature("test", "test@example.com", DateTimeOffset.UtcNow);
        return repo.Commit($"add {name}", signature, signature, new CommitOptions { AmendPreviousCommit = amend }).Sha;
    }

    private static void ResetToParent(string repoPath)
    {
        using var repo = new Repository(repoPath);
        repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
    }

    private static void ResetTo(string repoPath, string sha)
    {
        using var repo = new Repository(repoPath);
        repo.Reset(ResetMode.Hard, repo.Lookup<Commit>(sha));
    }

    /// <summary>Deletes one file and commits the removal on the checked-out branch.</summary>
    private static void CommitRemoval(string repoPath, string name)
    {
        using var repo = new Repository(repoPath);
        Commands.Remove(repo, name);
        var signature = new Signature("test", "test@example.com", DateTimeOffset.UtcNow);
        repo.Commit($"remove {name}", signature, signature);
    }

    private string RemoteTipSha()
    {
        using var remote = new Repository(_fixture.RemotePath);
        return remote.Branches[FeatureBranch].Tip.Sha;
    }

    private static string LeaseSha(string repoPath)
    {
        using var repo = new Repository(repoPath);
        return repo.Refs[RepositoryGitOperations.LeaseRefName(FeatureBranch)].TargetIdentifier;
    }
}
