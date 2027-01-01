using AwesomeAssertions;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Web.UnitTests;

/// <summary>What a run reads of an issue that people outside the repository wrote on, when it may read only what a person accepted.</summary>
public class IssueContextAcceptanceTests
{
    private static readonly DateTimeOffset Accepted = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IIssueProvider> _tracker = new();

    private DispatchInfrastructure Create(bool authorVerified, IssueAcceptance? acceptance, params IssueComment[] comments)
    {
        _tracker.Setup(t => t.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { Identifier = "42", Title = "T", Description = "D", Labels = [], IsAuthorVerified = authorVerified });
        _tracker.Setup(t => t.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>())).ReturnsAsync(comments);
        _tracker.Setup(t => t.GetAcceptanceAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>())).ReturnsAsync(acceptance);

        var configs = new Mock<IConfigurationStore>();
        configs.Setup(c => c.GetProviderConfigByIdAsync("tracker", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderConfig { Id = "tracker", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Tracker" });
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(_tracker.Object);
        return new DispatchInfrastructure(
            Mock.Of<ITokenVendingService>(), factory.Object, Mock.Of<ILabelService>(),
            new DispatchResolutionService(new QualityGateResolver(), new ReviewerResolver(), configs.Object));
    }

    private static IssueComment Comment(string id, bool verified, int minutesAfter) => new()
    {
        Id = id, Author = "a", Body = id, CreatedAt = Accepted.AddMinutes(minutesAfter).UtcDateTime, IsVerified = verified
    };

    private static Task<DispatchInfrastructure.IssueContextResult?> ReadAsync(
        DispatchInfrastructure infra, bool onlyAccepted = true, DateTimeOffset? acceptedAt = null) =>
        infra.BuildIssueContextAsync("42", "tracker", CancellationToken.None, onlyAccepted: onlyAccepted, acceptedAt: acceptedAt);

    [Fact]
    public async Task WhenAnOutsideIssueWasEditedAfterItsApproval_ShouldRefuseIt()
    {
        var infra = Create(authorVerified: false, new IssueAcceptance(Accepted, Accepted.AddMinutes(1)));

        await FluentRefusal(() => ReadAsync(infra));
    }

    [Fact]
    public async Task WhenAPersonQueuedTheEditedIssueInTheApp_ShouldReadIt()
    {
        var infra = Create(authorVerified: false, new IssueAcceptance(Accepted, Accepted.AddMinutes(1)));

        (await ReadAsync(infra, acceptedAt: Accepted.AddMinutes(2)))!.IssueDetail.Description.Should().Be("D");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldLeaveOutOnlyOutsideCommentsNewerThanTheApproval(bool authorVerified)
    {
        var infra = Create(authorVerified, new IssueAcceptance(Accepted, null),
            Comment("outside-before", false, -1), Comment("outside-after", false, 1), Comment("maintainer-after", true, 2));

        (await ReadAsync(infra))!.IssueComments.Select(c => c.Id).Should().Equal("outside-before", "maintainer-after");
    }

    [Fact]
    public async Task WhenOnlyPeopleOnTheRepositoryWrote_ShouldNotAskForTheApproval()
    {
        var infra = Create(authorVerified: true, new IssueAcceptance(null, null), Comment("1", true, 1));

        (await ReadAsync(infra))!.IssueComments.Should().HaveCount(1);
        _tracker.Verify(t => t.GetAcceptanceAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)] // the platform cannot tell
    [InlineData(false)] // the preparation at queue time, whose text no agent gets
    public async Task WhenThereIsNothingToCheck_ShouldReadEverything(bool onlyAccepted)
    {
        var infra = Create(authorVerified: false, acceptance: null, Comment("1", false, 1));

        (await ReadAsync(infra, onlyAccepted))!.IssueComments.Should().HaveCount(1);
    }

    private static async Task FluentRefusal(Func<Task> act) =>
        await act.Should().ThrowAsync<IssueNotAcceptedException>().WithMessage("*edited after it was approved*");
}
