using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Spec 061 S9, S17: which profile uses which credential, through its own settings or any route.</summary>
public sealed class AgentCredentialUsesTests
{
    private static readonly Dictionary<string, string> Tools = new()
    {
        ["dotnet,kiro"] = "kiro",
        ["opencode"] = "opencode",
        ["claude"] = "claude",
    };

    private static readonly AgentProfile PKiro = AgentRoutingTestData.Profile("p-kiro", "dotnet,kiro");
    private static readonly AgentProfile POc = AgentRoutingTestData.Profile("p-oc", "opencode");
    private static readonly AgentProfile PKey = AgentRoutingTestData.Profile("p-key", "claude",
        settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.ApiKey });

    [Fact]
    public void Of_ListsEachProfilesBaseCredential_WithoutRoutes_Spec061S9()
    {
        var uses = AgentCredentialUses.Of(AgentRouting.Empty, [], [PKiro, POc, PKey], Tools);

        uses.Select(u => (u.Profile.Id, u.Credential)).Should().Equal(
            ("p-kiro", "kiro"),
            ("p-oc", "opencode"),
            ("p-key", "claude-api-key"));
    }

    [Fact]
    public void Of_AddsMainLightAndFallbackRouteCredentials_GlobalAndRepository_Spec061S9()
    {
        var routing = Table(LightEnabled: true, FallbackEnabled: true);
        var templates = Templates();

        var uses = AgentCredentialUses.Of(routing, templates, [PKiro, POc, PKey], Tools);

        uses.Select(u => (u.Profile.Id, u.Credential)).Should().Equal(
            ("p-kiro", "kiro"),
            ("p-oc", "opencode"),
            ("p-key", "claude-api-key"),
            ("p-oc", "opencode:commandcode"),
            ("p-oc", "opencode:inferx"),
            ("p-oc", "opencode:zen"));
    }

    [Fact]
    public void Of_IgnoresLightModelsAndFallbacks_WhenTheSwitchesAreOff_Spec061R6()
    {
        var routing = Table(LightEnabled: false, FallbackEnabled: false);
        var templates = Templates();

        var uses = AgentCredentialUses.Of(routing, templates, [PKiro, POc, PKey], Tools);

        uses.Select(u => u.Credential).Should().NotContain("opencode:inferx");
        uses.Select(u => u.Credential).Should().NotContain("opencode:zen");
        uses.Select(u => u.Credential).Should().Contain("opencode:commandcode");
    }

    [Fact]
    public void Of_HasTheSameCredentialsAsInUse_Spec061S9()
    {
        var routing = Table(LightEnabled: true, FallbackEnabled: true);
        var templates = Templates();
        var profiles = new[] { PKiro, POc, PKey };

        var uses = AgentCredentialUses.Of(routing, templates, profiles, Tools);
        var inUse = AgentCredentials.InUse(routing, templates, profiles, Tools);

        uses.Select(u => u.Credential).Distinct(StringComparer.Ordinal).Should().BeEquivalentTo(inUse);
    }

    [Fact]
    public void Of_SkipsProfilesWithoutAToolAndRoutesWhoseProfileIsMissing_AndCountsEachPairOnce_Spec061S9()
    {
        var tools = new Dictionary<string, string>(Tools) { ["none"] = "" };
        var unknownTemplate = AgentRoutingTestData.Profile("p-unknown", "missing");
        var noTool = AgentRoutingTestData.Profile("p-notool", "none");
        var routing = new AgentRouting
        {
            Default = new AgentRoute("p-missing", "commandcode/m", "auto"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Review] = null!,
                [WorkItemTaskType.Triage] = new("p-oc", "auto", "auto"),
            },
            LightEnabled = true,
            FallbackEnabled = true,
        };
        var templates = new[]
        {
            new PipelineJobTemplate { Id = "t1", Name = "t", IssueProviderId = "i", RepoProviderId = "r", AgentRoutes = null },
            new PipelineJobTemplate
            {
                Id = "t2", Name = "t2", IssueProviderId = "i", RepoProviderId = "r",
                AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
                {
                    [WorkItemTaskType.Implementation] = new(
                        "p-kiro", "auto", "auto",
                        Fallback: new AgentRoute("p-missing", "zen/m", "auto")),
                },
            },
        };

        var uses = AgentCredentialUses.Of(routing, templates, [PKiro, POc, unknownTemplate, noTool], tools);

        uses.Select(u => (u.Profile.Id, u.Credential)).Should().Equal(
            ("p-kiro", "kiro"),
            ("p-oc", "opencode"));
    }

    [Fact]
    public void Of_RejectsNullArguments_Spec061S9()
    {
        Action ofRouting = () => AgentCredentialUses.Of(null!, [], Array.Empty<AgentProfile>(), Tools);
        Action ofTemplates = () => AgentCredentialUses.Of(AgentRouting.Empty, null!, Array.Empty<AgentProfile>(), Tools);
        Action ofProfiles = () => AgentCredentialUses.Of(AgentRouting.Empty, [], null!, Tools);
        Action ofTools = () => AgentCredentialUses.Of(AgentRouting.Empty, [], Array.Empty<AgentProfile>(), null!);

        ofRouting.Should().Throw<ArgumentNullException>();
        ofTemplates.Should().Throw<ArgumentNullException>();
        ofProfiles.Should().Throw<ArgumentNullException>();
        ofTools.Should().Throw<ArgumentNullException>();
    }

    private static AgentRouting Table(bool LightEnabled, bool FallbackEnabled) => new()
    {
        Default = new AgentRoute("p-oc", "commandcode/deepseek/deepseek-v4.1-flash", "auto", LightModel: "inferx/deepseek-v4.1"),
        LightEnabled = LightEnabled,
        FallbackEnabled = FallbackEnabled,
    };

    private static PipelineJobTemplate[] Templates() =>
    [
        new PipelineJobTemplate
        {
            Id = "t1", Name = "t", IssueProviderId = "i", RepoProviderId = "r",
            AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Triage] = new(
                    "p-kiro", "auto", "auto",
                    Fallback: new AgentRoute("p-oc", "zen/m", "auto")),
            },
        },
    ];
}
