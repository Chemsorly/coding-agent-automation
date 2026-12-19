using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

public class OpenCodeAgentProviderSwitchTests
{
    private static ProviderConfig FallbackConfig(
        string? model = "opencode/deepseek-v4.1-flash-free",
        string? effort = "max",
        string? lightModel = null,
        string? lightEffort = null)
    {
        var settings = new Dictionary<string, string>();
        if (model is not null)
            settings[ProviderSettingKeys.Model] = model;
        if (effort is not null)
            settings[ProviderSettingKeys.Effort] = effort;
        if (lightModel is not null)
            settings[ProviderSettingKeys.LightModel] = lightModel;
        if (lightEffort is not null)
            settings[ProviderSettingKeys.LightEffort] = lightEffort;
        return new ProviderConfig
        {
            DisplayName = "fallback",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.OpenCode,
            Settings = settings
        };
    }

    private static void AssertModelRef(JsonElement body, string providerId, string modelId, string? variant = null)
    {
        var model = body.GetProperty("model");
        model.GetProperty("providerID").GetString().Should().Be(providerId);
        model.GetProperty("id").GetString().Should().Be(modelId);
        var hasVariant = model.TryGetProperty("variant", out var variantElement);
        if (variant is null)
        {
            hasVariant.Should().BeFalse("no variant: the model's default");
            return;
        }
        hasVariant.Should().BeTrue();
        variantElement.GetString().Should().Be(variant);
    }

    [Fact]
    public async Task SwitchTo_TheNextResumedCall_MovesTheSameSessionToTheFallbackModel_Spec061Req4_3()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: "anthropic/claude-sonnet-4-20250514", variant: "high");
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        ctx.Provider.SwitchTo(FallbackConfig());
        var second = await ctx.Provider.ExecuteAsync(
            OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        second.ExitCode.Should().Be(ExitCodes.Success);
        ctx.Server.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/api/session").Should().Be(1);
        var modelRequest = ctx.Server.Requests
            .Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/model", StringComparison.Ordinal))
            .Should().ContainSingle().Subject;
        AssertModelRef(JsonDocument.Parse(modelRequest.Body!).RootElement, "opencode", "deepseek-v4.1-flash-free", "max");
        ctx.Server.Requests
            .Where(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal))
            .Select(r => r.Path)
            .Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_1/prompt");
    }

    [Fact]
    public void SwitchTo_ChangesTheReportedRoute_Spec061DD8()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Provider.SwitchTo(FallbackConfig(lightModel: "anthropic/claude-haiku-4-5", lightEffort: " low "));

        ctx.Provider.Model.Should().Be("opencode/deepseek-v4.1-flash-free");
        ctx.Provider.Variant.Should().Be("max");
        ctx.Provider.LightModel.Should().Be("anthropic/claude-haiku-4-5");
        ctx.Provider.LightEffort.Should().Be("low");

        ctx.Provider.SwitchTo(FallbackConfig(effort: "auto", lightModel: "anthropic/claude-haiku-4-5", lightEffort: "low"));
        ctx.Provider.Variant.Should().BeNull();
    }

    [Fact]
    public async Task SwitchTo_FreshCallAfterTheSwitch_CreatesItsSessionWithTheFallbackModel_Spec061Req4_2()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: "anthropic/claude-sonnet-4-20250514", variant: "high");
        ctx.Provider.SwitchTo(FallbackConfig());

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        var create = OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/api/session");
        AssertModelRef(create, "opencode", "deepseek-v4.1-flash-free", "max");
    }

    [Fact]
    public void SwitchTo_Null_Throws()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        var act = () => ctx.Provider.SwitchTo(null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
