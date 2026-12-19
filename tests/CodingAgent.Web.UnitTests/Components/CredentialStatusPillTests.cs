using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Layout;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Issue #4713: the top-bar credential status pill and its dropdown list.</summary>
public class CredentialStatusPillTests : BunitContext
{
    private static readonly DateTimeOffset Seen = new(2026, 11, 19, 18, 33, 0, TimeSpan.Zero);

    public CredentialStatusPillTests() => Services.AddTestAccess();

    private static UiCredentialUsage Window(string window, string label, double utilization, int threshold) =>
        new(window, label, utilization, null, Seen, threshold);

    private static UiAgentCredential Credential(
        string credential, string displayName, bool routed = true, bool paused = false,
        string? pauseText = null, IReadOnlyList<UiCredentialUsage>? usage = null) =>
        new(
            credential,
            displayName,
            paused,
            paused ? CredentialPauseReasons.Manual : null,
            paused ? CredentialPauseSources.Manual : null,
            paused ? new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero) : null,
            null,
            paused ? "paused detail" : null,
            paused ? "tester" : null,
            paused ? pauseText ?? $"{displayName} paused" : null,
            paused ? 1 : 0,
            [displayName],
            usage,
            routed);

    private IRenderedComponent<CredentialStatusPill> RenderPill(IReadOnlyList<UiAgentCredential>? credentials) =>
        Render<CredentialStatusPill>(p => p.Add(c => c.Credentials, credentials));

    [Fact]
    public void NoRoutedCredential_RendersNothing()
    {
        foreach (var credentials in new IReadOnlyList<UiAgentCredential>?[]
                 {
                     null,
                     [],
                     [Credential(AgentCredentials.Kiro, "Kiro", routed: false)],
                 })
        {
            var cut = RenderPill(credentials);

            cut.FindAll("[data-testid=topbar-credential-pill]").Should().BeEmpty();
        }
    }

    [Fact]
    public void PausedCredential_LeadsTheText()
    {
        var subscription = Credential(
            AgentCredentials.ClaudeSubscription, "Claude subscription",
            usage: [Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.30, 75)]);
        var pausedKiro = Credential(
            AgentCredentials.Kiro, "Kiro", paused: true, pauseText: "Kiro paused — quota used up");

        var cut = RenderPill([subscription, pausedKiro]);

        var summary = cut.Find(".credential-pill-summary");
        summary.TextContent.Trim().Should().Be("Kiro paused");
        summary.ClassList.Should().Contain("is-paused");
        cut.FindAll(".credential-dot").Should().HaveCount(2);
        cut.FindAll(".credential-dot.is-paused").Should().ContainSingle();

        var pausedRow = cut.FindAll(".credential-pill-row").Single(r => r.TextContent.Contains("Kiro"));
        pausedRow.TextContent.Should().Contain("Kiro paused — quota used up").And.Contain("Paused");
    }

    [Fact]
    public void NearThreshold_ShowsTheWindow()
    {
        var near = Credential(
            AgentCredentials.ClaudeSubscription, "Claude subscription",
            usage: [Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.68, 75)]);
        var cut = RenderPill([near]);

        var summary = cut.Find(".credential-pill-summary");
        summary.TextContent.Should().Contain("5h").And.Contain("68 %");
        summary.ClassList.Should().Contain("is-near").And.NotContain("is-paused");
        cut.Find(".credential-dot").ClassList.Should().Contain("is-near");
        cut.FindAll("[data-testid=credential-usage-badge]").Should().ContainSingle();

        var below = RenderPill([Credential(
            AgentCredentials.ClaudeSubscription, "Claude subscription",
            usage: [Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.30, 75)])]);
        var belowSummary = below.Find(".credential-pill-summary");
        belowSummary.TextContent.Should().Contain("30 %");
        belowSummary.ClassList.Should().NotContain("is-near").And.NotContain("is-paused");
        below.Find(".credential-dot").ClassList.Should().Contain("is-ok");

        var over = RenderPill([Credential(
            AgentCredentials.ClaudeSubscription, "Claude subscription",
            usage: [Window(CredentialUsageWindows.FiveHour, "5-hour window", 0.80, 75)])]);
        var overSummary = over.Find(".credential-pill-summary");
        overSummary.TextContent.Should().Contain("80 %");
        overSummary.ClassList.Should().Contain("is-near").And.NotContain("is-paused");
        over.Find(".credential-dot").ClassList.Should().Contain("is-near").And.NotContain("is-paused");
    }

    [Fact]
    public void UnroutedCredential_IsLeftOut()
    {
        var pausedUnrouted = Credential(
            AgentCredentials.Opencode, "OpenCode", routed: false, paused: true, pauseText: "OpenCode paused");
        var routed = Credential(AgentCredentials.Kiro, "Kiro", routed: true);

        var cut = RenderPill([pausedUnrouted, routed]);

        cut.FindAll(".credential-dot").Should().ContainSingle();
        cut.Find(".credential-dot").ClassList.Should().Contain("is-ok");
        cut.FindAll(".credential-pill-row").Should().ContainSingle();
        var summary = cut.Find(".credential-pill-summary");
        summary.TextContent.Trim().Should().Be("Agents available");
        summary.ClassList.Should().NotContain("is-paused").And.NotContain("is-near");
        var panel = cut.Find(".credential-pill-panel");
        panel.TextContent.Should().Contain("Kiro").And.Contain("usage not reported").And.Contain("Available");
        panel.TextContent.Should().NotContain("OpenCode").And.NotContain("Paused");
    }

    [Fact]
    public void Panel_LinkDependsOnRole()
    {
        var credentials = new[] { Credential(AgentCredentials.Kiro, "Kiro") };

        using var admin = new BunitContext();
        admin.Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var adminCut = admin.Render<CredentialStatusPill>(p => p.Add(c => c.Credentials, credentials));
        var adminLink = adminCut.Find(".credential-pill-panel a");
        adminLink.GetAttribute("href").Should().Be("settings?section=agent-credentials");
        adminLink.TextContent.Should().Be("Open credentials");

        using var reader = new BunitContext();
        reader.Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        var readerCut = reader.Render<CredentialStatusPill>(p => p.Add(c => c.Credentials, credentials));
        var readerLink = readerCut.Find(".credential-pill-panel a");
        readerLink.GetAttribute("href").Should().Be("fleet");
        readerLink.TextContent.Should().Be("Open Fleet");
    }
}
