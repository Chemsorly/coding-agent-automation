using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;

namespace CodingAgent.Infrastructure.UnitTests;

#pragma warning disable CS8602 // WireMock ILogEntry.RequestMessage is always populated

/// <summary>
/// <see cref="GitHubIssueProvider.UpdateCommentAsync"/> edits only a comment on the given issue (or pull request) that
/// the token's own account wrote. A comment id is repository-wide, and an edited comment keeps its author, so editing
/// a maintainer's comment would make the new text read as theirs.
/// </summary>
[Collection("GitHubTelemetry")]
public class GitHubIssueProviderUpdateCommentOwnershipTests : WireMockTestBase
{
    private const string Owner = "test-owner";
    private const string Repo = "test-repo";
    private const string PipelineLogin = "pipeline-app[bot]";

    private GitHubIssueProvider CreateProvider() =>
        new(new GitHubConnectionInfo(Server.Url!, Owner, Repo), "fake-token");

    private static string CommentPath(long id) => ApiPath($"/repos/{Owner}/{Repo}/issues/comments/{id}");

    private void StubComment(long id, int issueNumber, string author, string kind = "issues") =>
        StubGet(CommentPath(id), new
        {
            id,
            body = "old",
            user = new { login = author, id = 9, type = author.EndsWith("[bot]", StringComparison.Ordinal) ? "Bot" : "User" },
            author_association = "MEMBER",
            html_url = $"https://github.com/{Owner}/{Repo}/{kind}/{issueNumber}#issuecomment-{id}",
            created_at = "2026-01-15T10:30:00Z",
            updated_at = "2026-01-15T10:30:00Z"
        });

    private void StubViewer(string login) =>
        StubPost("/graphql", new { data = new { viewer = new { login } } });

    private void StubUpdate(long id) =>
        StubPatch(CommentPath(id), BuildCommentJson(id, "new", PipelineLogin));

    private int UpdateRequests(long id) => Server.LogEntries.Count(e =>
        e.RequestMessage.Method == "PATCH" && e.RequestMessage.Path == CommentPath(id));

    [Theory]
    [InlineData("issues")]
    [InlineData("pull")]
    public async Task UpdateCommentAsync_WhenThePipelineWroteTheCommentOnThisIssue_ShouldUpdateIt(string kind)
    {
        StubComment(100, 42, PipelineLogin, kind);
        StubViewer(PipelineLogin);
        StubUpdate(100);

        await using var provider = CreateProvider();
        await provider.UpdateCommentAsync("42", 100L, "## 🤖 Agent Analysis\nnew", CancellationToken.None);

        UpdateRequests(100).Should().Be(1);
        Server.LogEntries.Single(e => e.RequestMessage.Method == "PATCH").RequestMessage.Body
            .Should().Contain("Agent Analysis");
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenAMaintainerWroteTheComment_ShouldRefuse()
    {
        StubComment(101, 42, "maintainer");
        StubViewer(PipelineLogin);
        StubUpdate(101);

        await using var provider = CreateProvider();
        var act = () => provider.UpdateCommentAsync("42", 101L, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not written by this pipeline's account*");
        UpdateRequests(101).Should().Be(0);
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenAnotherBotWroteTheComment_ShouldRefuse()
    {
        StubComment(102, 42, "other-app[bot]");
        StubViewer(PipelineLogin);
        StubUpdate(102);

        await using var provider = CreateProvider();
        var act = () => provider.UpdateCommentAsync("42", 102L, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        UpdateRequests(102).Should().Be(0);
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenTheCommentIsOnAnotherIssue_ShouldRefuse()
    {
        StubComment(103, 200, PipelineLogin);
        StubViewer(PipelineLogin);
        StubUpdate(103);

        await using var provider = CreateProvider();
        var act = () => provider.UpdateCommentAsync("42", 103L, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is not on issue #42*");
        UpdateRequests(103).Should().Be(0);
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenTheCommentDoesNotExist_ShouldRefuse()
    {
        StubError(CommentPath(104), 404, new { message = "Not Found" });

        await using var provider = CreateProvider();
        var act = () => provider.UpdateCommentAsync("42", 104L, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*was not found*");
        UpdateRequests(104).Should().Be(0);
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenTheTokensAccountCannotBeRead_ShouldFailClosed()
    {
        StubComment(105, 42, PipelineLogin);
        StubPost("/graphql", new { errors = new[] { new { message = "Resource not accessible by integration" } } });
        StubUpdate(105);

        await using var provider = CreateProvider();
        var act = () => provider.UpdateCommentAsync("42", 105L, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*account*could not be read*");
        UpdateRequests(105).Should().Be(0);
    }

    [Fact]
    public async Task UpdateCommentAsync_LoginsDifferOnlyInCase_ShouldUpdate()
    {
        StubComment(106, 42, "Pipeline-App[bot]");
        StubViewer(PipelineLogin);
        StubUpdate(106);

        await using var provider = CreateProvider();
        await provider.UpdateCommentAsync("42", 106L, "new", CancellationToken.None);

        UpdateRequests(106).Should().Be(1);
    }

    [Fact]
    public async Task UpdateCommentAsync_CommentIdAboveIntMaxValue_ShouldReachTheApiUnchanged()
    {
        // GitHub comment IDs are 64-bit and routinely exceed int.MaxValue (a real decomposition-plan comment ID).
        const long largeCommentId = 5_792_979_385L;
        StubComment(largeCommentId, 42, PipelineLogin);
        StubViewer(PipelineLogin);
        StubUpdate(largeCommentId);

        await using var provider = CreateProvider();
        await provider.UpdateCommentAsync("42", largeCommentId, "new", CancellationToken.None);

        UpdateRequests(largeCommentId).Should().Be(1);
    }

    [Fact]
    public async Task UpdateCommentAsync_TwiceOnOneProvider_ShouldReadTheAccountOnce()
    {
        StubComment(107, 42, PipelineLogin);
        StubComment(108, 42, PipelineLogin);
        StubViewer(PipelineLogin);
        StubUpdate(107);
        StubUpdate(108);

        await using var provider = CreateProvider();
        await provider.UpdateCommentAsync("42", 107L, "new", CancellationToken.None);
        await provider.UpdateCommentAsync("42", 108L, "new", CancellationToken.None);

        Server.LogEntries.Count(e => e.RequestMessage.Path == "/graphql").Should().Be(1);
    }
}
