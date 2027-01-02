using AwesomeAssertions;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline.Interfaces;
using Moq;
using NGitLab;
using NGitLab.Models;
using Xunit;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Tests for <see cref="GitLabRepositoryProvider.GetCommitCountSinceAsync"/>.
/// </summary>
public class GitLabRepositoryProviderCommitCountTests
{
    private const string BaseBranch = "release/1.0";
    private const int ProjectId = 42;

    [Fact]
    public async Task GetCommitCountSinceAsync_CountsTheCommitsOfTheBaseBranch()
    {
        GetCommitsRequest? captured = null;
        var commits = Enumerable.Range(0, 3).Select(_ => new Commit()).ToList();
        var provider = CreateProvider(commits, request => captured = request);
        var since = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.FromHours(2));

        var count = await provider.GetCommitCountSinceAsync(since, CancellationToken.None);

        count.Should().Be(3);
        captured.Should().NotBeNull();
        captured!.RefName.Should().Be(BaseBranch);
        captured.Since.Should().Be(since.UtcDateTime);
        captured.Since!.Value.Kind.Should().Be(DateTimeKind.Utc);
        captured.PerPage.Should().Be(100u);
    }

    [Fact]
    public async Task GetCommitCountSinceAsync_StopsAt1000()
    {
        var provider = CreateProvider(EndlessCommits());

        var count = await provider.GetCommitCountSinceAsync(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

        count.Should().Be(1000);
    }

    private static IRepositoryProvider CreateProvider(
        IEnumerable<Commit> commits, Action<GetCommitsRequest>? onRequest = null)
    {
        var repoClientMock = new Mock<IRepositoryClient>();
        repoClientMock
            .Setup(r => r.GetCommits(It.IsAny<GetCommitsRequest>()))
            .Callback<GetCommitsRequest>(request => onRequest?.Invoke(request))
            .Returns(commits);

        var clientMock = new Mock<IGitLabClient>();
        clientMock.Setup(c => c.GetRepository(ProjectId)).Returns(repoClientMock.Object);

        return new GitLabRepositoryProvider(clientMock.Object, ProjectId, BaseBranch);
    }

    private static IEnumerable<Commit> EndlessCommits()
    {
        while (true)
            yield return new Commit();
    }
}
