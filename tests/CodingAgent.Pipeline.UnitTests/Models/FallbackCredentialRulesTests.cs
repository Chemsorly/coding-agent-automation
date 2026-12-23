using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Pipeline.UnitTests.Models;

public class FallbackCredentialRulesTests
{
    private static Dictionary<string, string> AuthMode(string value) => new() { [ProviderSettingKeys.AuthMode] = value };

    private static IReadOnlyDictionary<string, string> Tools =>
        AgentRoutingTestData.ToolsByKey(("dotnet,kiro", "kiro"), ("claude,dotnet", "claude"), ("dotnet,opencode", "opencode"));

    private static PipelineJobTemplate Template(AgentRoute? route, bool nullRoutes = false) => new()
    {
        Id = "t",
        Name = "api",
        IssueProviderId = "ip",
        RepoProviderId = "rp",
        AgentRoutes = nullRoutes
            ? null
            : new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Implementation] = route! },
    };

    [Theory]
    [InlineData("commandcode/deepseek/deepseek-v4.1-flash", "opencode:commandcode")]
    [InlineData(" CommandCode/x ", "opencode:commandcode")]
    [InlineData("opencode/deepseek-v4.1-flash-free", "opencode:opencode")]
    public void For_OpenCodeModel_IsItsBackend_Spec061Req2_1(string model, string expected) =>
        AgentCredentials.For("opencode", null, model).Should().Be(expected);

    [Fact]
    public void For_OpenCodeBackendWithWhitespaceBeforeSlash_IsTrimmed_Spec061Req2_1() =>
        AgentCredentials.For("opencode", null, " commandcode /x").Should().Be("opencode:commandcode");

    [Fact]
    public void For_OpenCodeBackendOf64Characters_IsItsBackend_Spec061Req2_1()
    {
        var backend = new string('a', 64);

        AgentCredentials.For("opencode", null, backend + "/x").Should().Be("opencode:" + backend);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData("deepseek")]
    [InlineData("/x")]
    [InlineData("x/")]
    [InlineData("Bad Name/x")]
    [InlineData("auto/x")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/x")]
    public void For_OpenCodeWithoutABackend_IsTheSharedCredential_Spec061Req2_1(string? model) =>
        AgentCredentials.For("opencode", null, model).Should().Be(AgentCredentials.Opencode);

    [Fact]
    public void For_OpenCodeUppercaseAutoBackend_IsTheSharedCredential_Spec061Req2_1() =>
        AgentCredentials.For("opencode", null, "AUTO/x").Should().Be(AgentCredentials.Opencode);

    [Fact]
    public void For_KiroAndClaude_IgnoreTheModel_Spec061Req2_1()
    {
        AgentCredentials.For("kiro", null, "a/b").Should().Be(AgentCredentials.Kiro);
        AgentCredentials.For("claude", AuthMode("apiKey"), "x/y").Should().Be(AgentCredentials.ClaudeApiKey);
        AgentCredentials.For("claude", null, "x/y").Should().Be(AgentCredentials.ClaudeSubscription);
        AgentCredentials.For("codex", null, "a/b").Should().BeNull();
    }

    [Fact]
    public void ForRoute_LightModelOnAnotherBackend_HasTwoCredentials_MainFirst_Spec061Req2_2()
    {
        var profile = AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode");
        var claude = AgentRoutingTestData.Profile("profile-claude", "claude,dotnet");
        var unknown = AgentRoutingTestData.Profile("profile-unknown", "missing");
        var route = new AgentRoute("profile-oc", "commandcode/a", "auto", LightModel: "inferx/b");
        var same = new AgentRoute("profile-oc", "commandcode/a", "auto", LightModel: "commandcode/b");
        var claudeRoute = new AgentRoute("profile-claude", "x/y", "auto", LightModel: "a/b");
        var whitespace = new AgentRoute("profile-oc", "commandcode/a", "auto", LightModel: "  ");

        AgentCredentials.ForRoute(route, profile, Tools).Should().Equal("opencode:commandcode", "opencode:inferx");
        AgentCredentials.ForRoute(same, profile, Tools).Should().Equal("opencode:commandcode");
        AgentCredentials.ForRoute(claudeRoute, claude, Tools).Should().Equal(AgentCredentials.ClaudeSubscription);
        AgentCredentials.ForRoute(whitespace, profile, Tools).Should().Equal("opencode:commandcode");
        AgentCredentials.ForRoute(route, unknown, Tools).Should().BeEmpty();
    }

    [Fact]
    public void ForSnapshot_UsesTheSnapshotsToolAndModels_Spec061()
    {
        var profile = AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode");
        var claude = AgentRoutingTestData.Profile("profile-claude", "claude,dotnet", settings: AuthMode("apiKey"));
        AgentRouteSnapshot Snapshot(string tool, string model, string? lightModel = null) =>
            new("profile-oc", "OpenCode", tool, model, "auto", AgentRouteSource.GlobalTaskRow, LightModel: lightModel);

        AgentCredentials.ForSnapshot(Snapshot("opencode", "commandcode/a"), profile)
            .Should().Equal("opencode:commandcode");
        AgentCredentials.ForSnapshot(Snapshot("opencode", "commandcode/a", "inferx/b"), profile)
            .Should().Equal("opencode:commandcode", "opencode:inferx");
        AgentCredentials.ForSnapshot(Snapshot("claude", "x/y"), claude)
            .Should().Equal(AgentCredentials.ClaudeApiKey);
        AgentCredentials.ForSnapshot(Snapshot("", "commandcode/a"), profile).Should().BeEmpty();
    }

    [Theory]
    [InlineData("kiro", true)]
    [InlineData("claude-subscription", true)]
    [InlineData("claude-api-key", true)]
    [InlineData("opencode", true)]
    [InlineData("opencode:commandcode", true)]
    [InlineData("opencode:a.b_c-1", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Kiro", false)]
    [InlineData("opencode:", false)]
    [InlineData("opencode:auto", false)]
    [InlineData("opencode:Command", false)]
    [InlineData("opencode:a/b", false)]
    [InlineData("opencode:a b", false)]
    [InlineData("openCode:x", false)]
    [InlineData("../kiro", false)]
    public void IsValid_AcceptsTheFourCredentialsAndOpenCodeBackends_Spec061Req2_3(string? credential, bool expected) =>
        AgentCredentials.IsValid(credential).Should().Be(expected);

    [Theory]
    [InlineData("opencode", true)]
    [InlineData("opencode:commandcode", true)]
    [InlineData("claude-subscription", false)]
    [InlineData("claude-api-key", false)]
    [InlineData("kiro", false)]
    [InlineData("opencodex", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsOpencode_IsTrueOnlyForOpenCodeAndItsBackends(string? credential, bool expected) =>
        AgentCredentials.IsOpencode(credential).Should().Be(expected);

    [Fact]
    public void DisplayName_OfABackend_NamesOpenCodeAndTheBackend_Spec061()
    {
        AgentCredentials.DisplayName("opencode:commandcode").Should().Be("OpenCode · commandcode");
        AgentCredentials.DisplayName(AgentCredentials.Opencode).Should().Be("OpenCode");
    }

    [Fact]
    public void InUse_ListsProfileAndRouteCredentials_InTheOrderOfAllThenBackends_Spec061S9()
    {
        var profiles = new[]
        {
            AgentRoutingTestData.Profile("profile-kiro", "dotnet,kiro"),
            AgentRoutingTestData.Profile("profile-sub", "claude,dotnet"),
            AgentRoutingTestData.Profile("profile-api", "claude,dotnet", settings: AuthMode("apiKey")),
            AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode"),
        };
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Review] = new(
                    "profile-oc", "inferx/m", "auto",
                    Fallback: new AgentRoute("profile-api", "claude-opus-5-5", "auto")),
            },
            FallbackEnabled = true,
        };
        var templates = new[]
        {
            Template(new AgentRoute("profile-oc", "commandcode/m", "auto")),
        };

        AgentCredentials.InUse(routing, templates, profiles, Tools).Should().Equal(
            "kiro", "claude-subscription", "claude-api-key", "opencode", "opencode:commandcode", "opencode:inferx");
    }

    [Fact]
    public void InUse_WithFallbackRoutesOff_SkipsFallbackOnlyCredentials_Spec061Req1_2()
    {
        var profiles = new[]
        {
            AgentRoutingTestData.Profile("profile-kiro", "dotnet,kiro"),
            AgentRoutingTestData.Profile("profile-sub", "claude,dotnet"),
            AgentRoutingTestData.Profile("profile-api", "claude,dotnet", settings: AuthMode("apiKey")),
            AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode"),
        };
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Review] = new(
                    "profile-oc", "inferx/m", "auto",
                    Fallback: new AgentRoute("profile-oc", "zen/m", "auto")),
            },
            FallbackEnabled = false,
        };
        var templates = new[] { Template(new AgentRoute("profile-oc", "commandcode/m", "auto")) };

        var off = AgentCredentials.InUse(routing, templates, profiles, Tools);
        off.Should().Equal(
            "kiro", "claude-subscription", "claude-api-key", "opencode", "opencode:commandcode", "opencode:inferx");
        off.Should().NotContain("opencode:zen");

        var on = AgentCredentials.InUse(routing with { FallbackEnabled = true }, templates, profiles, Tools);
        on.Should().Equal(
            "kiro", "claude-subscription", "claude-api-key", "opencode",
            "opencode:commandcode", "opencode:inferx", "opencode:zen");
    }

    [Fact]
    public void InUse_WithLightModelsOff_SkipsLightOnlyCredentials_Spec061Req1_2()
    {
        var profile = AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode");
        var route = new AgentRoute("profile-oc", "commandcode/m", "auto", LightModel: "inferx/l");
        var fallback = new AgentRoute("profile-oc", "zen/m", "auto", LightModel: "other/z");
        var routing = new AgentRouting
        {
            Default = route with { Fallback = fallback },
            FallbackEnabled = true,
            LightEnabled = false,
        };
        var templates = new[] { Template(route) };

        AgentCredentials.InUse(routing, templates, [profile], Tools)
            .Should().Equal("opencode", "opencode:commandcode", "opencode:zen");

        AgentCredentials.InUse(routing with { LightEnabled = true }, templates, [profile], Tools)
            .Should().Equal(
                "opencode", "opencode:commandcode", "opencode:inferx", "opencode:other", "opencode:zen");

        routing.Default.LightModel.Should().Be("inferx/l");
        routing.Default.Fallback.LightModel.Should().Be("other/z");
    }

    [Fact]
    public void InUse_RouteWithMissingProfile_AddsNothing_Spec061S9()
    {
        var profiles = new[] { AgentRoutingTestData.Profile("profile-kiro", "dotnet,kiro") };
        var routing = new AgentRouting
        {
            Default = new AgentRoute("missing", "commandcode/m", "auto"),
            FallbackEnabled = true,
        };
        var templates = new[]
        {
            new PipelineJobTemplate
            {
                Id = "t", Name = "api", IssueProviderId = "ip", RepoProviderId = "rp",
                AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
                {
                    [WorkItemTaskType.Implementation] = new(
                        "profile-kiro", "auto", "auto",
                        Fallback: new AgentRoute("missing-fallback", "zen/m", "auto")),
                },
            },
        };

        AgentCredentials.InUse(routing, templates, profiles, Tools).Should().Equal(AgentCredentials.Kiro);
    }

    [Fact]
    public void InUse_EmptyRoutingAndNullRows_ReturnsOnlyProfileCredentials_Spec061S9()
    {
        var profiles = new[]
        {
            AgentRoutingTestData.Profile("profile-kiro", "dotnet,kiro"),
            AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode"),
        };
        var routing = new AgentRouting { Default = null };
        var templates = new[] { Template(null, nullRoutes: true) };

        AgentCredentials.InUse(routing, templates, profiles, Tools)
            .Should().Equal("kiro", "opencode");
    }

    [Fact]
    public void InUse_NullRouteValues_AreSkipped_Spec061S9()
    {
        var profiles = new[] { AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode") };
        var routing = new AgentRouting
        {
            Default = new AgentRoute("profile-oc", "commandcode/m", "auto"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Review] = null!,
                [WorkItemTaskType.Implementation] = new("profile-oc", "inferx/m", "auto"),
            },
            FallbackEnabled = true,
        };
        var templates = new[]
        {
            new PipelineJobTemplate
            {
                Id = "t", Name = "api", IssueProviderId = "ip", RepoProviderId = "rp",
                AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
                {
                    [WorkItemTaskType.Review] = null!,
                    [WorkItemTaskType.Implementation] = new("profile-oc", "zen/m", "auto"),
                },
            },
        };

        AgentCredentials.InUse(routing, templates, profiles, Tools).Should().Equal(
            "opencode", "opencode:commandcode", "opencode:inferx", "opencode:zen");
    }

    [Fact]
    public void NewCredentialMethods_RejectNullArguments()
    {
        var profile = AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode");
        var route = new AgentRoute("profile-oc", "auto", "auto");
        var snapshot = new AgentRouteSnapshot("profile-oc", "OpenCode", "opencode", "auto", "auto", AgentRouteSource.GlobalDefault);
        var routing = new AgentRouting();

        ((Action)(() => AgentCredentials.ForRoute(null!, profile, Tools))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.ForRoute(route, null!, Tools))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.ForRoute(route, profile, null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.ForSnapshot(null!, profile))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.ForSnapshot(snapshot, null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.InUse(null!, [], [profile], Tools))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.InUse(routing, null!, [profile], Tools))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.InUse(routing, [], null!, Tools))).Should().Throw<ArgumentNullException>();
        ((Action)(() => AgentCredentials.InUse(routing, [], [profile], null!))).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void NewRuleMethods_RejectNullArguments()
    {
        var profile = AgentRoutingTestData.Profile("profile-oc", "dotnet,opencode");
        var pause = new AgentCredentialPause(
            AgentCredentials.ClaudeSubscription, CredentialPauseReasons.QuotaExhausted, CredentialPauseSources.Auto,
            new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero), null, "");

        ((Action)(() => InRunFallbackRule.IsPossible(null!, profile, "opencode"))).Should().Throw<ArgumentNullException>();
        ((Action)(() => InRunFallbackRule.IsPossible(profile, null!, "opencode"))).Should().Throw<ArgumentNullException>();
        ((Action)(() => CredentialHoldRule.Holds("kiro", null, null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => HoldTexts.CredentialPausedWithFallback(null!, pause))).Should().Throw<ArgumentNullException>();
        ((Action)(() => HoldTexts.CredentialPausedWithFallback(pause, null!))).Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("claude,dotnet", null, "claude,dotnet", null, "claude", true)]
    [InlineData("claude,dotnet", null, "claude,python", null, "claude", false)]
    [InlineData("dotnet,opencode", null, "dotnet,opencode", null, "opencode", true)]
    [InlineData("dotnet,opencode", "http://a", "dotnet,opencode", " http://a ", "opencode", true)]
    [InlineData("dotnet,opencode", "http://a", "dotnet,opencode", "http://b", "opencode", false)]
    [InlineData("dotnet,opencode", null, "dotnet,opencode", "", "opencode", true)]
    [InlineData("dotnet,kiro", null, "dotnet,kiro", null, "kiro", false)]
    [InlineData("claude,dotnet", null, "claude,dotnet", null, null, false)]
    [InlineData("claude,dotnet", null, "claude,dotnet", null, "codex", false)]
    [InlineData("dotnet, claude", null, "claude,dotnet", null, "claude", true)]
    [InlineData("claude,dotnet", null, "dotnet,claude", null, "claude", true)]
    public void InRunFallbackRule_IsPossible_Table_Spec061DD6(
        string mainTemplate, string? mainBaseUrl, string fallbackTemplate, string? fallbackBaseUrl, string? tool, bool expected)
    {
        var main = AgentRoutingTestData.Profile(
            "profile-main", mainTemplate, settings: mainBaseUrl is null ? null : new Dictionary<string, string> { [ProviderSettingKeys.BaseUrl] = mainBaseUrl });
        var fallback = AgentRoutingTestData.Profile(
            "profile-fallback", fallbackTemplate, settings: fallbackBaseUrl is null ? null : new Dictionary<string, string> { [ProviderSettingKeys.BaseUrl] = fallbackBaseUrl });

        InRunFallbackRule.IsPossible(main, fallback, tool).Should().Be(expected);
    }

    [Fact]
    public void InRunFallbackRule_OpenCodeWithDifferentTemplates_IsImpossible_Spec061DD6()
    {
        var settings = new Dictionary<string, string> { [ProviderSettingKeys.BaseUrl] = "http://a" };
        var main = AgentRoutingTestData.Profile("profile-main", "dotnet,opencode", settings: settings);
        var fallback = AgentRoutingTestData.Profile("profile-fallback", "python,opencode", settings: settings);
        var unsetMain = AgentRoutingTestData.Profile("profile-main-unset", "dotnet,opencode");
        var unsetFallback = AgentRoutingTestData.Profile("profile-fallback-unset", "python,opencode");

        InRunFallbackRule.IsPossible(main, fallback, "opencode").Should().BeFalse();
        InRunFallbackRule.IsPossible(unsetMain, unsetFallback, "opencode").Should().BeFalse();
    }

    [Fact]
    public void InRunFallbackRule_NullSettings_TreatsBaseUrlAsEmpty_Spec061DD6()
    {
        var mainWithNullSettings = AgentRoutingTestData.Profile("profile-main", "dotnet,opencode") with { Settings = null };
        var fallback = AgentRoutingTestData.Profile("profile-fallback", "dotnet,opencode");
        var fallbackWithBaseUrl = AgentRoutingTestData.Profile(
            "profile-fallback-url", "dotnet,opencode",
            settings: new Dictionary<string, string> { [ProviderSettingKeys.BaseUrl] = "http://a" });

        InRunFallbackRule.IsPossible(mainWithNullSettings, fallback, "opencode").Should().BeTrue();
        InRunFallbackRule.IsPossible(fallback, mainWithNullSettings, "opencode").Should().BeTrue();
        InRunFallbackRule.IsPossible(mainWithNullSettings, fallbackWithBaseUrl, "opencode").Should().BeFalse();
    }

    [Theory]
    [InlineData("kiro", null, new[] { "kiro" }, true)]
    [InlineData("kiro", "claude-api-key", new[] { "kiro" }, false)]
    [InlineData("kiro", "claude-api-key", new[] { "kiro", "claude-api-key" }, true)]
    [InlineData("kiro", "claude-api-key", new[] { "claude-api-key" }, false)]
    [InlineData(null, "claude-api-key", new[] { "claude-api-key" }, false)]
    [InlineData("kiro", null, new string[] { }, false)]
    public void CredentialHoldRule_Holds_Table_Spec061S10(string? credential, string? fallback, string[] paused, bool expected) =>
        CredentialHoldRule.Holds(credential, fallback, paused.ToHashSet(StringComparer.Ordinal)).Should().Be(expected);

    [Fact]
    public void CredentialPausedWithFallback_NamesBothPauses_Spec061S11()
    {
        var main = new AgentCredentialPause(
            AgentCredentials.ClaudeSubscription, CredentialPauseReasons.QuotaExhausted, CredentialPauseSources.Auto,
            new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero), "x");
        var fallback = new AgentCredentialPause(
            AgentCredentials.ClaudeApiKey, CredentialPauseReasons.Manual, CredentialPauseSources.Manual,
            new DateTimeOffset(2026, 12, 18, 15, 5, 0, TimeSpan.Zero), null, "");

        HoldTexts.CredentialPausedWithFallback(main, fallback).Should().Be(
            "Claude subscription paused — quota used up, since 2026-12-18 15:00 UTC (until 2026-12-18 16:00 UTC); fallback Claude API key paused — paused by an operator, since 2026-12-18 15:05 UTC");

        var longBy = fallback with { PausedBy = new string('a', 400) };
        HoldTexts.CredentialPausedWithFallback(main, longBy).Should().HaveLength(HoldTexts.MaxLength);
    }
}
