using System.Runtime.InteropServices;
using AwesomeAssertions;
using CodingAgent.Agent.Executors;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using LibGit2Sharp;
using Moq;

namespace CodingAgent.Agent.UnitTests.Executors;

/// <summary>
/// A brain consolidation pushes only what the brain review validator checked, whatever the agent does to the git state
/// of its clone: commits of its own, a moved branch behind a detached HEAD, a working tree configured elsewhere, a
/// symbolic link. Runs the executor with the real <see cref="BrainUpdateService"/> against a temporary brain repository;
/// the agent is a stub that changes the clone the way a CLI with a shell can. No Category trait: runs in CI's unit suite.
/// </summary>
public sealed class BrainConsolidationAgentGitStateTests : IDisposable
{
    private const string SeedSkill = BrainLayout.SkillMarker + "\n- [2+] For a, b (#1, #2).\n";
    private const string ReviewedSkill = BrainLayout.SkillMarker + "\n- [2+] For a, b (#1, #2).\n- [2+] For c, d (#3, #4).\n";
    private const string OutsidePath = "notes/outside.md";

    private readonly BrainRepoFixture _brain;
    private readonly string _workspaceBase;
    private readonly string _clonedSha;
    private readonly Mock<IAgentProvider> _agent = new();

    public BrainConsolidationAgentGitStateTests()
    {
        _brain = BrainRepoFixture.Create(new Dictionary<string, string>
        {
            [BrainLayout.ReadmePath] = BrainReadmeTemplate.Text,
            [BrainLayout.GeneralSkillPath] = SeedSkill
        });
        _workspaceBase = Path.Combine(Path.GetTempPath(), $"brain-agent-git-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceBase);
        _clonedSha = RemoteTip().Sha;
    }

    public void Dispose()
    {
        _brain.Dispose();
        if (Directory.Exists(_workspaceBase))
        {
            // Git object files are read-only on Windows.
            foreach (var file in Directory.EnumerateFiles(_workspaceBase, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_workspaceBase, recursive: true);
        }
    }

    [Fact]
    public async Task WhenTheAgentCommitsAFileOutsideTheSkillPaths_RefusesTheReviewAndPushesNothing()
    {
        var result = await RunAsync(clone =>
        {
            Write(clone, OutsidePath, "not reviewed\n");
            CommitEverything(clone);
            // A valid change left in the working tree, so the review commit is not empty.
            Write(clone, BrainLayout.GeneralSkillPath, ReviewedSkill);
        });

        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.DisallowedPath);
        RemoteTip().Sha.Should().Be(_clonedSha, "a refused review pushes nothing, the agent's own commit included");
    }

    [Fact]
    public async Task WhenTheAgentCommitsItsSkillChange_PushesItAsTheReviewCommitOnTheClonedCommit()
    {
        var result = await RunAsync(clone =>
        {
            Write(clone, BrainLayout.GeneralSkillPath, ReviewedSkill);
            CommitEverything(clone);
        });

        result.Success.Should().BeTrue(result.ErrorMessage);
        var tip = RemoteTip();
        tip.ParentShas.Should().Equal([_clonedSha], "the agent's commit is replaced by the worker's review commit");
        tip.Message.Should().StartWith("brain: review run");
        _brain.RemoteFiles()[BrainLayout.GeneralSkillPath].Should().Be(ReviewedSkill);
        _brain.RemoteFiles().Keys.Should().NotContain(path => path.StartsWith(".agent/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenTheAgentMovesTheBaseBranchBehindADetachedHead_PushesOnlyTheValidatedChange()
    {
        var result = await RunAsync(clone =>
        {
            using (var repo = new Repository(clone))
            using (var outside = new MemoryStream("not reviewed\n"u8.ToArray()))
            {
                var cloned = repo.Head.Tip;
                var tree = TreeDefinition.From(cloned.Tree);
                tree.Add(OutsidePath, repo.ObjectDatabase.CreateBlob(outside), Mode.NonExecutableFile);
                var signature = AgentSignature();
                var crafted = repo.ObjectDatabase.CreateCommit(
                    signature, signature, "crafted", repo.ObjectDatabase.CreateTree(tree), [cloned], prettifyMessage: false);
                Commands.Checkout(repo, cloned);
                repo.Refs.UpdateTarget("refs/heads/main", crafted.Sha);
            }
            Write(clone, BrainLayout.GeneralSkillPath, ReviewedSkill);
        });

        result.Success.Should().BeTrue(result.ErrorMessage);
        _brain.RemoteFiles().Should().NotContainKey(OutsidePath);
        _brain.RemoteFiles()[BrainLayout.GeneralSkillPath].Should().Be(ReviewedSkill);
        RemoteTip().ParentShas.Should().Equal([_clonedSha]);
    }

    [Fact]
    public async Task WhenTheAgentPointsTheCloneAtAnotherWorkingTree_PushesTheValidatedWorkspaceFiles()
    {
        var elsewhere = Path.Combine(_workspaceBase, "elsewhere");
        var result = await RunAsync(clone =>
        {
            Write(elsewhere, BrainLayout.ReadmePath, BrainReadmeTemplate.Text);
            Write(elsewhere, BrainLayout.GeneralSkillPath, "not reviewed\n");
            using (var repo = new Repository(clone))
                repo.Config.Set("core.worktree", elsewhere, ConfigurationLevel.Local);
            Write(clone, BrainLayout.GeneralSkillPath, ReviewedSkill);
        });

        result.Success.Should().BeTrue(result.ErrorMessage);
        _brain.RemoteFiles()[BrainLayout.GeneralSkillPath].Should().Be(ReviewedSkill,
            "the worker commits the files it validated, not another directory's");
    }

    [SkipOnWindowsFact]
    public async Task WhenTheAgentReplacesASkillFileWithASymbolicLink_RefusesTheReviewAndPushesNothing()
    {
        var target = Path.Combine(_workspaceBase, "outside-skill.md");
        await File.WriteAllTextAsync(target, ReviewedSkill);
        var result = await RunAsync(clone =>
        {
            var skill = Path.Combine(clone, "general", "SKILL.md");
            File.Delete(skill);
            File.CreateSymbolicLink(skill, target);
        });

        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.ValidationError);
        RemoteTip().Sha.Should().Be(_clonedSha);
    }

    [Fact]
    public async Task WhenTheAgentWritesASecretIntoASkill_PushesItMasked()
    {
        var result = await RunAsync(
            clone => Write(clone, BrainLayout.GeneralSkillPath, SeedSkill + "- [2+] For c, use canary-token-1 (#3, #4).\n"),
            new Dictionary<string, string> { ["API_TOKEN"] = "canary-token-1" });

        result.Success.Should().BeTrue(result.ErrorMessage);
        _brain.RemoteFiles()[BrainLayout.GeneralSkillPath].Should().Be(SeedSkill + "- [2+] For c, use *** (#3, #4).\n");
    }

    [Fact]
    public async Task WhenASecretValueIsAWordTheBrainAlreadyContains_LeavesTheTextAlone()
    {
        // "2+] " is part of every skill line: masking it would destroy lines the agent never touched.
        var result = await RunAsync(
            clone => Write(clone, BrainLayout.GeneralSkillPath, ReviewedSkill),
            new Dictionary<string, string> { ["SHORT"] = "2+] " });

        result.Success.Should().BeTrue(result.ErrorMessage);
        _brain.RemoteFiles()[BrainLayout.GeneralSkillPath].Should().Be(ReviewedSkill);
    }

    /// <summary>
    /// The steering files of a Kiro review lie in the clone while the agent runs. They do not count against the review
    /// and do not reach the brain.
    /// </summary>
    [Fact]
    public async Task WhenAKiroReviewHasSteering_PushesTheReviewWithoutTheSteeringFiles()
    {
        (string? Project, string? Repo) seen = default;

        var result = await RunAsync(
            clone =>
            {
                seen = SteeringTestFiles.Read(Path.Combine(clone, ".kiro", "steering"));
                Write(clone, BrainLayout.GeneralSkillPath, ReviewedSkill);
            },
            projectSteering: "project steering", repoSteering: "repository steering");

        seen.Project.Should().Contain("project steering", "the review has to run with the steering files in the clone");
        seen.Repo.Should().Contain("repository steering");
        result.Success.Should().BeTrue(result.ErrorMessage);
        _brain.RemoteFiles()[BrainLayout.GeneralSkillPath].Should().Be(ReviewedSkill);
        _brain.RemoteFiles().Keys.Should().NotContain(path => path.StartsWith(".kiro/", StringComparison.Ordinal));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs a brain consolidation whose agent changes the clone with <paramref name="agentChangesTheClone"/> on its first
    /// call and writes a valid review summary. The adversarial review is off, so a repair round is the only other call.
    /// </summary>
    private async Task<ConsolidationJobResult> RunAsync(
        Action<string> agentChangesTheClone, Dictionary<string, string>? agentSecrets = null,
        string? projectSteering = null, string? repoSteering = null)
    {
        var calls = 0;
        _agent
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) =>
            {
                if (calls++ > 0) return;
                agentChangesTheClone(request.WorkspacePath);
                Write(request.WorkspacePath, CodingAgent.Pipeline.AgentWorkspacePaths.BrainReviewSummaryFilePath, "{}");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var job = new ConsolidationJobMessage
        {
            JobId = Guid.NewGuid().ToString(),
            Type = ConsolidationRunType.BrainConsolidation,
            TemplateId = "template-1",
            TemplateName = "Test Template",
            ProviderConfigs = [],
            PipelineConfiguration = new PipelineConfiguration
            {
                WorkspaceBaseDirectory = _workspaceBase,
                BrainConsolidationReviewEnabled = false,
                TransientRetryDelay = TimeSpan.Zero
            },
            LastSuccessfulRunUtc = DateTime.UtcNow.AddDays(-7),
            AgentSecrets = agentSecrets ?? new Dictionary<string, string>(),
            ProjectSteeringContent = projectSteering,
            RepoSteeringContent = repoSteering
        };

        var executor = new BrainConsolidationExecutor(Serilog.Core.Logger.None, new BrainUpdateService(Serilog.Core.Logger.None));
        return await executor.ExecuteAsync(job, _brain.Provider().Object, _agent.Object, CancellationToken.None);
    }

    private static void Write(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    /// <summary>What <c>git add -A &amp;&amp; git commit</c> in the clone does.</summary>
    private static void CommitEverything(string clone)
    {
        using var repo = new Repository(clone);
        Commands.Stage(repo, "*");
        var signature = AgentSignature();
        repo.Commit("agent: own commit", signature, signature);
    }

    private static Signature AgentSignature() => new("agent", "agent@example.com", DateTimeOffset.UtcNow);

    private (string Sha, IReadOnlyList<string> ParentShas, string Message) RemoteTip()
    {
        using var repo = new Repository(_brain.RemotePath);
        var tip = repo.Branches["main"].Tip;
        return (tip.Sha, tip.Parents.Select(p => p.Sha).ToList(), tip.Message);
    }

    /// <summary>Symbolic links need administrator rights on Windows; CI runs these tests on Linux.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class SkipOnWindowsFactAttribute : FactAttribute
    {
        public SkipOnWindowsFactAttribute()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Skip = "Creating a symbolic link needs administrator rights on Windows";
        }
    }
}
