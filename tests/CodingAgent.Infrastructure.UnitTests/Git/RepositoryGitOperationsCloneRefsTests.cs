using AwesomeAssertions;
using CodingAgent.Infrastructure.Git;
using LibGit2Sharp;
using Polly;

namespace CodingAgent.Infrastructure.UnitTests.Git;

/// <summary>
/// A clone names the base branch to check out, but must bring every branch and tag of the remote: a triage searches
/// the history of all branches for a fix, and asks which tags and release branches contain it.
/// </summary>
public sealed class RepositoryGitOperationsCloneRefsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"rgo-clone-refs-{Guid.NewGuid():N}");

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git object files are read-only on Windows
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Clone_OfABaseBranch_BringsAllBranchesTagsAndTheirHistory()
    {
        var origin = Path.Combine(_root, "origin");
        var workspace = Path.Combine(_root, "workspace");
        string fixOnRelease, taggedOnly;
        Repository.Init(origin);
        using (var repo = new Repository(origin))
        {
            repo.Refs.UpdateTarget("HEAD", "refs/heads/main"); // whatever init.defaultBranch says
            Commit(repo, "first");
            var baseBranch = repo.Branches["main"];
            Commands.Checkout(repo, repo.CreateBranch("release/1.0"));
            fixOnRelease = Commit(repo, "fix on the release branch").Sha;
            repo.ApplyTag("v1.0", new Signature("Dev", "dev@example.com", DateTimeOffset.UtcNow), "Release 1.0");
            Commands.Checkout(repo, repo.CreateBranch("hotfix"));
            taggedOnly = Commit(repo, "a commit only a tag reaches").Sha;
            repo.ApplyTag("v1.0.1");
            Commands.Checkout(repo, baseBranch);
            repo.Branches.Remove("hotfix");
        }

        await RepositoryGitOperations.Clone(workspace, origin, "main", "x-access-token", "token", ResiliencePipeline.Empty, CancellationToken.None);

        using var clone = new Repository(workspace);
        clone.Head.FriendlyName.Should().Be("main");
        clone.Branches["origin/release/1.0"].Tip.Sha.Should().Be(fixOnRelease);
        clone.Tags.Select(t => t.FriendlyName).Should().BeEquivalentTo("v1.0", "v1.0.1");
        clone.Lookup<Commit>(taggedOnly).Should().NotBeNull("a release can be tagged on a branch that is gone");
        clone.Info.IsShallow.Should().BeFalse();
    }

    private static Commit Commit(Repository repo, string message)
    {
        var signature = new Signature("Dev", "dev@example.com", DateTimeOffset.UtcNow);
        return repo.Commit(message, signature, signature, new CommitOptions { AllowEmptyCommit = true });
    }
}
