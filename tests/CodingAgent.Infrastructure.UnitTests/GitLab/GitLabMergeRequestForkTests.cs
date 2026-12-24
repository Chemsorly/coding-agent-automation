using AwesomeAssertions;
using CodingAgent.Infrastructure.GitLab;
using Moq;
using NGitLab;
using NGitLab.Models;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Merge requests whose source branch lives in a fork: <see cref="GitLabRepositoryProvider"/> marks them
/// <c>IsFromFork</c> in its listings, and never returns them as agent merge requests, whatever their branch is called.
/// Uses Moq because NGitLab.Mock builds every merge request inside its own project.
/// </summary>
public class GitLabMergeRequestForkTests
{
    private const long ProjectId = 1;
    private const long ForkProjectId = 2;

    private static MergeRequest Mr(long iid, string sourceBranch, long sourceProjectId) => new()
    {
        Iid = iid,
        Title = $"MR {iid}",
        Description = "description",
        Labels = [],
        SourceBranch = sourceBranch,
        TargetBranch = "main",
        WebUrl = $"https://gitlab.example.com/group/project/-/merge_requests/{iid}",
        State = "opened",
        CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        SourceProjectId = sourceProjectId,
        TargetProjectId = ProjectId,
    };

    private static GitLabRepositoryProvider CreateProvider(params MergeRequest[] mergeRequests)
    {
        var discussions = new Mock<IMergeRequestDiscussionClient>();
        discussions.Setup(d => d.All).Returns([]);

        var mergeRequestClient = new Mock<IMergeRequestClient>();
        mergeRequestClient.Setup(m => m.Get(It.IsAny<MergeRequestQuery>())).Returns(mergeRequests);
        mergeRequestClient.Setup(m => m.Discussions(It.IsAny<long>())).Returns(discussions.Object);

        var users = new Mock<IUserClient>();
        users.Setup(u => u.GetCurrentUserAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Session { Id = 1 });

        var client = new Mock<IGitLabClient>();
        client.Setup(c => c.Users).Returns(users.Object);
        client.Setup(c => c.GetMergeRequest(It.IsAny<NGitLab.Models.ProjectId>())).Returns(mergeRequestClient.Object);

        return new GitLabRepositoryProvider(client.Object, (int)ProjectId, "main");
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_MarksOnlyMergeRequestsFromAnotherProjectAsForks()
    {
        var provider = CreateProvider(
            Mr(1, "feature/auto-42-own", ProjectId),
            Mr(2, "feature/auto-42-fork", ForkProjectId),
            Mr(3, "feature/auto-42-unknown", sourceProjectId: 0));

        var page = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        page.Items.Select(p => (p.Number, p.IsFromFork)).Should().Equal(
            (1, false), (2, true), (3, true));
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_MergeRequestsFromForks_AreNotAgentMergeRequests()
    {
        var provider = CreateProvider(
            Mr(10, "feature/auto-42-own", ProjectId),
            Mr(11, "feature/auto-42-fork", ForkProjectId));

        var result = await provider.GetAgentPullRequestsAsync("42", CancellationToken.None);

        result.Should().ContainSingle().Which.Number.Should().Be(10);
    }
}
