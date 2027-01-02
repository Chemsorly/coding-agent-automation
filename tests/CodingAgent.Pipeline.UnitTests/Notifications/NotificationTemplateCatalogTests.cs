using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Pipeline.UnitTests.Notifications;

public class NotificationTemplateCatalogTests
{
    [Fact]
    public void Defaults_ContainExactlyTheSevenEvents()
    {
        NotificationTemplateCatalog.Defaults.Keys.Should().Equal(NotificationEventKinds.All.ToArray());
    }

    [Theory]
    [InlineData(
        NotificationEventKinds.RunFailed,
        "Run failed: {{issue.title}}",
        "{{run.type}} for {{issue.id}} in {{project}} ended as {{run.outcome}}.\n{{failure}}")]
    [InlineData(
        NotificationEventKinds.RunNeedsRefinement,
        "Needs refinement: {{issue.title}}",
        "The analysis found {{issue.id}} in {{project}} not ready to implement. The reasons are in a comment on the issue.")]
    [InlineData(
        NotificationEventKinds.RunPrReady,
        "PR ready for review: {{issue.title}}",
        "{{issue.id}} in {{project}} has a pull request ready for review.")]
    [InlineData(
        NotificationEventKinds.PlanReady,
        "Epic waits for you: {{issue.title}}",
        "{{run.type}} for {{issue.id}} in {{project}} is done. Read the newest comment on the epic. To create the sub-issues it proposes, change the label to agent:epic-approved.")]
    [InlineData(
        NotificationEventKinds.TriageNeedsYou,
        "Triage needs you: {{triage.title}}",
        "{{triage.state}} in {{project}}.")]
    [InlineData(
        NotificationEventKinds.CredentialPaused,
        "Credential paused: {{credential}}",
        "Reason: {{reason}} ({{source}}). Paused until: {{until}}.\n{{detail}}")]
    [InlineData(
        NotificationEventKinds.CredentialResumed,
        "Credential available again: {{credential}}",
        "{{credential}} was resumed ({{source}}).")]
    public void Defaults_MatchTheSpecTable(string kind, string title, string body)
    {
        NotificationTemplateCatalog.Defaults[kind].Should().Be(new NotificationTemplate(title, body));
    }

    [Theory]
    [InlineData(NotificationEventKinds.RunFailed)]
    [InlineData(NotificationEventKinds.RunNeedsRefinement)]
    [InlineData(NotificationEventKinds.RunPrReady)]
    [InlineData(NotificationEventKinds.PlanReady)]
    [InlineData(NotificationEventKinds.TriageNeedsYou)]
    [InlineData(NotificationEventKinds.CredentialPaused)]
    [InlineData(NotificationEventKinds.CredentialResumed)]
    public void SampleValues_CoverEveryPlaceholder(string kind)
    {
        NotificationTemplateCatalog.SampleValues(kind).Keys
            .Should().Equal(NotificationTemplateCatalog.PlaceholdersFor(kind).ToArray());
    }

    [Theory]
    [InlineData(NotificationEventKinds.RunFailed)]
    [InlineData(NotificationEventKinds.RunNeedsRefinement)]
    [InlineData(NotificationEventKinds.RunPrReady)]
    [InlineData(NotificationEventKinds.PlanReady)]
    [InlineData(NotificationEventKinds.TriageNeedsYou)]
    [InlineData(NotificationEventKinds.CredentialPaused)]
    [InlineData(NotificationEventKinds.CredentialResumed)]
    public void Defaults_RenderedWithSampleValues_LeaveNoPlaceholder(string kind)
    {
        var rendered = NotificationTemplateRenderer.Render(
            NotificationTemplateCatalog.Defaults[kind],
            NotificationTemplateCatalog.SampleValues(kind));

        rendered.Title.Should().NotContain("{{");
        rendered.Body.Should().NotContain("{{");
    }

    [Fact]
    public void PlaceholdersFor_UnknownOrTestKind_IsEmpty()
    {
        NotificationTemplateCatalog.PlaceholdersFor("test").Should().BeEmpty();
        NotificationTemplateCatalog.PlaceholdersFor("run.merged").Should().BeEmpty();
    }

    [Theory]
    [InlineData(NotificationEventKinds.RunFailed, "Run failed")]
    [InlineData(NotificationEventKinds.RunNeedsRefinement, "Needs refinement")]
    [InlineData(NotificationEventKinds.RunPrReady, "PR ready for review")]
    [InlineData(NotificationEventKinds.PlanReady, "Plan ready to approve")]
    [InlineData(NotificationEventKinds.TriageNeedsYou, "Triage needs you")]
    [InlineData(NotificationEventKinds.CredentialPaused, "Credential paused")]
    [InlineData(NotificationEventKinds.CredentialResumed, "Credential available again")]
    [InlineData(NotificationEventKinds.Test, "Test")]
    [InlineData("run.merged", "run.merged")]
    public void DisplayName_ReturnsTheSpecTexts(string kind, string expected)
    {
        NotificationEventKinds.DisplayName(kind).Should().Be(expected);
    }

    [Fact]
    public void EventKeysAndWireValues_MatchTheSpecStrings()
    {
        NotificationEventKinds.RunFailed.Should().Be("run.failed");
        NotificationEventKinds.RunNeedsRefinement.Should().Be("run.needs_refinement");
        NotificationEventKinds.RunPrReady.Should().Be("run.pr_ready");
        NotificationEventKinds.PlanReady.Should().Be("plan.ready");
        NotificationEventKinds.TriageNeedsYou.Should().Be("triage.needs_you");
        NotificationEventKinds.CredentialPaused.Should().Be("credential.paused");
        NotificationEventKinds.CredentialResumed.Should().Be("credential.resumed");
        NotificationEventKinds.Test.Should().Be("test");
        NotificationTargets.Teams.Should().Be("teams");
        NotificationTargets.Discord.Should().Be("discord");
        NotificationTargets.All.Should().Equal("teams", "discord");
        NotificationDestinationRules.MaskedUrl.Should().Be("****");
    }

    [Fact]
    public void SampleValues_MatchTheSpecValues()
    {
        AssertSample(
            NotificationEventKinds.RunFailed,
            new Dictionary<string, string>
            {
                ["event"] = "Run failed",
                ["project"] = "frontend",
                ["time"] = "2026-12-16 13:52 UTC",
                ["issue.title"] = "Add dark mode toggle",
                ["issue.id"] = "acme/frontend#812",
                ["issue.url"] = "https://github.com/acme/frontend/issues/812",
                ["run.type"] = "Implementation",
                ["run.outcome"] = "Draft PR",
                ["run.url"] = "https://caa.example.com/runs/3f2b8c1e-5d4a-4e7b-9c1d-2a6f8e0b4c71",
                ["pr.url"] = "https://github.com/acme/frontend/pull/813",
                ["failure"] = "Quality gates failed after 3 attempts",
                ["agent"] = "Kiro",
                ["model"] = "auto",
            });
        AssertSample(
            NotificationEventKinds.RunNeedsRefinement,
            new Dictionary<string, string>
            {
                ["event"] = "Needs refinement",
                ["project"] = "frontend",
                ["time"] = "2026-12-16 13:52 UTC",
                ["issue.title"] = "Add dark mode toggle",
                ["issue.id"] = "acme/frontend#812",
                ["issue.url"] = "https://github.com/acme/frontend/issues/812",
                ["run.type"] = "Implementation",
                ["run.outcome"] = "Needs refinement",
                ["run.url"] = "https://caa.example.com/runs/3f2b8c1e-5d4a-4e7b-9c1d-2a6f8e0b4c71",
                ["pr.url"] = "",
                ["failure"] = "",
                ["agent"] = "Kiro",
                ["model"] = "auto",
            });
        AssertSample(
            NotificationEventKinds.RunPrReady,
            new Dictionary<string, string>
            {
                ["event"] = "PR ready for review",
                ["project"] = "frontend",
                ["time"] = "2026-12-16 13:52 UTC",
                ["issue.title"] = "Add dark mode toggle",
                ["issue.id"] = "acme/frontend#812",
                ["issue.url"] = "https://github.com/acme/frontend/issues/812",
                ["run.type"] = "Implementation",
                ["run.outcome"] = "PR ready for review",
                ["run.url"] = "https://caa.example.com/runs/3f2b8c1e-5d4a-4e7b-9c1d-2a6f8e0b4c71",
                ["pr.url"] = "https://github.com/acme/frontend/pull/813",
                ["failure"] = "",
                ["agent"] = "Kiro",
                ["model"] = "auto",
            });
        AssertSample(
            NotificationEventKinds.PlanReady,
            new Dictionary<string, string>
            {
                ["event"] = "Plan ready to approve",
                ["project"] = "frontend",
                ["time"] = "2026-12-16 13:52 UTC",
                ["issue.title"] = "Add dark mode toggle",
                ["issue.id"] = "acme/frontend#812",
                ["issue.url"] = "https://github.com/acme/frontend/issues/812",
                ["run.type"] = "Decomposition analysis",
                ["run.outcome"] = "Succeeded",
                ["run.url"] = "https://caa.example.com/runs/3f2b8c1e-5d4a-4e7b-9c1d-2a6f8e0b4c71",
                ["pr.url"] = "",
                ["failure"] = "",
                ["agent"] = "Kiro",
                ["model"] = "auto",
            });
        AssertSample(
            NotificationEventKinds.TriageNeedsYou,
            new Dictionary<string, string>
            {
                ["event"] = "Triage needs you",
                ["project"] = "frontend",
                ["time"] = "2026-12-16 13:52 UTC",
                ["triage.title"] = "Login fails after the 12-15 deploy",
                ["triage.state"] = "RCA to review",
                ["triage.url"] = "https://caa.example.com/triage/7c9e6679-7425-40de-944b-e07fc1f90ae7",
                ["issue.url"] = "https://github.com/acme/frontend/issues/820",
                ["drafts"] = "2",
            });
        AssertSample(
            NotificationEventKinds.CredentialPaused,
            new Dictionary<string, string>
            {
                ["event"] = "Credential paused",
                ["project"] = "",
                ["time"] = "2026-12-16 13:52 UTC",
                ["credential"] = "claude-subscription",
                ["reason"] = "quota used up",
                ["source"] = "auto",
                ["until"] = "2026-12-16 18:00 UTC",
                ["detail"] = "You have reached your usage limit.",
            });
        AssertSample(
            NotificationEventKinds.CredentialResumed,
            new Dictionary<string, string>
            {
                ["event"] = "Credential available again",
                ["project"] = "",
                ["time"] = "2026-12-16 13:52 UTC",
                ["credential"] = "claude-subscription",
                ["reason"] = "",
                ["source"] = "manual",
                ["until"] = "",
                ["detail"] = "",
            });
    }

    [Fact]
    public void SampleValues_UnknownOrTestKind_IsEmpty()
    {
        NotificationTemplateCatalog.SampleValues("test").Should().BeEmpty();
        NotificationTemplateCatalog.SampleValues("run.merged").Should().BeEmpty();
    }

    [Fact]
    public void NullKind_IsRejected()
    {
        Action displayName = () => NotificationEventKinds.DisplayName(null!);
        Action placeholders = () => NotificationTemplateCatalog.PlaceholdersFor(null!);
        Action sampleValues = () => NotificationTemplateCatalog.SampleValues(null!);

        displayName.Should().Throw<ArgumentNullException>();
        placeholders.Should().Throw<ArgumentNullException>();
        sampleValues.Should().Throw<ArgumentNullException>();
    }

    private static void AssertSample(string kind, Dictionary<string, string> expected)
    {
        var actual = NotificationTemplateCatalog.SampleValues(kind);
        actual.Keys.Should().Equal(expected.Keys.ToArray());
        foreach (var (key, value) in expected)
            actual[key].Should().Be(value);
    }
}
