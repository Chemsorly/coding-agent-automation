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

        await act.Should().ThrowAsync<BranchPushRefusedException>();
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

        await act.Should().ThrowAsync<BranchPushRefusedException>();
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

        await act.Should().ThrowAsync<BranchPushRefusedException>();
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

        await act.Should().ThrowAsync<BranchPushRefusedException>();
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

        await act.Should().ThrowAsync<BranchPushRefusedException>();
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
    private static string CommitFile(string repoPath, string name, string content)
    {
        using var repo = new Repository(repoPath);
        File.WriteAllText(Path.Combine(repoPath, name), content);
        Commands.Stage(repo, name);
        var signature = new Signature("test", "test@example.com", DateTimeOffset.UtcNow);
        return repo.Commit($"add {name}", signature, signature).Sha;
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
