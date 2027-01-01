using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>What is left of an issue that a run reads for context when somebody outside the repository wrote it.</summary>
public sealed class OutsideTextTests
{
    private const string Url = "https://github.com/acme/shop/issues/7";
    private static readonly DateTimeOffset Approved = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Serilog.ILogger Log = Serilog.Core.Logger.None;

    private readonly Mock<IIssueProvider> _tracker = new();

    private void TrackerAnswers(IssueAcceptance? acceptance) =>
        _tracker.Setup(t => t.GetAcceptanceByUrlAsync(Url, It.IsAny<CancellationToken>())).ReturnsAsync(acceptance);

    private static IssueDetail Issue(bool verified, params string[] labels) => new()
    {
        Identifier = "7", Title = "Title", Description = "Body", Labels = labels, Url = Url, IsAuthorVerified = verified
    };

    private Task<IssueDetail> FilterAsync(IssueDetail issue) => OutsideText.FilterAsync(_tracker.Object, issue, Log, CancellationToken.None);

    private void VerifyRequests(Times times) =>
        _tracker.Verify(t => t.GetAcceptanceByUrlAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task Issue_ByAnAuthorOnTheRepository_ShouldStayAsItIs_WithoutARequest()
    {
        var issue = Issue(verified: true);

        (await FilterAsync(issue)).Should().BeSameAs(issue);
        VerifyRequests(Times.Never());
    }

    [Fact]
    public async Task Issue_ThatNobodyPutALabelOn_ShouldLoseItsText_WithoutARequest()
    {
        var left = await FilterAsync(Issue(verified: false, "bug"));

        left.Title.Should().Be(OutsideText.TitleLeftOut);
        left.Description.Should().Be(OutsideText.LeftOut);
        left.Identifier.Should().Be("7");
        left.Labels.Should().Equal("bug");
        left.Url.Should().Be(Url);
        left.IsAuthorVerified.Should().BeFalse();
        VerifyRequests(Times.Never());
    }

    [Theory]
    [InlineData(-1, true)] // edited before the approval
    [InlineData(1, false)] // edited after it
    public async Task Issue_ThatAPersonApproved_ShouldKeepItsText_UnlessItWasEditedSince(int editedMinutesAfter, bool kept)
    {
        TrackerAnswers(new IssueAcceptance(Approved, Approved.AddMinutes(editedMinutesAfter)));

        (await FilterAsync(Issue(verified: false, AgentLabels.Done))).Description.Should().Be(kept ? "Body" : OutsideText.LeftOut);
    }

    [Fact]
    public async Task Issue_WhenThePlatformCannotTell_ShouldLoseItsText()
    {
        TrackerAnswers(null);

        (await FilterAsync(Issue(verified: false, AgentLabels.Done))).Description.Should().Be(OutsideText.LeftOut);
    }

    [Fact]
    public async Task Issue_WhenTheApprovalCannotBeRead_ShouldLoseItsText_AndNotFail()
    {
        _tracker.Setup(t => t.GetAcceptanceByUrlAsync(Url, It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));

        (await FilterAsync(Issue(verified: false, AgentLabels.Done))).Title.Should().Be(OutsideText.TitleLeftOut);
    }

    [Fact]
    public async Task Listing_ShouldKeepItsPagingAndState_AndLoseOnlyOutsideTexts()
    {
        var closedAt = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var page = new PagedResult<IssueSummary>
        {
            Page = 2, PageSize = 30, HasMore = true,
            Items =
            [
                new IssueSummary { Identifier = "1", Title = "ours", Description = "ours", Labels = [], IsAuthorVerified = true },
                new IssueSummary { Identifier = "2", Title = "theirs", Description = "theirs", Labels = [], Url = Url, ClosedAt = closedAt, CloseReason = "completed" },
            ]
        };

        var left = await OutsideText.FilterAsync(_tracker.Object, page, Log, CancellationToken.None);

        (left.Page, left.PageSize, left.HasMore).Should().Be((2, 30, true));
        left.Items.Select(i => i.Title).Should().Equal("ours", OutsideText.TitleLeftOut);
        left.Items[1].Should().BeEquivalentTo(new { Identifier = "2", Description = OutsideText.LeftOut, ClosedAt = closedAt, CloseReason = "completed" });
    }

    [Fact]
    public async Task Epic_ShouldLoseTheTextsOfOutsidePartsAndItsOwnOutsideTitle()
    {
        var epic = new EpicScope
        {
            Identifier = "7", Title = "theirs", Url = Url,
            Parts =
            [
                new EpicPart { Identifier = "8", Title = "ours", Description = "ours", IsAuthorVerified = true },
                new EpicPart { Identifier = "9", Title = "theirs", Description = "theirs", Url = Url, IsClosed = true },
            ]
        };

        var left = await OutsideText.FilterAsync(_tracker.Object, epic, Log, CancellationToken.None);

        left.Title.Should().Be(OutsideText.TitleLeftOut);
        left.Parts[0].Should().Be(epic.Parts[0]);
        left.Parts[1].Should().Be(epic.Parts[1] with { Title = OutsideText.TitleLeftOut, Description = OutsideText.LeftOut });
    }
}
