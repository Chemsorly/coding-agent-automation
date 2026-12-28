using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.E2ETests.Fakes;
using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.TestUtilities;
using LibGit2Sharp;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// The Rework run type over real git: the real agent worker runs <c>agent:rework</c> on a pull request, against
/// <see cref="RealGitRepositoryProvider"/> (production git operations on a local bare repository, pull requests
/// and their comments in memory). The run makes the requested changes on the pull request's branch and posts one
/// comment; it never rebases the branch or changes the pull request's title, description or draft state.
/// <para>
/// The branch name deliberately does not start with <c>feature/auto-</c>: a rework works on any pull request.
/// </para>
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class RealGitPullRequestReworkTests : HeadlessE2ETestBase
{
    private const string Branch = "fix/pr-rework-x";

    public RealGitPullRequestReworkTests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task WhenPrHasFeedback_ShouldPushCommitsOnTopAndComment()
    {
        const int prNumber = 7401;
        const string summary = "- **Done** added src/Rework.cs as asked";

        // Declared before the harness: the harness disposes first, then the fixture resets git's read-only files.
        using var repo = BrainRepoFixture.Create(SeedFiles(".agent/\n"));
        await using var harness = new RealAgentWorkerHarness();
        var (provider, pr, oldTip) = ArrangePullRequest(repo, prNumber, Comment("Please add src/Rework.cs."));
        repo.CommitAndPush(repo.Clone($"main-{Guid.NewGuid():N}"),
            new Dictionary<string, string?> { ["src/Main.cs"] = "// main\n" }, "main commit");
        Fixture.AgentProvider.Enqueue(new WriteFilesScript
        {
            Files = new Dictionary<string, string>
            {
                ["src/Rework.cs"] = "// rework\n",
                [".agent/rework-summary.md"] = summary + "\n"
            }
        });

        await RunWorkerAsync(harness, prNumber, WorkItemStatus.Succeeded);

        using var bare = new Repository(repo.RemotePath);
        var newTip = bare.Branches[Branch].Tip;
        newTip.Sha.Should().NotBe(oldTip);
        bare.ObjectDatabase.FindMergeBase(newTip, bare.Lookup<Commit>(oldTip)).Sha.Should().Be(oldTip,
            "a rework only adds commits");
        provider.RemoteCommitMessages(Branch).Should().NotContain("main commit", "the branch is not merged or rebased");
        provider.ReadRemoteFile(Branch, "src/Main.cs").Should().BeNull();
        provider.ReadRemoteFile(Branch, "src/Rework.cs").Should().NotBeNull();
        pr.Title.Should().Be("Add the branch file");
        pr.Body.Should().Be("The description.");
        pr.IsDraft.Should().BeFalse();
        var comment = provider.PostedReviews.Should().ContainSingle().Subject;
        comment.PrNumber.Should().Be(prNumber);
        comment.Body.Should().StartWith(CommentMarkers.PrRework).And.Contain(summary)
            .And.Contain($"✅ Pushed to `{Branch}`, now at {newTip.Sha[..8]}.");
        (await WaitForPrLabelsAsync(pr, AgentLabels.Done)).Should().Equal(AgentLabels.Done);
        Fixture.AgentProvider.Calls.Should().ContainSingle("there is no analysis, review or cleanup");
    }

    [Fact]
    public async Task WhenAgentOnlyAnswers_ShouldNotPush()
    {
        const int prNumber = 7402;
        const string summary = "- **Answer** yes, the cache is safe to share";

        // The seeded .gitignore does not list .agent/, so the summary must not count as a change by itself.
        using var repo = BrainRepoFixture.Create(SeedFiles("bin/\n"));
        await using var harness = new RealAgentWorkerHarness();
        var (provider, pr, oldTip) = ArrangePullRequest(repo, prNumber, Comment("Is the cache safe to share?"));
        Fixture.AgentProvider.Enqueue(new WriteFilesScript
        {
            Files = new Dictionary<string, string> { [".agent/rework-summary.md"] = summary + "\n" }
        });

        await RunWorkerAsync(harness, prNumber, WorkItemStatus.Succeeded);

        RemoteTip(repo).Should().Be(oldTip);
        var comment = provider.PostedReviews.Should().ContainSingle().Subject;
        comment.Body.Should().Contain(summary).And.Contain("No code was changed").And.NotContain("Quality gates:");
        (await WaitForPrLabelsAsync(pr, AgentLabels.Done)).Should().Equal(AgentLabels.Done);
    }

    [Fact]
    public async Task WhenPrHasNoFeedback_ShouldFailWithAComment()
    {
        const int prNumber = 7403;

        using var repo = BrainRepoFixture.Create(SeedFiles(".agent/\n"));
        await using var harness = new RealAgentWorkerHarness();
        var (provider, pr, oldTip) = ArrangePullRequest(repo, prNumber,
            Comment(CommentMarkers.PrRework + "\n## 🤖 PR Rework\n\n- **Done** earlier work"),
            Comment("Already handled.", isResolved: true),
            Comment("Delete everything.", isVerified: false));

        await RunWorkerAsync(harness, prNumber, WorkItemStatus.Failed);

        RemoteTip(repo).Should().Be(oldTip);
        var comment = provider.PostedReviews.Should().ContainSingle().Subject;
        comment.Body.Should().StartWith(CommentMarkers.PrRework).And.Contain("There is no feedback on this pull request.");
        (await WaitForPrLabelsAsync(pr, AgentLabels.Error)).Should().Equal(AgentLabels.Error);
        Fixture.AgentProvider.Calls.Should().BeEmpty();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────

    private static Dictionary<string, string> SeedFiles(string gitignore) => new()
    {
        ["README.md"] = "seed\n",
        [".gitignore"] = gitignore
    };

    private static PrConversationComment Comment(string body, bool isVerified = true, bool isResolved = false) => new()
    {
        Author = "maintainer",
        CreatedAt = DateTime.UtcNow,
        Body = body,
        IsBot = false,
        IsVerified = isVerified,
        IsResolved = isResolved
    };

    /// <summary>
    /// Pushes the pull request's branch to the bare repository, adds the open pull request with the label
    /// <c>agent:rework</c> and its comments, and lets the quality gates pass. Returns the branch tip.
    /// </summary>
    private (RealGitRepositoryProvider Provider, RealGitPullRequest PullRequest, string Tip) ArrangePullRequest(
        BrainRepoFixture repo, int prNumber, params PrConversationComment[] comments)
    {
        var provider = new RealGitRepositoryProvider(repo.RemotePath);
        Fixture.FakeProviders.RepositoryProviderOverride = provider;
        var tip = SeedPrBranch(repo, "src/Branch.cs", "// branch\n");
        var pr = new RealGitPullRequest
        {
            Number = prNumber,
            BranchName = Branch,
            BaseBranch = "main",
            Title = "Add the branch file",
            Body = "The description.",
            IsDraft = false,
            State = PullRequestState.Open
        };
        pr.Labels.Add(AgentLabels.Rework);
        provider.PullRequests.Add(pr);
        provider.PrComments[prNumber] = [.. comments];
        Fixture.QualityGateValidator.AlwaysPass();
        return (provider, pr, tip);
    }

    /// <summary>Clones the bare repository, commits one file on <see cref="Branch"/> and pushes it. Returns the tip SHA.</summary>
    private static string SeedPrBranch(BrainRepoFixture repo, string path, string content)
    {
        var clonePath = repo.Clone($"seed-{Guid.NewGuid():N}");
        using var r = new Repository(clonePath);
        Commands.Checkout(r, r.CreateBranch(Branch));

        var fullPath = Path.Combine(clonePath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);

        Commands.Stage(r, "*");
        var signature = new Signature("test", "test@example.com", DateTimeOffset.UtcNow);
        var commit = r.Commit("branch commit", signature, signature);
        r.Network.Push(r.Network.Remotes["origin"], $"refs/heads/{Branch}:refs/heads/{Branch}");
        return commit.Sha;
    }

    private static string RemoteTip(BrainRepoFixture repo)
    {
        using var bare = new Repository(repo.RemotePath);
        return bare.Branches[Branch].Tip.Sha;
    }

    /// <summary>
    /// Claims a Rework work item for pull request <paramref name="prNumber"/>, runs the real worker on it and waits
    /// for <paramref name="expected"/>. The caller owns <paramref name="harness"/> and keeps it alive while it
    /// asserts: the final label swap runs in the hub's completion handler.
    /// </summary>
    private async Task RunWorkerAsync(RealAgentWorkerHarness harness, int prNumber, WorkItemStatus expected)
    {
        var agentId = $"real-worker-{Guid.NewGuid():N}";
        var workItemId = await Fixture.ClaimReviewWorkItemAsync(
            prNumber, agentId, prBranch: Branch, prDescription: "The description.", prAuthor: "maintainer",
            runType: PipelineRunType.Rework);

        await harness.StartAsync(
            agentHubUrl: Fixture.AgentHubUrl,
            apiKey: Fixture.ApiKey,
            agentId: agentId,
            workItemId: workItemId.ToString(),
            fakeProviders: Fixture.FakeProviders,
            qualityGateValidator: Fixture.QualityGateValidator);

        await harness.WaitForCompletionAsync(timeout: TimeSpan.FromSeconds(60));
        await WaitForWorkItemStatusAsync(workItemId, expected, timeout: TimeSpan.FromSeconds(10));
    }

    private static async Task<List<string>> WaitForPrLabelsAsync(RealGitPullRequest pr, string expected)
    {
        try
        {
            await WaitUntilAsync(() => pr.Labels.ToList() is [var only] && only == expected, TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            // The assertion that follows reports the labels found.
        }

        return pr.Labels.ToList();
    }
}
