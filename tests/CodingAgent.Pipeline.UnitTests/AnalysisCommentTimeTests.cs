using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Unit tests for <see cref="AnalysisCommentTime"/> utility.
/// </summary>
public class AnalysisCommentTimeTests
{
    private static IssueComment MakeComment(string body, DateTime createdAt) => new()
    {
        Id = "c1",
        Body = body,
        Author = "bot",
        CreatedAt = createdAt,
        IsVerified = true
    };

    [Fact]
    public void Of_NoMarker_ReturnsCreatedAt()
    {
        var createdAt = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var comment = MakeComment($"{CommentMarkers.AnalysisHeader}\nsome analysis", createdAt);
        var utcNow = new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(createdAt);
    }

    [Fact]
    public void Of_MarkerAfterCreatedAt_ReturnsMarkerTime()
    {
        var createdAt = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var markerTime = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var comment = MakeComment(
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(markerTime)}",
            createdAt);
        var utcNow = new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(markerTime);
    }

    [Fact]
    public void Of_MarkerBeforeCreatedAt_ReturnsCreatedAt()
    {
        var createdAt = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var markerTime = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var comment = MakeComment(
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(markerTime)}",
            createdAt);
        var utcNow = new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(createdAt);
    }

    [Fact]
    public void Of_MarkerInTheFuture_ReturnsCreatedAt()
    {
        var createdAt = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var utcNow = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var markerTime = utcNow.AddHours(1);
        var comment = MakeComment(
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(markerTime)}",
            createdAt);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(createdAt);
    }

    [Fact]
    public void Of_TwoMarkers_UsesTheLast()
    {
        var createdAt = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var firstMarker = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var lastMarker = new DateTime(2026, 12, 17, 10, 30, 0, DateTimeKind.Utc);
        var comment = MakeComment(
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(firstMarker)}\ntext\n{AnalysisCommentTime.Marker(lastMarker)}",
            createdAt);
        var utcNow = new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(lastMarker);
    }

    [Fact]
    public void Of_MarkerWithinFiveMinuteGrace_ReturnsMarkerTime()
    {
        var createdAt = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var utcNow = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var markerTime = utcNow.AddMinutes(4);
        var comment = MakeComment(
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(markerTime)}",
            createdAt);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(markerTime);
    }

    [Fact]
    public void Of_MalformedMarker_ReturnsCreatedAt()
    {
        var createdAt = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var comment = MakeComment(
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n<!-- agent:analysis-at:2026-13-45T99:99:99Z -->",
            createdAt);
        var utcNow = new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc);

        var result = AnalysisCommentTime.Of(comment, utcNow);

        result.Should().Be(createdAt);
    }
}
