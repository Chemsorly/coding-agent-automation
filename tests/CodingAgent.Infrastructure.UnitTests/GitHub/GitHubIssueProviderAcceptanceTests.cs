using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>When <see cref="GitHubIssueProvider.GetAcceptanceAsync"/> says a person accepted an issue, and when it last changed.</summary>
[Collection("GitHubTelemetry")]
public class GitHubIssueProviderAcceptanceTests : WireMockTestBase
{
    private const string T1 = "2027-01-01T10:00:00Z";
    private const string T2 = "2027-01-01T11:00:00Z";
    private const string T3 = "2027-01-01T12:00:00Z";

    private GitHubIssueProvider CreateProvider() =>
        new(new GitHubConnectionInfo(Server.Url!, "test-owner", "test-repo"), "fake-token");

    private static object Labeled(string at, string label, string login = "maintainer", string type = "User") =>
        new { __typename = "LabeledEvent", createdAt = at, actor = new { __typename = type, login }, label = new { name = label } };

    private static object Renamed(string at) => new { __typename = "RenamedTitleEvent", createdAt = at };

    private void Stub(string? lastEditedAt, params object[] events) => StubPost("/graphql", JsonSerializer.SerializeToElement(new // an element keeps the names as GraphQL writes them
    {
        data = new { repository = new { issue = new { lastEditedAt, author = new { login = "guest" }, timelineItems = new { nodes = events } } } }
    }));

    [Fact]
    public async Task ShouldReturnTheLastLabelAPersonSet_AndTheLastEdit()
    {
        Stub(T2, Labeled(T1, "agent:next"), Labeled(T3, "Agent:Next"), Renamed(T1));
        await using var provider = CreateProvider();

        var acceptance = await provider.GetAcceptanceAsync("42", CancellationToken.None);

        acceptance!.AcceptedAt.Should().Be(DateTimeOffset.Parse(T3));
        acceptance.ChangedAt.Should().Be(DateTimeOffset.Parse(T2));
    }

    [Fact]
    public async Task WhenTheTitleChangedLast_ShouldReturnThatAsTheLastEdit()
    {
        Stub(T1, Labeled(T2, "agent:next"), Renamed(T3));
        await using var provider = CreateProvider();

        (await provider.GetAcceptanceAsync("42", CancellationToken.None))!.ChangedAt.Should().Be(DateTimeOffset.Parse(T3));
    }

    [Theory]
    [InlineData("agent:next", "pipeline-app", "Bot")] // the pipeline re-queues issues itself
    [InlineData("agent:next", "Guest", "User")] // an issue form sets its labels in the author's name
    [InlineData("bug", "maintainer", "User")]
    [InlineData("agent:state:done", "maintainer", "User")]
    public async Task ShouldNotCountALabelThatIsNoApprovalByAPerson(string label, string login, string type)
    {
        Stub(null, Labeled(T1, label, login, type));
        await using var provider = CreateProvider();

        (await provider.GetAcceptanceAsync("42", CancellationToken.None))!.AcceptedAt.Should().BeNull();
    }

    [Fact]
    public async Task WhenTheAnswerDoesNotHoldTheIssue_ShouldThrow()
    {
        StubPost("/graphql", new { data = new { repository = new { issue = (object?)null } } });
        await using var provider = CreateProvider();

        var act = () => provider.GetAcceptanceAsync("42", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not be read*");
    }

    [Theory]
    [InlineData("https://github.com/test-owner/other-repo/issues/9", "\"repo\":\"other-repo\",\"number\":9")]
    [InlineData("https://github.com/Test-Owner/test-repo/issues/42", "\"repo\":\"test-repo\",\"number\":42")]
    public async Task ByUrl_ShouldAskForTheIssueInItsOwnRepository(string url, string variables)
    {
        Stub(null, Labeled(T1, "agent:next"));
        await using var provider = CreateProvider();

        (await provider.GetAcceptanceByUrlAsync(url, CancellationToken.None))!.AcceptedAt.Should().Be(DateTimeOffset.Parse(T1));
        Server.LogEntries.Single().RequestMessage!.Body.Should().Contain(variables);
    }

    [Theory]
    [InlineData("https://github.com/somebody-else/test-repo/issues/42")]
    [InlineData("https://github.com/test-owner/test-repo/pull/42")]
    [InlineData("not a url")]
    public async Task ByUrl_WhenItIsNoIssueOfTheSameOwner_ShouldNotKnow_AndAskNothing(string url)
    {
        await using var provider = CreateProvider();

        (await provider.GetAcceptanceByUrlAsync(url, CancellationToken.None)).Should().BeNull();
        Server.LogEntries.Should().BeEmpty();
    }
}
