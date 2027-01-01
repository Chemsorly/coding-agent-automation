using System.Text;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Spec 058 req 1.2, 4.1, 4.3, 4.5, design DD2: <see cref="AgentModelLists"/> normalises a tool's answer, says whether a
/// model is on a list, carries a model over to another tool's spelling and lists the routes whose models are unlisted.
/// </summary>
public class AgentModelListsTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static AgentModelInfo Info(string id, string description = "") => new() { ModelId = id, Description = description };

    private static AgentModelList List(string tool, params string[] names) =>
        new(tool, names.Select(n => new AgentModelEntry(n, null)).ToArray(), At, "caa-models-0001", null, null);

    // ── Normalize (req 1.2, DV2, review-1 S5) ────────────────────────────────

    [Fact]
    public void Normalize_TrimsNames_AndDropsBlankAutoAndDefault_Req1_2()
    {
        var entries = AgentModelLists.Normalize(
            [Info("  sonnet  "), Info(""), Info("   "), Info("auto"), Info("AUTO"), Info(" auto "), Info("default"), Info("Default")],
            out var dropped);

        entries.Select(e => e.Name).Should().Equal("sonnet");
        dropped.Should().Be(7);
    }

    [Fact]
    public void Normalize_DropsNamesTheValidatorRefuses_AndKeepsOpenRouterIds_Req1_2()
    {
        var entries = AgentModelLists.Normalize(
            [Info("has space"), Info(new string('a', 201)), Info("openrouter/qwen/x:free")],
            out var dropped);

        entries.Select(e => e.Name).Should().Equal("openrouter/qwen/x:free");
        dropped.Should().Be(2);
    }

    [Fact]
    public void Normalize_DropsOrdinalDuplicates_ButKeepsNamesThatDifferInCase_Req1_2()
    {
        var entries = AgentModelLists.Normalize([Info("a"), Info("a"), Info("A")], out var dropped);

        entries.Select(e => e.Name).Should().Equal("a", "A");
        dropped.Should().Be(1);
    }

    [Fact]
    public void Normalize_CutsALongLabelTo120CharactersEndingInAnEllipsis_Req1_2()
    {
        var entry = AgentModelLists.Normalize([Info("m", new string('x', 130))], out _).Single();

        entry.Label.Should().HaveLength(AgentModelList.MaxLabelLength);
        entry.Label.Should().EndWith("…");
        entry.Label.Should().StartWith(new string('x', 119));
    }

    [Fact]
    public void Normalize_RemovesControlCharactersFromLabels_AndAnEmptyLabelBecomesNull_Req1_2()
    {
        var entries = AgentModelLists.Normalize(
            [Info("m1", "Sonnet\u0000 5\n.5"), Info("m2", " \u0000\n "), Info("m3", "  ")],
            out _);

        entries.Select(e => e.Label).Should().Equal("Sonnet 5.5", null, null);
    }

    [Fact]
    public void Normalize_KeepsAtMost300Entries_Req1_2()
    {
        var entries = AgentModelLists.Normalize(
            Enumerable.Range(0, 305).Select(i => Info($"model-{i:D3}")), out var dropped);

        entries.Should().HaveCount(AgentModelList.MaxEntries);
        entries[^1].Name.Should().Be("model-299");
        dropped.Should().Be(5);
    }

    [Fact]
    public void Normalize_KeepsNamesAndLabelsWithin100KilobytesOfUtf8_Req1_2_ReviewS5()
    {
        // 120 characters of '→' (3 bytes) and 'é' (2 bytes): 359 bytes per label, so 300 entries pass 100 KB only when
        // counted in bytes (36,000 characters would fit).
        var label = new string('→', 119) + "é";
        var reported = Enumerable.Range(0, 300).Select(i => Info($"model-{i:D3}", label)).ToArray();

        var entries = AgentModelLists.Normalize(reported, out var dropped);

        var bytes = entries.Sum(e => Encoding.UTF8.GetByteCount(e.Name) + Encoding.UTF8.GetByteCount(e.Label ?? ""));
        bytes.Should().BeLessThanOrEqualTo(AgentModelList.MaxTotalUtf8Bytes);
        dropped.Should().BeGreaterThan(0);
        (entries.Count + dropped).Should().Be(300);
    }

    [Fact]
    public void Normalize_KeepsTheOrderTheToolReported_Req1_2()
    {
        AgentModelLists.Normalize([Info("zeta"), Info("alpha"), Info("mid")], out _)
            .Select(e => e.Name).Should().Equal("zeta", "alpha", "mid");
    }

    [Fact]
    public void Normalize_KeepsAModelsVariantNames_WithoutAutoInvalidNamesAndDuplicates()
    {
        var reported = new AgentModelInfo
        {
            ModelId = "opencode-go/deepseek-v4.1-flash",
            Efforts = [" low ", "high", "auto", " auto ", "AUTO", "very high", "high", "max", ""],
        };

        AgentModelLists.Normalize([reported], out _).Single().Efforts.Should().Equal("low", "high", "max");
    }

    [Fact]
    public void Normalize_AModelWithoutValidVariants_HasNoEfforts()
    {
        var entries = AgentModelLists.Normalize(
            [Info("claude/opus"), new AgentModelInfo { ModelId = "x/y", Efforts = ["auto", "a b"] }], out _);

        entries.Select(e => e.Efforts).Should().AllSatisfy(e => e.Should().BeNull());
    }

    [Fact]
    public void Normalize_KeepsAtMost16VariantsPerModel()
    {
        var reported = new AgentModelInfo { ModelId = "x/y", Efforts = Enumerable.Range(0, 20).Select(i => $"v{i}").ToList() };

        AgentModelLists.Normalize([reported], out _).Single().Efforts.Should().HaveCount(AgentModelList.MaxEffortsPerEntry);
    }

    // ── IsListed (req 4.1, D6) ───────────────────────────────────────────────

    [Theory]
    [InlineData("auto", true)]
    [InlineData("AUTO", true)]
    [InlineData(" auto ", true)]
    [InlineData("   ", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    [InlineData("sonnet", true)]
    [InlineData("opus", false)]
    [InlineData("Sonnet", false)]
    public void IsListed_ComparesOrdinally_AndAutoOrBlankIsAlwaysListed_Req4_1(string? model, bool listed)
        => AgentModelLists.IsListed(List("claude", "sonnet"), model).Should().Be(listed);

    [Fact]
    public void IsListed_WithoutAList_MarksNothing_D6()
    {
        AgentModelLists.IsListed(null, "anything").Should().BeTrue();
        var failedOnly = new AgentModelList("claude", [], null, null, "No answer", At);
        AgentModelLists.IsListed(failedOnly, "anything").Should().BeTrue("a list that never updated is no list");
    }

    // ── ComparisonKey (req 4.3) ──────────────────────────────────────────────

    [Theory]
    [InlineData("claude-sonnet-4-6", "claudesonnet46")]
    [InlineData("claude-sonnet-4.6", "claudesonnet46")]
    [InlineData("anthropic/claude-sonnet-4-6", "claudesonnet46")]
    [InlineData("Claude_Sonnet_4_6", "claudesonnet46")]
    [InlineData("openrouter/qwen/qwen3-coder:free", "qwenqwen3coderfree")]
    public void ComparisonKey_IgnoresSeparatorsCaseAndTheProviderPrefix_Req4_3(string name, string key)
        => AgentModelLists.ComparisonKey(name).Should().Be(key);

    // ── CarryOver (req 4.3, D7) ──────────────────────────────────────────────

    [Fact]
    public void CarryOver_TakesTheTargetToolsSpelling_Req4_3()
        => AgentModelLists.CarryOver("claude-sonnet-4-6", List("kiro", "auto", "claude-sonnet-4.6", "claude-opus-4.6"))
            .Should().Be("claude-sonnet-4.6");

    [Fact]
    public void CarryOver_FromAProviderPrefixedName_Req4_3()
        => AgentModelLists.CarryOver("anthropic/claude-sonnet-4-6", List("claude", "claude-sonnet-4-6"))
            .Should().Be("claude-sonnet-4-6");

    [Theory]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" auto ")]
    [InlineData("   ")]
    public void CarryOver_AutoOrBlank_ReturnsNull_Req4_3(string? model)
        => AgentModelLists.CarryOver(model, List("kiro", "auto")).Should().BeNull();

    [Fact]
    public void CarryOver_WithoutAList_ReturnsNull_Req4_3()
        => AgentModelLists.CarryOver("claude-sonnet-4-6", null).Should().BeNull();

    [Fact]
    public void CarryOver_TwoMatchingEntries_ReturnsNull_Req4_3()
        => AgentModelLists.CarryOver("claude-sonnet-4-6", List("opencode", "anthropic/claude-sonnet-4-6", "bedrock/claude-sonnet-4.6"))
            .Should().BeNull();

    [Fact]
    public void CarryOver_NoMatch_ReturnsNull_Req4_3()
        => AgentModelLists.CarryOver("claude-sonnet-4-6", List("opencode", "inferx/deepseek-v4.1")).Should().BeNull();

    // ── Unlisted (req 4.2, 4.5, 8.3) ─────────────────────────────────────────

    private static string? ToolOf(string profileId) => profileId switch
    {
        "profile-claude" => "claude",
        "profile-kiro" => "kiro",
        "profile-opencode" => "opencode",
        _ => null,
    };

    [Fact]
    public void Unlisted_GlobalTable_ListsOnlyTheModelsNotOnTheirToolsList_WithRowLabels_Req4_5()
    {
        var routing = AgentRoutingTestData.Routing("profile-claude", "claude-opus-9", "auto",
            (WorkItemTaskType.Review, new AgentRoute("profile-kiro", "claude-sonnet-4.6", "auto", LightModel: "typo-model")));
        routing = routing with { Default = routing.Default! with { LightModel = "sonnet" } };
        IReadOnlyList<AgentModelList> lists = [List("claude", "sonnet", "opus"), List("kiro", "claude-sonnet-4.6")];

        var unlisted = AgentModelLists.Unlisted(routing, ToolOf, lists);

        unlisted.Should().Equal(
            new UnlistedModel(AgentRouteLabels.DefaultRow, "claude", "claude-opus-9"),
            new UnlistedModel($"{AgentRouteLabels.TaskType(WorkItemTaskType.Review)} (light)", "kiro", "typo-model"));
    }

    [Fact]
    public void Unlisted_AToolWithoutAList_ContributesNothing_D6()
    {
        var routing = AgentRoutingTestData.Routing("profile-opencode", "anything/at-all", "auto");

        AgentModelLists.Unlisted(routing, ToolOf, [List("claude", "sonnet")]).Should().BeEmpty();
    }

    [Fact]
    public void Unlisted_RepositoryRows_LabelledByTaskType_Req4_2()
    {
        var rows = new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Implementation] = new("profile-claude", "sonnet", "auto", LightModel: "haiku-typo"),
            [WorkItemTaskType.Triage] = new("profile-opencode", "inferx/nope", "auto"),
        };

        var unlisted = AgentModelLists.Unlisted(rows, ToolOf, [List("claude", "sonnet", "haiku")]);

        unlisted.Should().Equal(new UnlistedModel("Implementation (light)", "claude", "haiku-typo"));
        AgentModelLists.Unlisted((IReadOnlyDictionary<WorkItemTaskType, AgentRoute>?)null, ToolOf, []).Should().BeEmpty();
    }

    // ── List keys (spec 061 req 6.1, 6.3) ───────────────────────────────────

    [Theory]
    [InlineData("kiro", "kiro")]
    [InlineData("opencode", "opencode")]
    [InlineData("claude", "claude-subscription")]
    [InlineData("ClaudeCode", "claude-subscription")]
    [InlineData("gemini", null)]
    [InlineData(null, null)]
    public void ListKeyOfTool_IsTheToolsDefaultList_Spec061Req6_3(string? tool, string? expected)
        => AgentModelLists.ListKeyOfTool(tool).Should().Be(expected);

    [Theory]
    [InlineData("claude-subscription", "claude")]
    [InlineData("claude-api-key", "claude")]
    [InlineData("kiro", "kiro")]
    [InlineData("opencode", "opencode")]
    [InlineData("claude", "claude")]
    [InlineData("nothing", null)]
    public void ToolOfListKey_IsTheListsTool_Spec061Req6_1(string listKey, string? expected)
        => AgentModelLists.ToolOfListKey(listKey).Should().Be(expected);

    [Fact]
    public void ListKeyOfList_Null_Throws_ArgumentNullException()
    {
        var act = () => AgentModelLists.ListKeyOfList(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("list");
    }

    [Fact]
    public void FindList_PrefersTheListKey_ThenTheToolsDefaultList_Spec061Req6_1()
    {
        var legacy = List("claude", "sonnet");
        var apiKey = List("claude", "claude-opus-5-5") with { Credential = "claude-api-key" };
        var kiro = List("kiro", "a") with { Credential = "kiro" };
        IReadOnlyList<AgentModelList> lists = [legacy, apiKey, kiro];

        AgentModelLists.FindList(lists, "claude-api-key").Should().BeSameAs(apiKey);
        AgentModelLists.FindList(lists, "claude-subscription").Should().BeSameAs(legacy);
        AgentModelLists.FindList(lists, "claude").Should().BeSameAs(legacy);
        AgentModelLists.FindList(lists, "kiro").Should().BeSameAs(kiro);
        AgentModelLists.FindList(lists, "opencode").Should().BeNull();
        AgentModelLists.FindList(lists, null).Should().BeNull();
    }

    [Fact]
    public void Unlisted_ChecksAnApiKeyProfileAgainstTheApiKeyList_Spec061Req6_1()
    {
        var routing = AgentRoutingTestData.Routing("p-key", "claude-haiku-5-5", "auto");
        IReadOnlyList<AgentModelList> lists =
        [
            List("claude", "claude-haiku-5-5") with { Credential = "claude-subscription" },
            List("claude", "claude-opus-5-5") with { Credential = "claude-api-key" },
        ];

        var unlisted = AgentModelLists.Unlisted(routing, _ => "claude-api-key", lists);

        unlisted.Should().Equal(new UnlistedModel(AgentRouteLabels.DefaultRow, "claude-api-key", "claude-haiku-5-5"));
    }
}
