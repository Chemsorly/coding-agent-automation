using AwesomeAssertions;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Web.TestUtilities;
using LibGit2Sharp;
using Polly;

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
        var personSha = CommitFile(person, "person.txt", "person\n");
        await PushAsync(person, forcePush: false);

        using (var repo = new Repository(_workPath))
            repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
        CommitFile(_workPath, "second.txt", "second\n");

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
        var personSha = CommitFile(person, "person.txt", "person\n");
        await PushAsync(person, forcePush: false);

        using (var repo = new Repository(_workPath))
            repo.Reset(ResetMode.Hard, repo.Head.Tip.Parents.Single());
        CommitFile(_workPath, "second.txt", "second\n");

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
