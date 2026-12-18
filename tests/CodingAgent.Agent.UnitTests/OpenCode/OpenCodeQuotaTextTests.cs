using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// The reset time parser of OpenCode quota texts: an ISO-8601 time after "resets at", returned as UTC only when it is
/// after <c>now</c>.
/// </summary>
public class OpenCodeQuotaTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 23, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ResetsAt_IsoTimeWithZ_ReturnsUtc()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt("Your limit resets at 2026-12-17T10:06:25.242Z.", Now);

        resetsAt.Should().Be(new DateTimeOffset(2026, 12, 17, 10, 6, 25, 242, TimeSpan.Zero));
        resetsAt!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ResetsAt_IsoTimeWithOffset_ConvertsToUtc()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt("resets at 2026-12-17T11:06:25+01:00", Now);

        resetsAt.Should().Be(new DateTimeOffset(2026, 12, 17, 10, 6, 25, TimeSpan.Zero));
        resetsAt!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void ResetsAt_NoTime_ReturnsNull()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt("Quota exceeded. Check your plan and billing details.", Now);

        resetsAt.Should().BeNull();
    }

    [Fact]
    public void ResetsAt_Null_ReturnsNull()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt(null, Now);

        resetsAt.Should().BeNull();
    }

    [Fact]
    public void ResetsAt_TimeNotAfterNow_ReturnsNull()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt("resets at 2026-12-16T23:00:00Z", Now);

        resetsAt.Should().BeNull();
    }

    [Fact]
    public void ResetsAt_CaseInsensitiveMarker_ReturnsUtc()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt("Your limit RESETS AT 2026-12-17T10:06:25Z.", Now);

        resetsAt.Should().Be(new DateTimeOffset(2026, 12, 17, 10, 6, 25, TimeSpan.Zero));
    }

    [Fact]
    public void ResetsAt_UnparsableTime_ReturnsNull()
    {
        var resetsAt = OpenCodeQuotaText.ResetsAt("resets at 2026-99-99T99:99:99Z", Now);

        resetsAt.Should().BeNull();
    }
}
