using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Pipeline.UnitTests.Services;

internal static class FallbackRouteTestData
{
    public static readonly AgentProfile Kiro = AgentRoutingTestData.Profile("profile-kiro", "dotnet,kiro", "Kiro");
    public static readonly AgentProfile ClaudeSub = AgentRoutingTestData.Profile(
        "profile-claude", "claude,dotnet", "Claude",
        settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = "subscription" });
    public static readonly AgentProfile ClaudeApi = AgentRoutingTestData.Profile(
        "profile-claude-api", "claude,dotnet", "Claude API",
        settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = "apiKey" });
    public static readonly AgentProfile OpenCode = AgentRoutingTestData.Profile("profile-opencode", "dotnet,opencode", "OpenCode");

    public static IReadOnlyList<AgentProfile> Profiles { get; } = [Kiro, ClaudeSub, ClaudeApi, OpenCode];

    public static IReadOnlyDictionary<string, string> Tools { get; } = AgentRoutingTestData.ToolsByKey(
        ("dotnet,kiro", "kiro"), ("claude,dotnet", "claude"), ("dotnet,opencode", "opencode"));

    public static PipelineJobTemplate Template(params (WorkItemTaskType TaskType, AgentRoute Route)[] rows) => new()
    {
        Id = "t-api",
        Name = "api",
        IssueProviderId = "ip",
        RepoProviderId = "rp",
        AgentRoutes = rows.ToDictionary(r => r.TaskType, r => r.Route),
    };
}

public class FallbackRouteResolverTests
{
    [Fact]
    public void Resolve_FallbackRoutesOff_IgnoresTheFallback_Spec061Req1_2()
    {
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high"),
            },
            FallbackEnabled = false,
        };

        var result = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, null, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);

        result.IsRefused.Should().BeFalse();
        result.Fallback.Should().BeNull();
        result.FallbackProfile.Should().BeNull();
        result.FallbackProblem.Should().BeNull();
        result.Snapshot!.InRunFallback.Should().BeNull();
    }

    [Fact]
    public void Resolve_FallbackRoutesOn_ResolvesTheRowsFallback_Spec061DD4()
    {
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high"),
            },
            FallbackEnabled = true,
        };

        var result = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, null, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);

        result.Fallback.Should().Be(new AgentRouteSnapshot(
            "profile-claude-api", "Claude API", "claude", "claude-opus-5-5", "high", AgentRouteSource.GlobalDefault));
        result.FallbackProfile.Should().Be(FallbackRouteTestData.ClaudeApi);
        result.FallbackProblem.Should().BeNull();
        result.Snapshot!.InRunFallback.Should().BeNull();
    }

    [Fact]
    public void Resolve_FallbackProfileMissing_KeepsTheMainRoute_Spec061DD4()
    {
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-gone", "auto", "auto"),
            },
            FallbackEnabled = true,
        };

        var result = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, null, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);

        result.IsRefused.Should().BeFalse();
        result.Fallback.Should().BeNull();
        result.FallbackProfile.Should().BeNull();
        result.FallbackProblem.Should().Be(
            "The global default route for Implementation names fallback agent profile 'profile-gone', which does not exist");
    }

    [Fact]
    public void Resolve_FallbackWithoutAKnownTool_KeepsTheMainRoute_Spec061DD4()
    {
        var gemini = AgentRoutingTestData.Profile("profile-gemini", "dotnet,gemini", "Gemini");
        IReadOnlyList<AgentProfile> profiles = [.. FallbackRouteTestData.Profiles, gemini];
        var tools = AgentRoutingTestData.ToolsByKey(
            ("dotnet,kiro", "kiro"), ("claude,dotnet", "claude"), ("dotnet,opencode", "opencode"), ("dotnet,gemini", "gemini"));
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-gemini", "auto", "auto"),
            },
            FallbackEnabled = true,
        };

        var result = AgentRouteResolver.Resolve(WorkItemTaskType.Implementation, null, routing, profiles, tools);

        result.IsRefused.Should().BeFalse();
        result.Fallback.Should().BeNull();
        result.FallbackProblem.Should().Be("Job template dotnet,gemini of agent profile 'Gemini' has no providerType");
    }

    [Fact]
    public void Resolve_SameImageClaudeFallback_SetsInRunFallback_Spec061DD6()
    {
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-claude", "opus", "high") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high"),
            },
            FallbackEnabled = true,
        };

        var result = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, null, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);

        result.Fallback.Should().NotBeNull();
        result.Snapshot!.InRunFallback.Should().Be(result.Fallback);
    }

    [Fact]
    public void Resolve_RepositoryRow_ReplacesTheGlobalRowsFallback_Spec061Req1_5()
    {
        var globalFallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high");
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Implementation] = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
                {
                    Fallback = globalFallback,
                },
            },
            FallbackEnabled = true,
        };

        var withoutFallback = FallbackRouteTestData.Template(
            (WorkItemTaskType.Implementation, AgentRoutingTestData.Route("profile-claude", "opus", "high")));
        var resultWithout = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, withoutFallback, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);
        resultWithout.Fallback.Should().BeNull();

        var withFallback = FallbackRouteTestData.Template((
            WorkItemTaskType.Implementation,
            AgentRoutingTestData.Route("profile-claude", "opus", "high") with { Fallback = globalFallback }));
        var resultWith = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, withFallback, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);
        resultWith.Fallback.Should().Be(new AgentRouteSnapshot(
            "profile-claude-api", "Claude API", "claude", "claude-opus-5-5", "high", AgentRouteSource.Repository));
    }

    [Fact]
    public void Resolve_LightFieldsOfTheFallback_AreCarried_Spec061Req4_2()
    {
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high") with
                {
                    LightModel = "claude-haiku-5-5",
                    LightEffort = "low",
                },
            },
            FallbackEnabled = true,
            LightEnabled = true,
        };

        var result = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, null, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);

        result.Fallback!.LightModel.Should().Be("claude-haiku-5-5");
        result.Fallback.LightEffort.Should().Be("low");
    }

    [Fact]
    public void Resolve_LightModelsSwitchedOff_DropsTheLightFieldsOfTheRowAndItsFallback_Spec061Req1_2()
    {
        var routing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                LightModel = "kiro-light",
                LightEffort = "low",
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high") with
                {
                    LightModel = "claude-haiku-5-5",
                    LightEffort = "low",
                },
            },
            FallbackEnabled = true,
        };

        var result = AgentRouteResolver.Resolve(
            WorkItemTaskType.Implementation, null, routing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools);

        routing.LightEnabled.Should().BeFalse();
        result.Snapshot!.LightModel.Should().BeNull();
        result.Snapshot.LightEffort.Should().BeNull();
        result.Fallback.Should().NotBeNull();
        result.Fallback!.Model.Should().Be("claude-opus-5-5");
        result.Fallback.LightModel.Should().BeNull();
        result.Fallback.LightEffort.Should().BeNull();
        routing.Default!.LightModel.Should().Be("kiro-light");
    }
}

public class FallbackRouteValidatorTests
{
    private static readonly AgentProfile ClaudeSub2 = AgentRoutingTestData.Profile(
        "profile-claude-2", "claude,dotnet", "Claude 2",
        settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = "subscription" });
    private static readonly AgentProfile OpenCode2 = AgentRoutingTestData.Profile("profile-opencode-2", "dotnet,opencode", "OpenCode 2");

    private static readonly IReadOnlyList<AgentProfile> ProfilesWithClaudeSub2 = [.. FallbackRouteTestData.Profiles, ClaudeSub2];
    private static readonly IReadOnlyList<AgentProfile> ProfilesWithOpenCode2 = [.. FallbackRouteTestData.Profiles, OpenCode2];

    private static IReadOnlyList<string> ValidateRouting(
        AgentRouting table,
        IReadOnlyList<AgentProfile>? profiles = null,
        IReadOnlyDictionary<string, string>? tools = null) =>
        AgentRouteValidator.ValidateRouting(table, profiles ?? FallbackRouteTestData.Profiles, tools ?? FallbackRouteTestData.Tools);

    private static AgentRouting Table(WorkItemTaskType taskType, AgentRoute route) =>
        AgentRoutingTestData.Routing("profile-kiro", "auto", "auto", (taskType, route));

    [Fact]
    public void ClaudeSubscriptionToApiKeyFallback_IsValid_Spec061Req1_4()
    {
        var table = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-claude", "opus", "high") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high"),
            },
        };

        ValidateRouting(table).Should().BeEmpty();
    }

    [Fact]
    public void FallbackWithMissingProfile_IsRefused_Spec061Req1_4()
    {
        var table = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-gone", "auto", "auto"),
        });

        ValidateRouting(table).Should().Contain("Triage (fallback): agent profile 'profile-gone' does not exist");
    }

    [Fact]
    public void FallbackWithEmptyModel_IsRefused_Spec061Req1_4()
    {
        var table = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude-api", "", "auto"),
        });

        ValidateRouting(table).Should().Contain("Triage (fallback): model is required (auto lets the tool choose)");
    }

    [Fact]
    public void NestedFallback_IsRefused_Spec061DD7()
    {
        var table = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high") with
                {
                    Fallback = AgentRoutingTestData.Route("profile-claude", "opus", "high"),
                },
            },
        };

        ValidateRouting(table).Should().Contain("Default (fallback): a fallback cannot have its own fallback.");
    }

    [Fact]
    public void FallbackOnTheSameCredential_IsRefused_Spec061Req1_4()
    {
        var claudeTable = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-claude", "opus", "high") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude-2", "claude-opus-5-5", "high"),
        });

        ValidateRouting(claudeTable, ProfilesWithClaudeSub2).Should().Contain(
            "Triage (fallback): uses the same credential as the route (Claude subscription), so it would be paused at the same time.");

        var sameBackend = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-opencode", "commandcode/a", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-opencode-2", "commandcode/b", "auto"),
        });

        ValidateRouting(sameBackend, ProfilesWithOpenCode2).Should().Contain(
            "Triage (fallback): uses the same credential as the route (OpenCode · commandcode), so it would be paused at the same time.");

        var otherBackend = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-opencode", "commandcode/a", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-opencode-2", "inferx/b", "auto"),
        });

        ValidateRouting(otherBackend, ProfilesWithOpenCode2).Should().BeEmpty();
    }

    [Fact]
    public void SameCredentialCheck_IsSkippedWithoutJobTemplates_Spec061S12()
    {
        var table = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-claude", "opus", "high") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude-2", "claude-opus-5-5", "high"),
        });

        ValidateRouting(table, ProfilesWithClaudeSub2, new Dictionary<string, string>())
            .Should().NotContain(e => e.Contains("same credential", StringComparison.Ordinal));
    }

    [Fact]
    public void FallbackLightModel_IsCheckedLikeARoutesLightModel_Spec061()
    {
        var table = Table(WorkItemTaskType.Triage, AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high") with
            {
                LightModel = "bad model!",
            },
        });

        ValidateRouting(table).Should().Contain(
            "Triage (fallback) (light): model may contain only letters, digits, '.', '_', '-', '/' and ':'");
    }

    [Fact]
    public void FallbackIsValidated_WhenFallbackRoutesAreOff_Spec061R6()
    {
        var table = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high") with
                {
                    Fallback = AgentRoutingTestData.Route("profile-claude", "opus", "high"),
                },
            },
            FallbackEnabled = false,
        };

        ValidateRouting(table).Should().Contain("Default (fallback): a fallback cannot have its own fallback.");
    }

    [Fact]
    public void RepositoryRowFallback_IsValidated_Spec061Req1_4()
    {
        var rows = new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Triage] = AgentRoutingTestData.Route("profile-claude", "opus", "high") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-2", "claude-opus-5-5", "high"),
            },
        };

        AgentRouteValidator.ValidateTemplateRoutes(rows, ProfilesWithClaudeSub2, FallbackRouteTestData.Tools)
            .Should().Contain(
                "Triage (fallback): uses the same credential as the route (Claude subscription), so it would be paused at the same time.");
    }

    [Fact]
    public void ImportedFallback_IsValidated_Spec061S12()
    {
        var missing = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-gone", "auto", "auto"),
            },
        };

        AgentRouteValidator.ValidateImport(missing, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools)
            .Should().Contain("Default (fallback): agent profile 'profile-gone' is not in the bundle");

        var nested = new AgentRouting
        {
            Default = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
            {
                Fallback = AgentRoutingTestData.Route("profile-claude-api", "claude-opus-5-5", "high") with
                {
                    Fallback = AgentRoutingTestData.Route("profile-claude", "opus", "high"),
                },
            },
        };

        AgentRouteValidator.ValidateImport(nested, FallbackRouteTestData.Profiles, FallbackRouteTestData.Tools)
            .Should().Contain("Default (fallback): a fallback cannot have its own fallback.");
    }
}

public class FallbackRouteReferencesTests
{
    [Fact]
    public void Find_AProfileUsedOnlyAsAFallback_IsReferenced_Spec061DD7()
    {
        var route = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude-api", "auto", "auto"),
        };
        var routing = new AgentRouting
        {
            Default = route,
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Triage] = route,
            },
        };
        var template = FallbackRouteTestData.Template((WorkItemTaskType.Implementation, route));

        AgentRouteReferences.Find("profile-claude-api", routing, [template]).Should().Equal(
            "Global · Default (fallback)",
            "Global · Triage (fallback)",
            "Repository api · Implementation (fallback)");
        AgentRouteReferences.Find("profile-kiro", routing, [template]).Should().Equal(
            "Global · Default",
            "Global · Triage",
            "Repository api · Implementation");
    }

    [Fact]
    public void EffortsItsToolRefuses_ChecksTheFallbackAsItsOwnRow_Spec061S12()
    {
        var row = AgentRoutingTestData.Route("profile-kiro", "auto", "high") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude", "claude-opus-5-5", "xhigh"),
        };
        var routing = AgentRoutingTestData.Routing(
            "profile-kiro", "auto", "auto", (WorkItemTaskType.Decomposition, row));
        var tools = AgentRoutingTestData.ToolsByKey(("dotnet,kiro", "kiro"), ("claude,dotnet", "claude"));

        var claudeMoved = FallbackRouteTestData.ClaudeSub with { JobTemplate = "dotnet,kiro" };
        AgentRouteReferences.EffortsItsToolRefuses(claudeMoved, routing, [], tools).Should().Equal(
            "Global · Decomposition (fallback): Kiro does not accept effort 'xhigh' (use auto, low, medium, high, max)");

        var kiroMoved = FallbackRouteTestData.Kiro with { JobTemplate = "claude,dotnet" };
        AgentRouteReferences.EffortsItsToolRefuses(kiroMoved, routing, [], tools).Should().BeEmpty();
    }
}

public class FallbackModelListTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private static AgentRouting Table(WorkItemTaskType taskType, AgentRoute route) =>
        AgentRoutingTestData.Routing("profile-kiro", "auto", "auto", (taskType, route));

    private static IReadOnlyList<AgentModelList> Lists() =>
    [
        new AgentModelList(
            "claude",
            [new AgentModelEntry("claude-opus-5-5", null)],
            At,
            "job",
            null,
            null),
    ];

    [Fact]
    public void Unlisted_ChecksTheFallbacksModelAndLightModel_Spec061DD7()
    {
        var route = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude", "claude-x", "auto") with
            {
                LightModel = "claude-y",
            },
        };

        var unlisted = AgentModelLists.Unlisted(
            Table(WorkItemTaskType.Triage, route),
            id => id switch
            {
                "profile-kiro" => "kiro",
                "profile-claude" => "claude",
                _ => null,
            },
            Lists());

        unlisted.Should().Equal(
            new UnlistedModel("Triage (fallback)", "claude", "claude-x"),
            new UnlistedModel("Triage (fallback) (light)", "claude", "claude-y"));
    }

    [Fact]
    public void Unlisted_FallbackIsCheckedEvenWhenTheMainToolIsUnknown_Spec061()
    {
        var route = AgentRoutingTestData.Route("profile-kiro", "auto", "auto") with
        {
            Fallback = AgentRoutingTestData.Route("profile-claude", "claude-x", "auto") with
            {
                LightModel = "claude-y",
            },
        };

        var unlisted = AgentModelLists.Unlisted(
            Table(WorkItemTaskType.Triage, route),
            id => id == "profile-claude" ? "claude" : null,
            Lists());

        unlisted.Should().Equal(
            new UnlistedModel("Triage (fallback)", "claude", "claude-x"),
            new UnlistedModel("Triage (fallback) (light)", "claude", "claude-y"));
    }

    [Theory]
    [InlineData("kiro", "kiro")]
    [InlineData("claude-subscription", "claude-subscription")]
    [InlineData("claude-api-key", "claude-api-key")]
    [InlineData("opencode", "opencode")]
    [InlineData("opencode:commandcode", "opencode")]
    public void ListKeyOf_MapsOpenCodeBackendsToOneList_Spec061Req6_1(string credential, string expected)
        => AgentModelLists.ListKeyOf(credential).Should().Be(expected);

    [Fact]
    public void AgentModelList_Credential_DefaultsToNull_AndSurvivesJson_Spec061DD11()
    {
        new AgentModelList("claude", [], null, null, null, null).Credential.Should().BeNull();

        var original = new AgentModelList("claude", [], null, null, null, null, Credential: "claude-api-key");
        var json = JsonSerializer.Serialize(original, PipelineJsonOptions.Default);
        var restored = JsonSerializer.Deserialize<AgentModelList>(json, PipelineJsonOptions.Lenient);

        restored!.Credential.Should().Be("claude-api-key");
    }
}
