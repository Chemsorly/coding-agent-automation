using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Shared;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Spec 056 / issue #4710: the Claude subscription usage badge in the credentials card.</summary>
public class CredentialUsageBadgeTests : BunitContext
{
    private static readonly DateTimeOffset Seen = new(2026, 11, 19, 18, 33, 0, TimeSpan.Zero);

    private static UiCredentialUsage Window(
        string window, string label, double utilization, DateTimeOffset? resetsAt, DateTimeOffset seenAt, int threshold) =>
        new(window, label, utilization, resetsAt, seenAt, threshold);

    private IRenderedComponent<CredentialUsageBadge> RenderBadge(IReadOnlyList<UiCredentialUsage>? usage) =>
        Render<CredentialUsageBadge>(p => p.Add(c => c.Usage, usage));

    [Fact]
    public void NoUsage_ShowsDash()
    {
        foreach (var usage in new IReadOnlyList<UiCredentialUsage>?[] { null, [] })
        {
            var cut = RenderBadge(usage);

            var badge = cut.Find("[data-testid=credential-usage-badge]");
            badge.TextContent.Should().Be("—");
            badge.GetAttribute("title").Should().Be("No usage reported");
            badge.ClassList.Should().Contain("monitoring-muted");
        }

        CredentialUsageBadge.LeadingWindow(null).Should().BeNull();
        CredentialUsageBadge.LeadingWindow([]).Should().BeNull();
    }

    [Fact]
    public void LeadingWindow_IsTheOneClosestToItsThreshold()
    {
        var fiveHour = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.60, null, Seen, 75);
        var sevenDay = Window(CredentialUsageWindows.SevenDay, "7-day window", 0.70, null, Seen, 90);

        var cut = RenderBadge([fiveHour, sevenDay]);
        cut.Find(".credential-usage-pill").TextContent.Should().Contain("5h").And.Contain("60 %");
        CredentialUsageBadge.LeadingWindow([fiveHour, sevenDay]).Should().Be(fiveHour);

        // A later-listed window with a higher score leads.
        var lowFiveHour = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.20, null, Seen, 75);
        cut = RenderBadge([lowFiveHour, sevenDay]);
        cut.Find(".credential-usage-pill").TextContent.Should().Contain("7d").And.Contain("70 %");
        CredentialUsageBadge.LeadingWindow([lowFiveHour, sevenDay]).Should().Be(sevenDay);

        // A tie keeps the first window.
        var tiedFiveHour = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.75, null, Seen, 75);
        var tiedSevenDay = Window(CredentialUsageWindows.SevenDay, "7-day window", 0.90, null, Seen, 90);
        CredentialUsageBadge.LeadingWindow([tiedFiveHour, tiedSevenDay]).Should().Be(tiedFiveHour);

        // A threshold-off window is scored against 100 and can lead, without a state class.
        var offFiveHour = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.10, null, Seen, 0);
        var lowSevenDay = Window(CredentialUsageWindows.SevenDay, "7-day window", 0.05, null, Seen, 90);
        CredentialUsageBadge.LeadingWindow([offFiveHour, lowSevenDay]).Should().Be(offFiveHour);
        CredentialUsageBadge.Level(offFiveHour).Should().Be("");
        cut = RenderBadge([offFiveHour, lowSevenDay]);
        var pill = cut.Find(".credential-usage-pill");
        pill.TextContent.Should().Contain("5h").And.Contain("10 %");
        pill.ClassList.Should().NotContain("is-near").And.NotContain("is-over");
    }

    [Fact]
    public void NearAndOverThreshold_SetTheStateClass()
    {
        var near = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.68, null, Seen, 75);
        var over = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.80, null, Seen, 75);
        var none = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.30, null, Seen, 75);

        RenderBadge([near]).Find(".credential-usage-pill").ClassList.Should().Contain("is-near").And.NotContain("is-over");
        RenderBadge([over]).Find(".credential-usage-pill").ClassList.Should().Contain("is-over").And.NotContain("is-near");
        RenderBadge([none]).Find(".credential-usage-pill").ClassList.Should().NotContain("is-near").And.NotContain("is-over");

        CredentialUsageBadge.Level(near).Should().Be("near");
        CredentialUsageBadge.Level(over).Should().Be("over");
        CredentialUsageBadge.Level(none).Should().Be("");
        CredentialUsageBadge.Level(null).Should().Be("");
        CredentialUsageBadge.Level(Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.80, null, Seen, 0)).Should().Be("");

        // Boundaries use >=: exactly at the threshold is over, exactly threshold-10 is near, just below is neither.
        var exactOver = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.75, null, Seen, 75);
        var exactNear = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.65, null, Seen, 75);
        var justBelowNear = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.649, null, Seen, 75);
        CredentialUsageBadge.Level(exactOver).Should().Be("over");
        CredentialUsageBadge.Level(exactNear).Should().Be("near");
        CredentialUsageBadge.Level(justBelowNear).Should().Be("");
        RenderBadge([exactOver]).Find(".credential-usage-pill").ClassList.Should().Contain("is-over");
        RenderBadge([exactNear]).Find(".credential-usage-pill").ClassList.Should().Contain("is-near");
        RenderBadge([justBelowNear]).Find(".credential-usage-pill").ClassList.Should().NotContain("is-near").And.NotContain("is-over");

        // Raw value is compared, not the rounded percent text: 74.5 % is near even though it displays as 75 %.
        var rawNearRoundedOver = Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.745, null, Seen, 75);
        CredentialUsageBadge.Level(rawNearRoundedOver).Should().Be("near");
        var rawPill = RenderBadge([rawNearRoundedOver]).Find(".credential-usage-pill");
        rawPill.TextContent.Should().Contain("75 %");
        rawPill.ClassList.Should().Contain("is-near").And.NotContain("is-over");
    }

    [Fact]
    public void Panel_ShowsEveryWindowAndTheNewestUpdateTime()
    {
        var older = new DateTimeOffset(2026, 11, 19, 18, 33, 0, TimeSpan.Zero);
        var newer = new DateTimeOffset(2026, 11, 19, 19, 5, 0, TimeSpan.Zero);
        var reset = new DateTimeOffset(2026, 11, 19, 20, 20, 0, TimeSpan.Zero);
        var windows = new[]
        {
            Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.42, reset, newer, 75),
            Window(CredentialUsageWindows.SevenDay, "7-day window", 0.17, null, older, 0),
        };
        var expected = new[]
        {
            "5-hour window 42 % · threshold 75 % · resets 2026-11-19 20:20 UTC",
            "7-day window 17 % · threshold off",
            "Updated 2026-11-19 19:05 UTC",
        };

        var cut = RenderBadge(windows);

        cut.Find(".credential-usage-panel").QuerySelectorAll("div").Select(d => d.TextContent.Trim())
            .Should().Equal(expected);
        cut.Find("summary").GetAttribute("title").Should().Be(string.Join("\n", expected));

        RenderBadge([Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.42, null, older, 75)])
            .Find(".credential-usage-fill").GetAttribute("style").Should().Contain("width: 42%");
        RenderBadge([Window(CredentialUsageWindows.FiveHour, "5-hour window", 1.2, null, older, 75)])
            .Find(".credential-usage-fill").GetAttribute("style").Should().Contain("width: 100%");
    }

    [Fact]
    public void ShortLabel_ReadsPerModelWindows()
    {
        CredentialUsageBadge.ShortLabel(CredentialUsageWindows.FiveHour).Should().Be("5h");
        CredentialUsageBadge.ShortLabel(CredentialUsageWindows.SevenDay).Should().Be("7d");
        CredentialUsageBadge.ShortLabel("seven_day_opus").Should().Be("7d opus");
        CredentialUsageBadge.ShortLabel("overage").Should().Be("overage");
        Action shortLabelNull = () => CredentialUsageBadge.ShortLabel(null!);
        shortLabelNull.Should().Throw<ArgumentNullException>();
    }
}
