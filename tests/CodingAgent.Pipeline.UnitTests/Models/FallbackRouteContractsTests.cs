using System.Buffers;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using MessagePack;
using MessagePack.Resolvers;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Spec 061: the additive contracts for fallback routes — route, snapshot and wire fields survive JSON and MessagePack
/// and older payloads read the defaults. Nothing reads these fields in production yet.
/// </summary>
public class FallbackRouteContractsTests
{
    private static readonly MessagePackSerializerOptions MsgPackOptions = ContractlessStandardResolverAllowPrivate.Options;

    [Fact]
    public void AgentRoute_WithFallback_SurvivesJsonAndMessagePack_Spec061Req1_1()
    {
        var fallback = new AgentRoute("profile-api", "claude-opus-5-5", "high", "claude-haiku-5-5", "low");
        var route = new AgentRoute("profile-kiro", "claude-opus-5-5", "high", "claude-haiku-5-5", "low", fallback);

        var fromJson = JsonSerializer.Deserialize<AgentRoute>(
            JsonSerializer.Serialize(route, PipelineJsonOptions.Default), PipelineJsonOptions.Lenient);
        var fromMessagePack = MessagePackSerializer.Deserialize<AgentRoute>(
            MessagePackSerializer.Serialize(route, MsgPackOptions), MsgPackOptions);

        fromJson.Should().Be(route);
        fromMessagePack.Should().Be(route);
    }

    [Fact]
    public void AgentRoute_FiveElementMessagePack_HasNoFallback_Spec061()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(5);
        writer.Write("profile-claude");
        writer.Write("opus");
        writer.Write("high");
        writer.Write("haiku");
        writer.Write("low");
        writer.Flush();

        var route = MessagePackSerializer.Deserialize<AgentRoute>(buffer.WrittenMemory, MsgPackOptions);

        route.Fallback.Should().BeNull();
    }

    [Fact]
    public void AgentRoute_JsonWithoutFallback_HasNoFallback()
    {
        var route = JsonSerializer.Deserialize<AgentRoute>(
            """{"profileId":"p","model":"auto","effort":"auto"}""", PipelineJsonOptions.Lenient)!;

        route.Fallback.Should().BeNull();
    }

    [Fact]
    public void AgentRouting_Switches_SurviveJson_AndAreFalseWhenMissing_Spec061Req1_2()
    {
        var routing = new AgentRouting
        {
            Default = new AgentRoute("profile-kiro", "auto", "high"),
            LightEnabled = true,
            FallbackEnabled = true,
        };

        var json = JsonSerializer.Serialize(routing, PipelineJsonOptions.Default);
        json.Should().Contain("\"lightEnabled\": true").And.Contain("\"fallbackEnabled\": true");

        var restored = JsonSerializer.Deserialize<AgentRouting>(json, PipelineJsonOptions.Lenient)!;
        restored.LightEnabled.Should().BeTrue();
        restored.FallbackEnabled.Should().BeTrue();
        restored.Default.Should().Be(routing.Default);

        var missing = JsonSerializer.Deserialize<AgentRouting>(
            """{"default":{"profileId":"p","model":"auto","effort":"auto"}}""", PipelineJsonOptions.Lenient)!;
        missing.LightEnabled.Should().BeFalse();
        missing.FallbackEnabled.Should().BeFalse();
    }

    [Fact]
    public void Effective_AppliesTheSwitches_AndNeverChangesItsInput_Spec061Req1_2()
    {
        var fallback = new AgentRoute("profile-api", "claude-opus-5-5", "high", "claude-haiku-5-5", "low");
        var route = new AgentRoute("profile-kiro", "claude-opus-5-6", "high", "claude-haiku-5-5", "low", fallback);

        var bothOn = new AgentRouting { LightEnabled = true, FallbackEnabled = true };
        AgentRouteSwitches.Effective(route, bothOn).Should().BeSameAs(route);

        var lightOff = new AgentRouting { LightEnabled = false, FallbackEnabled = true };
        var withoutLight = AgentRouteSwitches.Effective(route, lightOff);
        withoutLight.ProfileId.Should().Be("profile-kiro");
        withoutLight.Model.Should().Be("claude-opus-5-6");
        withoutLight.Effort.Should().Be("high");
        withoutLight.LightModel.Should().BeNull();
        withoutLight.LightEffort.Should().BeNull();
        withoutLight.Fallback.Should().NotBeNull();
        withoutLight.Fallback!.ProfileId.Should().Be("profile-api");
        withoutLight.Fallback.Model.Should().Be("claude-opus-5-5");
        withoutLight.Fallback.Effort.Should().Be("high");
        withoutLight.Fallback.LightModel.Should().BeNull();
        withoutLight.Fallback.LightEffort.Should().BeNull();

        var fallbackOff = new AgentRouting { LightEnabled = true, FallbackEnabled = false };
        var withoutFallback = AgentRouteSwitches.Effective(route, fallbackOff);
        withoutFallback.ProfileId.Should().Be("profile-kiro");
        withoutFallback.Model.Should().Be("claude-opus-5-6");
        withoutFallback.Effort.Should().Be("high");
        withoutFallback.Fallback.Should().BeNull();
        withoutFallback.LightModel.Should().Be("claude-haiku-5-5");
        withoutFallback.LightEffort.Should().Be("low");

        var bothOff = new AgentRouting { LightEnabled = false, FallbackEnabled = false };
        var withoutBoth = AgentRouteSwitches.Effective(route, bothOff);
        withoutBoth.ProfileId.Should().Be("profile-kiro");
        withoutBoth.Model.Should().Be("claude-opus-5-6");
        withoutBoth.Effort.Should().Be("high");
        withoutBoth.LightModel.Should().BeNull();
        withoutBoth.LightEffort.Should().BeNull();
        withoutBoth.Fallback.Should().BeNull();

        route.LightModel.Should().Be("claude-haiku-5-5");
        route.LightEffort.Should().Be("low");
        route.Fallback.Should().Be(fallback);
    }

    [Fact]
    public void AgentRouteSnapshot_NewFields_SurviveJson_AndDefaultWhenMissing_Spec061()
    {
        var inRunFallback = new AgentRouteSnapshot(
            "profile-api", "Claude", "claude", "claude-opus-5-5", "high", AgentRouteSource.Repository);
        var snapshot = new AgentRouteSnapshot(
            "profile-kiro", "Kiro", "kiro", "auto", "high", AgentRouteSource.GlobalDefault,
            IsFallback: true,
            FallbackReason: "quota_exhausted",
            InRunFallback: inRunFallback,
            SwitchedAtStep: "code_generation",
            SwitchedAt: new DateTimeOffset(2026, 12, 18, 14, 2, 0, TimeSpan.Zero),
            FallbackFrom: "claude-subscription");

        var json = JsonSerializer.Serialize(snapshot, PipelineJsonOptions.Default);
        JsonSerializer.Deserialize<AgentRouteSnapshot>(json, PipelineJsonOptions.Lenient).Should().Be(snapshot);

        const string oldJson = """{"profileId":"p","profileName":"Kiro","tool":"kiro","model":"auto","effort":"high","source":"GlobalDefault"}""";
        var old = JsonSerializer.Deserialize<AgentRouteSnapshot>(oldJson, PipelineJsonOptions.Lenient)!;
        old.IsFallback.Should().BeFalse();
        old.FallbackReason.Should().BeNull();
        old.InRunFallback.Should().BeNull();
        old.SwitchedAtStep.Should().BeNull();
        old.SwitchedAt.Should().BeNull();
        old.FallbackFrom.Should().BeNull();
    }

    [Fact]
    public void AgentProviderFailure_Model_SurvivesMessagePack_AndIsNullFromAnOlderAgent_Spec061Req2_4()
    {
        var failure = new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "used up", "claude-haiku-5-5");

        var restored = MessagePackSerializer.Deserialize<AgentProviderFailure>(
            MessagePackSerializer.Serialize(failure, MsgPackOptions), MsgPackOptions);

        restored.Should().Be(failure);
        restored.Model.Should().Be("claude-haiku-5-5");
        AgentProviderFailure.Create(AgentProviderFailure.QuotaExhausted, null, "used up").Model.Should().BeNull();

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(3);
        writer.Write("quota_exhausted");
        writer.WriteNil();
        writer.Write("x");
        writer.Flush();

        var fromOlderAgent = MessagePackSerializer.Deserialize<AgentProviderFailure>(buffer.WrittenMemory, MsgPackOptions);
        fromOlderAgent.Model.Should().BeNull();
    }

    [Fact]
    public void JobAssignmentMessage_FallbackFields_SurviveMessagePack_Spec061DD6()
    {
        var message = JobAssignmentMessageVerificationWireTests.MakeMessage(true) with
        {
            FallbackAgentConfig = FallbackConfig(),
            FallbackCredential = AgentCredentials.ClaudeApiKey
        };

        var deserialized = RoundTripHubMessage(message);

        AssertFallbackFields(deserialized.FallbackCredential, deserialized.FallbackAgentConfig, deserialized.ProviderConfigs);
    }

    [Fact]
    public void ConsolidationJobMessage_FallbackFields_SurviveMessagePack_Spec061DD6()
    {
        var message = new ConsolidationJobMessage
        {
            JobId = "job-1",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = [],
            PipelineConfiguration = new(),
            FallbackAgentConfig = FallbackConfig(),
            FallbackCredential = AgentCredentials.ClaudeApiKey
        };

        var deserialized = RoundTripHubMessage(message);

        AssertFallbackFields(deserialized.FallbackCredential, deserialized.FallbackAgentConfig, deserialized.ProviderConfigs);
    }

    [Fact]
    public void PipelineRunEventReport_CredentialFallback_SurvivesMessagePack_Spec061DD12()
    {
        var report = new PipelineRunEventReport
        {
            Kind = PipelineRunEventKind.CredentialFallback,
            Fallback = new CredentialFallbackReport(
                new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "used up", "claude-haiku-5-5"),
                "code_generation",
                new DateTimeOffset(2026, 12, 18, 14, 2, 0, TimeSpan.Zero))
        };

        var deserialized = RoundTripHubMessage(report);

        deserialized.Fallback.Should().Be(report.Fallback);
        ((int)PipelineRunEventKind.CredentialFallback).Should().Be(4);
    }

    [Fact]
    public void FetchModelsRequest_AuthMode_SurvivesMessagePack_Spec061DD11()
    {
        var request = new FetchModelsRequest { RequestId = "r-1", Tool = "claude", AuthMode = "apiKey" };

        var deserialized = RoundTripHubMessage(request);

        deserialized.AuthMode.Should().Be("apiKey");

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(2);
        writer.Write("r-old");
        writer.Write("kiro");
        writer.Flush();

        var fromOldApi = MessagePackSerializer.Deserialize<FetchModelsRequest>(
            buffer.WrittenMemory, AgentHubMessagePack.SerializerOptions);
        fromOldApi.RequestId.Should().Be("r-old");
        fromOldApi.Tool.Should().Be("kiro");
        fromOldApi.AuthMode.Should().BeNull();
    }

    [Fact]
    public void ProviderConfigRoute_ReadsTheRouteSettings_Spec061()
    {
        var config = new ProviderConfig
        {
            DisplayName = "cfg",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.KiroCli,
            Settings = new()
            {
                [ProviderSettingKeys.Model] = "claude-opus-5-5",
                [ProviderSettingKeys.Effort] = "high",
                [ProviderSettingKeys.LightModel] = " ",
                [ProviderSettingKeys.LightEffort] = ""
            }
        };

        ProviderConfigRoute.ModelOf(config).Should().Be("claude-opus-5-5");
        ProviderConfigRoute.EffortOf(config).Should().Be(AgentEffortLevel.High);
        ProviderConfigRoute.LightModelOf(config).Should().BeNull();
        ProviderConfigRoute.LightEffortOf(config).Should().BeNull();

        var withLight = new ProviderConfig
        {
            DisplayName = "cfg",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.KiroCli,
            Settings = new()
            {
                [ProviderSettingKeys.LightModel] = "claude-haiku-5-5",
                [ProviderSettingKeys.LightEffort] = "low"
            }
        };
        ProviderConfigRoute.LightModelOf(withLight).Should().Be("claude-haiku-5-5");
        ProviderConfigRoute.LightEffortOf(withLight).Should().Be(AgentEffortLevel.Low);

        var empty = new ProviderConfig
        {
            DisplayName = "empty",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.KiroCli
        };
        ProviderConfigRoute.ModelOf(empty).Should().BeNull();
        ProviderConfigRoute.EffortOf(empty).Should().Be(AgentEffortLevelExtensions.ParseEffort(null));
    }

    [Fact]
    public void UiDtos_NewMembers_DefaultToEmpty_AndKeepRecordEquality_Spec061()
    {
        var agent = new UiRunAgent("p", "m", "e");
        agent.Should().Be(new UiRunAgent("p", "m", "e"));
        agent.FallbackText.Should().BeNull();

        var page = new UiAgentRoutingPage(AgentRouting.Empty, [], []);
        var otherPage = new UiAgentRoutingPage(AgentRouting.Empty, [], []);
        page.PausedCredentials.Should().BeEmpty();
        otherPage.PausedCredentials.Should().BeEmpty();
        page.PausedCredentials.Should().BeSameAs(otherPage.PausedCredentials);

        new UiRoutingProfile("id", "n", "kiro", "dotnet,kiro").BaseCredential.Should().BeNull();
    }

    private static ProviderConfig FallbackConfig() => new()
    {
        DisplayName = "fb",
        Kind = ProviderKind.Agent,
        ProviderType = ProviderTypes.ClaudeCode,
        Settings = new() { [ProviderSettingKeys.Model] = "claude-haiku-5-5" }
    };

    private static T RoundTripHubMessage<T>(T message) =>
        MessagePackSerializer.Deserialize<T>(
            MessagePackSerializer.Serialize(message, AgentHubMessagePack.SerializerOptions),
            AgentHubMessagePack.SerializerOptions);

    private static void AssertFallbackFields(
        string? fallbackCredential,
        ProviderConfig? fallbackAgentConfig,
        IReadOnlyList<ProviderConfig> providerConfigs)
    {
        fallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        fallbackAgentConfig.Should().NotBeNull();
        fallbackAgentConfig!.DisplayName.Should().Be("fb");
        fallbackAgentConfig.Kind.Should().Be(ProviderKind.Agent);
        fallbackAgentConfig.ProviderType.Should().Be(ProviderTypes.ClaudeCode);
        fallbackAgentConfig.Settings[ProviderSettingKeys.Model].Should().Be("claude-haiku-5-5");
        providerConfigs.Should().BeEmpty();
    }
}
