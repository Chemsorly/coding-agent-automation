using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

public sealed class IssueAcceptanceTests
{
    private static readonly DateTimeOffset Noon = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, true)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void Refusal_ShouldAcceptOnlyAnIssueLastEditedBeforeTheApproval(int? editedMinutesAfter, bool accepted)
    {
        var acceptance = new IssueAcceptance(Noon, editedMinutesAfter is { } m ? Noon.AddMinutes(m) : null);

        (acceptance.Refusal() is null).Should().Be(accepted);
    }

    [Fact]
    public void Refusal_WhenNobodyApprovedTheIssue_ShouldRefuse() =>
        new IssueAcceptance(null, null).Refusal().Should().Contain("no person has approved");

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public void Refusal_WhenAPersonQueuedTheWorkInTheApp_ShouldCountThatAsApproval(int editedMinutesAfter, bool accepted)
    {
        var acceptance = new IssueAcceptance(null, Noon.AddMinutes(editedMinutesAfter));

        (acceptance.Refusal(Noon.AddMinutes(2)) is null).Should().Be(accepted);
    }

    [Theory]
    [InlineData(-5, null, true)]
    [InlineData(-5, -1, true)]
    [InlineData(-5, 1, false)]
    [InlineData(1, null, false)]
    public void Covers_ShouldHoldOnlyForACommentUnchangedSinceTheApproval(int created, int? edited, bool covered)
    {
        var comment = new IssueComment
        {
            Id = "1",
            Author = "guest",
            Body = "x",
            CreatedAt = Noon.AddMinutes(created).UtcDateTime,
            UpdatedAt = edited is { } m ? Noon.AddMinutes(m).UtcDateTime : null,
        };

        new IssueAcceptance(Noon, null).Covers(comment).Should().Be(covered);
        new IssueAcceptance(null, null).Covers(comment).Should().BeFalse();
    }
}
