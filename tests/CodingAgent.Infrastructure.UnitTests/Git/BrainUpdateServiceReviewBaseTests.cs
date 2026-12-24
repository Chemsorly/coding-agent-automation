using AwesomeAssertions;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using LibGit2Sharp;

namespace CodingAgent.Infrastructure.UnitTests.Git;

/// <summary>
/// The review base commit operations of <see cref="BrainUpdateService"/>: a brain consolidation validates and commits
/// against the commit its agent started from, whatever the agent did to HEAD, the branch, the index or the configured
/// working tree of its clone. Temporary git repositories; no Category trait, runs in CI's unit suite.
/// </summary>
public sealed class BrainUpdateServiceReviewBaseTests : IDisposable
{
    private const string Skill = "general/SKILL.md";

    private readonly BrainRepoFixture _brain = BrainRepoFixture.Create(new Dictionary<string, string>
    {
        ["README.md"] = "# Brain\n",
        [Skill] = "skill\n",
        [".gitignore"] = "ignored/\n"
    });
    private readonly BrainUpdateService _sut = new(Serilog.Core.Logger.None);
    private readonly string _clone;
    private readonly string _baseSha;

    public BrainUpdateServiceReviewBaseTests()
    {
        _clone = _brain.Clone("workspace");
        using var repo = new Repository(_clone);
        _baseSha = repo.Head.Tip.Sha;
    }

    public void Dispose() => _brain.Dispose();

    [Fact]
    public void GetHeadCommitSha_ReturnsTheCheckedOutCommit()
    {
        _sut.GetHeadCommitSha(_clone).Should().Be(_baseSha);
    }

    [Fact]
    public void GetWorkingTreeChanges_AfterTheAgentCommittedAndStaged_ReportsTheWorkingTreeAgainstTheBaseCommit()
    {
        Write(Skill, "skill, committed by the agent\n");
        File.Delete(Path.Combine(_clone, "README.md"));
        CommitEverything();
        Write("technology/dotnet/SKILL.md", "new skill\n");
        Write("notes/staged.md", "staged, then deleted\n");
        using (var repo = new Repository(_clone))
            Commands.Stage(repo, "notes/staged.md");
        File.Delete(Path.Combine(_clone, "notes", "staged.md"));

        var changes = _sut.GetWorkingTreeChanges(_clone, _baseSha);

        changes.Should().BeEquivalentTo(new[]
        {
            new BrainPathChange(Skill, BrainPathChangeKind.Modified),
            new BrainPathChange("README.md", BrainPathChangeKind.Deleted),
            new BrainPathChange("technology/dotnet/SKILL.md", BrainPathChangeKind.Added)
        });
    }

    [Fact]
    public void GetWorkingTreeChanges_IgnoredFile_IsLeftOut()
    {
        Write("ignored/scratch.md", "scratch\n");

        _sut.GetWorkingTreeChanges(_clone, _baseSha).Should().BeEmpty();
    }

    [Fact]
    public void GetWorkingTreeChanges_WorkingTreeConfiguredElsewhere_ReadsTheWorkspace()
    {
        var elsewhere = Path.Combine(Path.GetDirectoryName(_clone)!, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "README.md"), "# Elsewhere\n");
        using (var repo = new Repository(_clone))
            repo.Config.Set("core.worktree", elsewhere, ConfigurationLevel.Local);
        Write(Skill, "skill, reviewed\n");

        _sut.GetWorkingTreeChanges(_clone, _baseSha).Should().BeEquivalentTo(new[]
        {
            new BrainPathChange(Skill, BrainPathChangeKind.Modified)
        });
    }

    [Fact]
    public void GetWorkingTreeChanges_UnknownCommit_Throws()
    {
        var act = () => _sut.GetWorkingTreeChanges(_clone, new string('0', 40));

        act.Should().Throw<InvalidOperationException>();
    }

    [SkipOnWindowsFact(NoSymbolicLinksOnWindows)]
    public void GetWorkingTreeChanges_SkillFileReplacedByASymbolicLink_Throws()
    {
        var target = Path.Combine(Path.GetDirectoryName(_clone)!, "outside.md");
        File.WriteAllText(target, "outside\n");
        File.Delete(Path.Combine(_clone, "general", "SKILL.md"));
        File.CreateSymbolicLink(Path.Combine(_clone, "general", "SKILL.md"), target);

        var act = () => _sut.GetWorkingTreeChanges(_clone, _baseSha);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{Skill}*");
    }

    [SkipOnWindowsFact(NoSymbolicLinksOnWindows)]
    public void GetWorkingTreeChanges_SymbolicLinkUnderTheAgentDirectory_IsReported()
    {
        var target = Path.Combine(Path.GetDirectoryName(_clone)!, "outside.md");
        File.WriteAllText(target, "outside\n");
        Directory.CreateDirectory(Path.Combine(_clone, ".agent"));
        File.CreateSymbolicLink(Path.Combine(_clone, ".agent", "link.md"), target);

        _sut.GetWorkingTreeChanges(_clone, _baseSha).Should().BeEquivalentTo(new[]
        {
            new BrainPathChange(".agent/link.md", BrainPathChangeKind.Added)
        });
    }

    [Fact]
    public void ReadFilesAtCommit_AfterTheAgentCommitted_ReturnsTheFilesOfTheBaseCommit()
    {
        Write(Skill, "skill, committed by the agent\n");
        Write("notes/extra.md", "extra\n");
        CommitEverything();

        var files = _sut.ReadFilesAtCommit(_clone, _baseSha);

        files.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["README.md"] = "# Brain\n",
            [Skill] = "skill\n",
            [".gitignore"] = "ignored/\n"
        });
    }

    [Fact]
    public void ResetBranchToCommit_AfterAMovedBranchADetachedHeadAndStagedFiles_CommitsOnlyTheWorkingTreeOnTheBaseCommit()
    {
        Write("notes/committed.md", "committed by the agent\n");
        CommitEverything();
        using (var repo = new Repository(_clone))
        {
            Commands.Checkout(repo, repo.Lookup<Commit>(_baseSha));
            Write("notes/staged.md", "staged, then deleted\n");
            Commands.Stage(repo, "notes/staged.md");
        }
        File.Delete(Path.Combine(_clone, "notes", "staged.md"));
        Write(Skill, "skill, reviewed\n");

        _sut.ResetBranchToCommit(_clone, "main", _baseSha);
        RepositoryGitOperations.CommitAll(_clone, "brain: review run r1", null, allowEmpty: false);

        using var after = new Repository(_clone);
        after.Head.CanonicalName.Should().Be("refs/heads/main");
        after.Head.Tip.Parents.Select(p => p.Sha).Should().Equal(_baseSha);
        after.Diff.Compare<TreeChanges>(after.Lookup<Commit>(_baseSha).Tree, after.Head.Tip.Tree)
            .Select(c => c.Path.Replace('\\', '/'))
            .Should().Equal(Skill);
        File.ReadAllText(Path.Combine(_clone, "general", "SKILL.md")).Should().Be("skill, reviewed\n");
    }

    [Fact]
    public void ResetBranchToCommit_WorkingTreeConfiguredLocally_RemovesIt()
    {
        using (var repo = new Repository(_clone))
            repo.Config.Set("core.worktree", Path.GetTempPath(), ConfigurationLevel.Local);

        _sut.ResetBranchToCommit(_clone, "main", _baseSha);

        using var after = new Repository(_clone);
        after.Config.Get<string>("core.worktree").Should().BeNull();
    }

    [Fact]
    public void ResetBranchToCommit_WorkingTreeConfiguredInAnIncludedFile_Throws()
    {
        var included = Path.Combine(Path.GetDirectoryName(_clone)!, "included.gitconfig");
        File.WriteAllText(included, $"[core]\n\tworktree = {Path.GetTempPath().Replace('\\', '/')}\n");
        using (var repo = new Repository(_clone))
            repo.Config.Set("include.path", included.Replace('\\', '/'), ConfigurationLevel.Local);

        var act = () => _sut.ResetBranchToCommit(_clone, "main", _baseSha);

        act.Should().Throw<InvalidOperationException>().WithMessage("*working tree*");
    }

    [Fact]
    public void ResetBranchToCommit_UnknownCommit_ThrowsAndLeavesTheBranch()
    {
        var act = () => _sut.ResetBranchToCommit(_clone, "main", new string('0', 40));

        act.Should().Throw<InvalidOperationException>();
        using var repo = new Repository(_clone);
        repo.Head.Tip.Sha.Should().Be(_baseSha);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────

    private void Write(string relativePath, string content)
    {
        var fullPath = Path.Combine(_clone, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    /// <summary>What <c>git add -A &amp;&amp; git commit</c> in the clone does.</summary>
    private void CommitEverything()
    {
        using var repo = new Repository(_clone);
        Commands.Stage(repo, "*");
        var signature = new Signature("agent", "agent@example.com", DateTimeOffset.UtcNow);
        repo.Commit("agent: own commit", signature, signature);
    }

    private const string NoSymbolicLinksOnWindows = "Creating a symbolic link needs administrator rights on Windows; CI runs on Linux";
}
