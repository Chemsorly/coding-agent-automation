using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Services;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>Spec 059 req 7.3: the "last delivery" text of a destination.</summary>
public class NotificationDeliveryTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static UiDeliveryStatus Status(
        string outcome,
        TimeSpan? age = null,
        int? statusCode = null,
        string? error = null) =>
        new(null, "ops", Now - (age ?? TimeSpan.FromMinutes(12)), outcome, statusCode, error, null);

    [Fact]
    public void NeverSent() =>
        NotificationDeliveryText.Format(null, Now).Should().Be("Never sent");

    [Fact]
    public void Delivered_Minutes() =>
        NotificationDeliveryText.Format(Status(NotificationOutcomes.Delivered, TimeSpan.FromMinutes(12)), Now).Should()
            .Be("Delivered 12 min ago");

    [Fact]
    public void Delivered_IgnoresStatusCodeAndError()
    {
        var status = Status(NotificationOutcomes.Delivered, TimeSpan.FromMinutes(12), 404, "webhook deleted");

        NotificationDeliveryText.Format(status, Now).Should().Be("Delivered 12 min ago");
    }

    [Fact]
    public void Failed_WithStatusCodeAndError() =>
        NotificationDeliveryText.Format(
            Status(NotificationOutcomes.Failed, TimeSpan.FromHours(2), 404, "webhook deleted"), Now).Should()
            .Be("Failed 2 h ago: 404 (webhook deleted)");

    [Fact]
    public void Failed_WithErrorOnly() =>
        NotificationDeliveryText.Format(
            Status(NotificationOutcomes.Failed, TimeSpan.FromMinutes(5), error: "timeout"), Now).Should()
            .Be("Failed 5 min ago: (timeout)");

    [Fact]
    public void Failed_WithoutStatusCodeOrError() =>
        NotificationDeliveryText.Format(Status(NotificationOutcomes.Failed, TimeSpan.FromMinutes(5)), Now).Should()
            .Be("Failed 5 min ago");

    [Fact]
    public void RateLimited_Label() =>
        NotificationDeliveryText.Format(
            Status(NotificationOutcomes.RateLimited, TimeSpan.FromMinutes(5), 429, "rate limited"), Now).Should()
            .Be("Rate limited 5 min ago: 429 (rate limited)");

    [Fact]
    public void UnknownOutcome_IsShownAsIs() =>
        NotificationDeliveryText.Format(Status("mystery", TimeSpan.FromMinutes(2)), Now).Should()
            .Be("mystery 2 min ago");

    [Theory]
    [InlineData(0, "just now")]
    [InlineData(59, "just now")]
    [InlineData(60, "1 min ago")]
    [InlineData(59 * 60, "59 min ago")]
    [InlineData(60 * 60, "1 h ago")]
    [InlineData(23 * 3600 + 59 * 60, "23 h ago")]
    [InlineData(24 * 3600, "1 d ago")]
    [InlineData(3 * 24 * 3600 + 5 * 3600, "3 d ago")]
    public void AgeThresholds_UseWholeFlooredUnits(int seconds, string expected) =>
        NotificationDeliveryText.Format(
            Status(NotificationOutcomes.Failed, TimeSpan.FromSeconds(seconds)), Now).Should()
            .Be($"Failed {expected}");

    [Fact]
    public void NegativeClockSkew_IsJustNow() =>
        NotificationDeliveryText.Format(
            Status(NotificationOutcomes.Failed, TimeSpan.FromSeconds(-30)), Now).Should()
            .Be("Failed just now");
}
