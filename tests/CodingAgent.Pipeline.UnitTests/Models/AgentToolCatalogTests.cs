using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Spec 053 task 2.2: <see cref="AgentToolCatalog"/> — what each tool accepts (req 2.4, 2.5) and needs (req 1.1, DD5).
/// </summary>
public class AgentToolCatalogTests
{
    [Theory]
    [InlineData("kiro", "kiro")]
    [InlineData("KIRO", "kiro")]
    [InlineData("KiroCli", "kiro")]
    [InlineData("opencode", "opencode")]
    [InlineData("OpenCode", "opencode")]
    [InlineData("claude", "claude")]
    [InlineData("ClaudeCode", "claude")]
    [InlineData(" claude ", "claude")]
    public void Find_KnownProviderType_ReturnsTheTool(string providerType, string expectedId)
        => AgentToolCatalog.Find(providerType)!.Id.Should().Be(expectedId);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("gemini")]
    public void Find_EmptyOrUnknownProviderType_ReturnsNull(string? providerType)
        => AgentToolCatalog.Find(providerType).Should().BeNull("an unset providerType names no tool (design DD4)");

    [Fact]
    public void ProviderConfigType_IsTheAgentConfigTypeOfEachTool()
    {
        AgentToolCatalog.Kiro.ProviderConfigType.Should().Be(ProviderTypes.KiroCli);
        AgentToolCatalog.OpenCode.ProviderConfigType.Should().Be(ProviderTypes.OpenCode);
        AgentToolCatalog.ClaudeCode.ProviderConfigType.Should().Be(ProviderTypes.ClaudeCode);
    }

    [Fact]
    public void Efforts_PerTool_Req2_5()
    {
        AgentToolCatalog.ClaudeCode.Efforts.Should().Equal("low", "medium", "high", "xhigh", "max");
        AgentToolCatalog.Kiro.Efforts.Should().Equal(["low", "medium", "high", "max"], "kiro-cli has no xhigh");
        AgentToolCatalog.OpenCode.Efforts.Should().BeEmpty("OpenCode's efforts are per-model variants");
        AgentToolCatalog.OpenCode.EffortsPerModel.Should().BeTrue();
        AgentToolCatalog.Kiro.EffortsPerModel.Should().BeFalse();
        AgentToolCatalog.ClaudeCode.EffortsPerModel.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" auto ")]
    [InlineData("\tauto\n")]
    public void IsAutoOrBlank_AutoOrBlank_ReturnsTrue(string? value)
        => AgentToolCatalog.IsAutoOrBlank(value).Should().BeTrue();

    [Theory]
    [InlineData("claude-opus-5-5")]
    [InlineData("high")]
    [InlineData("auto-model")]
    public void IsAutoOrBlank_RealName_ReturnsFalse(string value)
        => AgentToolCatalog.IsAutoOrBlank(value).Should().BeFalse();

    [Theory]
    [InlineData("auto", true)]
    [InlineData("high", true)]
    [InlineData("xhigh", false)]
    [InlineData("HIGH", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AcceptsEffort_Kiro(string? effort, bool accepted)
        => AgentToolCatalog.AcceptsEffort(AgentToolCatalog.Kiro, effort).Should().Be(accepted);

    [Theory]
    [InlineData("auto", true)]
    [InlineData("low", true)]
    [InlineData("max", true)]
    [InlineData("thinking-2.5_fast", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("very high", false)]
    [InlineData("-high", false)]
    [InlineData("a/b", false)]
    public void AcceptsEffort_OpenCode_AnyVariantName(string? effort, bool accepted)
        => AgentToolCatalog.AcceptsEffort(AgentToolCatalog.OpenCode, effort).Should().Be(accepted);

    [Fact]
    public void IsEffortName_AtMost40Characters()
    {
        AgentToolCatalog.IsEffortName(new string('a', 40)).Should().BeTrue();
        AgentToolCatalog.IsEffortName(new string('a', 41)).Should().BeFalse();
        AgentToolCatalog.IsEffortName("hïgh").Should().BeFalse("only ASCII reaches the pod environment");
    }

    private static AgentModelList OpenCodeList(params AgentModelEntry[] entries) =>
        new("opencode", entries, DateTimeOffset.UnixEpoch, "job", null, null);

    [Fact]
    public void EffortsFor_OpenCode_AreTheListedModelsVariants_AutoFirst()
    {
        var list = OpenCodeList(
            new AgentModelEntry("opencode-go/deepseek-v4.1-flash", "DeepSeek V4.1 Flash", ["low", "high", "max"]),
            new AgentModelEntry("opencode-go/kimi-k3", null));

        AgentToolCatalog.EffortsFor(AgentToolCatalog.OpenCode, list, "opencode-go/deepseek-v4.1-flash")
            .Should().Equal("auto", "low", "high", "max");
        AgentToolCatalog.EffortsFor(AgentToolCatalog.OpenCode, list, "opencode-go/kimi-k3").Should().Equal(["auto"]);
        AgentToolCatalog.EffortsFor(AgentToolCatalog.OpenCode, list, "custom/model").Should().Equal(["auto"], "a Custom model has no listed variants");
        AgentToolCatalog.EffortsFor(AgentToolCatalog.OpenCode, null, "opencode-go/deepseek-v4.1-flash").Should().Equal(["auto"]);
    }

    [Fact]
    public void EffortsFor_AFixedEffortTool_IgnoresTheList()
    {
        var list = OpenCodeList(new AgentModelEntry("opus", null, ["turbo"]));

        AgentToolCatalog.EffortsFor(AgentToolCatalog.ClaudeCode, list, "opus")
            .Should().Equal("auto", "low", "medium", "high", "xhigh", "max");
    }

    [Fact]
    public void Settings_PerTool_Req1_1()
    {
        AgentToolCatalog.Kiro.Settings.Should().Equal(ProviderSettingKeys.AgentName);
        AgentToolCatalog.OpenCode.Settings.Should().Equal(ProviderSettingKeys.BaseUrl);
        AgentToolCatalog.ClaudeCode.Settings.Should().Equal(ProviderSettingKeys.AuthMode);
    }

    [Fact]
    public void DefaultMcpConfigPath_PerTool()
    {
        AgentToolCatalog.Kiro.DefaultMcpConfigPath.Should().Be("/home/ubuntu/.kiro/settings/mcp.json");
        // OpenCode v2 reads .opencode directories from the workspace up, not ~/.opencode: the workspaces' parent.
        AgentToolCatalog.OpenCode.DefaultMcpConfigPath.Should().Be("/app/workspaces/.opencode/opencode.json");
        AgentToolCatalog.ClaudeCode.DefaultMcpConfigPath.Should().Be(AgentDefaults.ClaudeMcpConfigPath);
    }

    [Fact]
    public void AllEfforts_StartsWithAuto_AndCoversEveryTool()
    {
        AgentToolCatalog.AllEfforts[0].Should().Be(AgentToolCatalog.Auto);
        AgentToolCatalog.AllEfforts.Should().Contain(AgentToolCatalog.All.SelectMany(t => t.Efforts));
    }
}
