using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Shared;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Spec 053 req 2.1–2.5, 3.2, 3.7: the routing editor of the Routing page (Default and five task rows) and of the
/// repository page (five task rows that inherit the global table).
/// </summary>
public class RouteTableComponentTests : BunitContext
{
    private static readonly UiRoutingProfile Kiro = new("p-kiro", "Kiro dotnet", JobTemplateProviderType.Kiro, "dotnet,kiro");
    private static readonly UiRoutingProfile Claude = new("p-claude", "Claude dotnet", JobTemplateProviderType.Claude, "claude,dotnet");
    private static readonly UiRoutingProfile OpenCode = new("p-opencode", "OpenCode python", JobTemplateProviderType.Opencode, "opencode,python");
    private static readonly UiRoutingProfile Retired = new("p-retired", "Retired", JobTemplateProviderType.Kiro, "dotnet,kiro");
    private static readonly UiRoutingProfile[] Profiles = [Kiro, Claude, OpenCode, Retired];

    private static readonly AgentRouting Global = new()
    {
        Default = new AgentRoute(Kiro.Id, "auto", "high"),
        ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-5-5", "max") },
    };

    private const string LightModel = "claude-haiku-4-5";

    private static readonly AgentRoute ClaudeWithLight = new(Claude.Id, "claude-opus-5-5", "high", LightModel, "low");

    private static readonly DateTimeOffset Updated = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    private static AgentModelList List(string tool, params string[] names) =>
        new(tool, names.Select(n => new AgentModelEntry(n, null)).ToList(), Updated, "caa-models-1", null, null);

    private IRenderedComponent<RouteTable> RenderTable(
        IReadOnlyList<RouteRow> rows, AgentRouting? inherited = null, IReadOnlyList<AgentModelList>? modelLists = null,
        IReadOnlyList<UiRoutingProfile>? profiles = null, IReadOnlyDictionary<string, string>? paused = null,
        bool showLight = true, bool showFallback = false) =>
        Render<RouteTable>(p => p
            .Add(s => s.Rows, rows)
            .Add(s => s.Profiles, profiles ?? Profiles)
            .Add(s => s.Inherited, inherited)
            .Add(s => s.ModelLists, modelLists ?? [])
            .Add(s => s.PausedCredentials, paused ?? new Dictionary<string, string>())
            .Add(s => s.ShowLight, showLight)
            .Add(s => s.ShowFallback, showFallback));

    private static IEnumerable<string?> OptionValues(IRenderedComponent<RouteTable> cut, string testId) =>
        cut.FindAll($"[data-testid='{testId}'] option").Select(o => o.GetAttribute("value"));

    private static string Text(IRenderedComponent<RouteTable> cut, string testId) => cut.Find($"[data-testid='{testId}']").TextContent.Trim();

    [Fact]
    public void TheGlobalTable_HasTheDefaultRowAndOneRowPerTaskType()
    {
        var cut = RenderTable(RouteRow.ForRouting(Global));

        cut.FindAll("tbody tr td:first-child").Select(c => c.TextContent.Trim())
            .Should().Equal("Default", "Implementation", "PR review", "Decomposition", "Triage", "Consolidation");
        cut.FindAll("[data-testid='route-inherit-button-default']").Should().BeEmpty("the default row is required");
    }

    [Fact]
    public void ATaskRowWithoutARoute_SaysWhatTheDefaultRowGivesIt()
    {
        var cut = RenderTable(RouteRow.ForRouting(Global));

        Text(cut, "route-inherit-review").Should().Be("Use default: Kiro dotnet · auto (the tool chooses) · effort high · dotnet,kiro · default");
        cut.Find("[data-testid='route-profile-decomposition']").GetAttribute("value").Should().Be(Claude.Id);
    }

    [Fact]
    public void WithoutADefaultRoute_ATaskRowSaysThatNothingRoutesIt()
    {
        var cut = RenderTable(RouteRow.ForRouting(new AgentRouting()));

        Text(cut, "route-inherit-triage").Should().Contain("No agent route: set the default route");
    }

    [Fact]
    public void TheRepositoryTable_HasFiveRows_ThatInheritTheGlobalTable()
    {
        // Req 3.7: all five task types, whatever the template's switches say.
        var cut = RenderTable(RouteRow.ForRepository(null), Global);

        cut.FindAll("tbody tr").Should().HaveCount(5);
        Text(cut, "route-inherit-implementation").Should().Be("Inherit: Kiro dotnet · auto (the tool chooses) · effort high · dotnet,kiro · global default");
        Text(cut, "route-inherit-decomposition").Should().Be("Inherit: Claude dotnet · claude-opus-5-5 · effort max · claude,dotnet · global task row");
    }

    [Fact]
    public void SetRoute_StartsFromWhatTheRowInherits_AndInheritGivesItBack()
    {
        var rows = RouteRow.ForRepository(null);
        var cut = RenderTable(rows, Global);

        cut.Find("[data-testid='route-set-decomposition']").Click();

        rows[2].Should().BeEquivalentTo(new { UseRoute = true, ProfileId = Claude.Id, Model = "claude-opus-5-5", Effort = "max" });
        cut.Find("[data-testid='route-inherit-button-decomposition']").Click();
        rows[2].UseRoute.Should().BeFalse();
        RouteRow.ToRepositoryRoutes(rows).Should().BeEmpty();
    }

    [Fact]
    public void UseForAllTaskTypes_PutsTheRowsRouteOnAllFive()
    {
        var rows = RouteRow.ForRepository(new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Review] = new(Claude.Id, "claude-opus-5-5", "high") });
        var cut = RenderTable(rows, Global);

        cut.Find("[data-testid='route-use-for-all-review']").Click();

        RouteRow.ToRepositoryRoutes(rows).Should().HaveCount(5).And.AllSatisfy(r => r.Value.Should().Be(new AgentRoute(Claude.Id, "claude-opus-5-5", "high")));
    }

    [Fact]
    public void TheModelField_OffersAutoAndTheToolsModels()
    {
        var rows = RouteRow.ForRouting(Global);
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4", "qwen3-coder")]);

        cut.Find("[data-testid='route-model-default'] option[value='auto']").TextContent.Should().Be("auto (the tool chooses)");
        OptionValues(cut, "route-model-default").Should().Equal("auto", "claude-sonnet-4", "qwen3-coder", ModelPicker.CustomSentinel);
        OptionValues(cut, "route-model-decomposition").Should().Contain("claude-opus-5-5");
    }

    // ── Spec 058: lists, fallback, marks, carry-over (req 3.1–3.4, 4.1, 4.3) ──

    [Fact]
    public void ARowsPickers_OfferItsToolsList_WithLabels_Spec058Req3_1()
    {
        var list = new AgentModelList(JobTemplateProviderType.Claude,
            [new AgentModelEntry("sonnet", "Sonnet → claude-sonnet-5-5"), new AgentModelEntry("claude-sonnet-5-5", null)], Updated, "j", null, null);
        var cut = RenderTable(RouteRow.ForRouting(Global), modelLists: [list]);

        cut.FindAll("[data-testid='route-model-decomposition'] option").Select(o => o.TextContent.Trim()).Should()
            .Contain(["sonnet — Sonnet → claude-sonnet-5-5", "claude-sonnet-5-5", "Custom…"]);
        OptionValues(cut, "route-light-model-decomposition").Should()
            .StartWith(["", "auto", "sonnet", "claude-sonnet-5-5"], "the light picker offers 'same as above' first");
    }

    [Fact]
    public void AToolWithoutAList_OffersTheModelsTheRowsName_AndSaysSo_Spec058Req3_3()
    {
        var rows = RouteRow.ForRouting(Global);
        rows[1].UseRoute = true;
        rows[1].ProfileId = Claude.Id;
        rows[1].Model = "claude-row-model";
        var cut = RenderTable(rows);

        OptionValues(cut, "route-model-decomposition").Should().Contain(["claude-opus-5-5", "claude-row-model"]);
        Text(cut, "route-no-list-claude-subscription").Should().Be("No model list for Claude subscription yet — update it under Model lists");
        cut.FindAll("[data-testid^='route-unlisted-']").Should().BeEmpty("a tool without a list marks nothing (D6)");
    }

    [Fact]
    public void OnTheRepositoryPage_TheNoListHint_HasNoLinkTarget_Spec058Req3_3()
    {
        var rows = RouteRow.ForRepository(new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Review] = new(Claude.Id, "sonnet", "auto") });
        var cut = RenderTable(rows, Global);

        Text(cut, "route-no-list-claude-subscription").Should().Be("No model list for Claude subscription yet — update it");
    }

    [Fact]
    public void AModelNotOnTheList_IsMarked_AndShownAsTheSelectedCustomValue_Spec058Req4_1()
    {
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-9", "max", "sonnet") },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing), modelLists: [List(JobTemplateProviderType.Claude, "sonnet")]);

        Text(cut, "route-unlisted-decomposition").Should().Be("Not on Claude subscription's model list (updated 2026-11-28)");
        cut.FindAll("[data-testid='route-light-unlisted-decomposition']").Should().BeEmpty("sonnet is listed");
        cut.Find("[data-testid='route-model-decomposition']").GetAttribute("value").Should().Be("claude-opus-9");
        cut.Find("[data-testid='route-model-decomposition-custom']").GetAttribute("value").Should().Be("claude-opus-9");
        cut.FindAll("[data-testid='route-unlisted-default']").Should().BeEmpty("auto is always listed");
    }

    [Fact]
    public void ChoosingAListedModel_RemovesTheMark_Spec058Req4_1()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-9", "max") },
        });
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Claude, "sonnet")]);

        cut.Find("[data-testid='route-model-decomposition']").Change("sonnet");

        rows[3].Model.Should().Be("sonnet");
        cut.FindAll("[data-testid='route-unlisted-decomposition']").Should().BeEmpty();
    }

    [Fact]
    public void SwitchingClaudeToKiro_CarriesTheModelToKirosSpelling_Spec058Req4_3()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-sonnet-4-6", "max", "claude-haiku-4-5") },
        });
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4.6", "claude-haiku-4.5")]);

        cut.Find("[data-testid='route-profile-decomposition']").Change(Kiro.Id);

        rows[3].Model.Should().Be("claude-sonnet-4.6");
        rows[3].LightModel.Should().Be("claude-haiku-4.5");
        rows[3].Effort.Should().Be("max", "Kiro takes max");
        cut.FindAll("[data-testid='route-unlisted-decomposition']").Should().BeEmpty();
    }

    [Fact]
    public void SwitchingClaudeToOpenCode_WithoutAMatch_ResetsTheModelToAuto_Spec061D14()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-sonnet-4-6", "max") },
        });
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Opencode, "inferx/deepseek-v4.1")]);

        cut.Find("[data-testid='route-profile-decomposition']").Change(OpenCode.Id);

        rows[3].Model.Should().Be("auto");
        rows[3].Effort.Should().Be("auto", "the effort reset still happens (req 2.5)");
        cut.FindAll("[data-testid='route-unlisted-decomposition']").Should().BeEmpty();
    }

    [Fact]
    public void ChoosingCustom_ShowsTheTextField_AndItsValueBecomesTheModel_Spec058Req3_1()
    {
        var rows = RouteRow.ForRouting(Global);
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4.6")]);
        cut.FindAll("[data-testid='route-model-default-custom']").Should().BeEmpty("auto is an option");

        cut.Find("[data-testid='route-model-default']").Change(ModelPicker.CustomSentinel);
        cut.Find("[data-testid='route-model-default-custom']").Change("brand-new-model");

        rows[0].Model.Should().Be("brand-new-model");
    }

    [Fact]
    public void Unlisted_ListsTheRowsWhoseModelsAreNotOnTheirToolsList_Spec058Req4_2()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-9", "max") },
        });

        var unlisted = RouteTable.Unlisted(rows, Profiles, [List(JobTemplateProviderType.Claude, "sonnet")]);

        unlisted.Should().Equal(new CodingAgent.Pipeline.Services.UnlistedModel("Decomposition", "claude-subscription", "claude-opus-9"));
        RouteTable.ConfirmText(unlisted).Should().Be("1 model is not on their tool's list: Decomposition: claude-opus-9 (Claude subscription). Save anyway?");
    }

    [Fact]
    public void TheEffort_OffersWhatTheToolTakes_AndOpenCodeWithoutAListOnlyAuto()
    {
        var rows = RouteRow.ForRouting(Global);
        var cut = RenderTable(rows);

        cut.FindAll("[data-testid='route-effort-default'] option").Select(o => o.GetAttribute("value"))
            .Should().Equal("auto", "low", "medium", "high", "max");
        cut.FindAll("[data-testid='route-effort-decomposition'] option").Select(o => o.GetAttribute("value"))
            .Should().Equal("auto", "low", "medium", "high", "xhigh", "max");

        cut.Find("[data-testid='route-profile-decomposition']").Change(OpenCode.Id);

        rows[3].Effort.Should().Be("auto", "an OpenCode variant belongs to its model, and there is no list yet");
        OptionValues(cut, "route-effort-decomposition").Should().Equal("auto");
    }

    private const string Flash = "opencode-go/deepseek-v4.1-flash";
    private const string Pro = "opencode-go/deepseek-v4-pro";
    private const string Kimi = "opencode-go/kimi-k3";

    private static AgentModelList OpenCodeVariants() => new(JobTemplateProviderType.Opencode,
        [new AgentModelEntry(Flash, "DeepSeek V4.1 Flash", ["low", "high", "max"]), new AgentModelEntry(Pro, null, ["high", "max"]), new AgentModelEntry(Kimi, null)],
        Updated, "caa-models-2", null, null);

    private static List<RouteRow> OpenCodeTriage(string model, string effort, string lightModel = "", string lightEffort = "") =>
        RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Triage] = new(OpenCode.Id, model, effort, lightModel, lightEffort) },
        });

    [Fact]
    public void OpenCode_TheEffortOffersTheModelsVariants_FromTheList()
    {
        var cut = RenderTable(OpenCodeTriage(Flash, "high", Pro, "max"), modelLists: [OpenCodeVariants()]);

        OptionValues(cut, "route-effort-triage").Should().Equal("auto", "low", "high", "max");
        OptionValues(cut, "route-light-effort-triage").Should().Equal("", "auto", "high", "max");
    }

    [Fact]
    public void OpenCode_TheLightEffort_FollowsTheRoutesModel_WhenTheRowHasNoLightModel()
    {
        var cut = RenderTable(OpenCodeTriage(Pro, "max"), modelLists: [OpenCodeVariants()]);

        OptionValues(cut, "route-light-effort-triage").Should().Equal("", "auto", "high", "max");
    }

    [Fact]
    public void OpenCode_AModelChange_ResetsAVariantTheNewModelDoesNotName()
    {
        var rows = OpenCodeTriage(Flash, "low", "", "high");
        var cut = RenderTable(rows, modelLists: [OpenCodeVariants()]);

        cut.Find("[data-testid='route-model-triage']").Change(Pro);

        rows[4].Effort.Should().Be("auto", "deepseek-v4-pro has no low variant");
        rows[4].LightEffort.Should().Be("high", "the light effort follows the route's model, which has high");
        OptionValues(cut, "route-effort-triage").Should().Equal("auto", "high", "max");

        cut.Find("[data-testid='route-model-triage']").Change(Kimi);

        rows[4].LightEffort.Should().Be("", "kimi-k3 lists no variants");
    }

    [Fact]
    public void OpenCode_AModelChange_KeepsAVariantTheNewModelAlsoNames()
    {
        var rows = OpenCodeTriage(Flash, "max");
        var cut = RenderTable(rows, modelLists: [OpenCodeVariants()]);

        cut.Find("[data-testid='route-model-triage']").Change(Pro);

        rows[4].Effort.Should().Be("max");
    }

    [Fact]
    public void OpenCode_ASavedVariantTheListDoesNotName_IsShownAsAnExtraOption()
    {
        var cut = RenderTable(OpenCodeTriage("custom/model", "turbo"), modelLists: [OpenCodeVariants()]);

        OptionValues(cut, "route-effort-triage").Should().Equal("auto", "turbo");
        cut.Find("[data-testid='route-effort-triage']").GetAttribute("value").Should().Be("turbo");
    }

    [Fact]
    public void ProfileChange_ToOpenCode_KeepsAnEffortTheCarriedModelNames()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Triage] = new(Claude.Id, "deepseek-v4.1-flash", "high") },
        });
        var cut = RenderTable(rows, modelLists: [OpenCodeVariants()]);

        cut.Find("[data-testid='route-profile-triage']").Change(OpenCode.Id);

        rows[4].Model.Should().Be(Flash, "the model carries over to OpenCode's spelling");
        rows[4].Effort.Should().Be("high", "deepseek-v4.1-flash has a high variant");
    }

    [Fact]
    public void EveryProfile_IsOfferedOnEveryRow_Spec056()
    {
        var cut = RenderTable(RouteRow.ForRouting(Global));

        cut.FindAll("[data-testid='route-profile-default'] option").Select(o => o.TextContent).Should().Contain("Retired (Kiro)");
        cut.Markup.Should().NotContain("disabled)");
    }

    [Fact]
    public void ARowWhoseCredentialIsPaused_ShowsThePauseText_Spec056()
    {
        const string text = "Claude subscription paused — quota used up, since 2026-11-02 05:00 UTC";
        var routing = Global with { ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Triage] = new(Claude.Id, "auto", "auto") } };
        var cut = RenderTable(RouteRow.ForRouting(routing), paused: new Dictionary<string, string> { [AgentCredentials.ClaudeSubscription] = text });

        cut.Find("[data-testid='route-paused-triage']").TextContent.Should().Be(text);
        cut.FindAll("[data-testid='route-paused-default']").Should().BeEmpty();
    }

    [Fact]
    public void TheRows_RoundTripTheTable_AndADefaultRowWithoutProfileIsNoDefault()
    {
        RouteRow.ToRouting(RouteRow.ForRouting(Global)).Should().BeEquivalentTo(Global);

        RouteRow.ToRouting(RouteRow.ForRouting(new AgentRouting())).Default.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void RouteRow_ToRoute_BlankLightFields_AreNull(string blank)
    {
        var route = new RouteRow { ProfileId = Claude.Id, LightModel = blank, LightEffort = blank }.ToRoute();

        route.LightModel.Should().BeNull("a blank light model is unset");
        route.LightEffort.Should().BeNull("a blank light effort is unset");
        route.Should().Be(new AgentRoute(Claude.Id, "auto", "auto"));
    }

    [Fact]
    public void RouteRow_ToRoute_TrimsTheLightModel_AndKeepsAnAutoLightEffort()
    {
        var route = new RouteRow { ProfileId = Claude.Id, LightModel = $"  {LightModel}  ", LightEffort = "auto" }.ToRoute();

        route.LightModel.Should().Be(LightModel);
        route.LightEffort.Should().Be("auto", "auto is a value of the light tier, not unset");
    }

    [Fact]
    public void RouteRow_RoundTrip_KeepsLightFields()
    {
        var routing = new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "high", LightModel, "medium"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Decomposition] = ClaudeWithLight,
                [WorkItemTaskType.Triage] = new(Claude.Id, "claude-opus-5-5", "max"),
            },
        };

        var table = RouteRow.ToRouting(RouteRow.ForRouting(routing));
        var repository = RouteRow.ToRepositoryRoutes(RouteRow.ForRepository(routing.ByTaskType));

        table.Should().BeEquivalentTo(routing);
        repository.Should().BeEquivalentTo(routing.ByTaskType);
        table.Default!.Should().Be(new AgentRoute(Kiro.Id, "auto", "high", LightModel, "medium"));
        repository[WorkItemTaskType.Triage].Should().Be(new AgentRoute(Claude.Id, "claude-opus-5-5", "max"), "an unset light tier stays null, not empty");
    }

    [Fact]
    public void LightEffort_OffersTheToolsEfforts_AndForOpenCodeWithoutAListOnlyAuto()
    {
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Decomposition] = ClaudeWithLight,
                [WorkItemTaskType.Triage] = new(OpenCode.Id, "auto", "auto"),
            },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing));

        OptionValues(cut, "route-light-effort-triage").Should().Equal("", "auto");
        OptionValues(cut, "route-light-model-triage").Should().Equal(OptionValues(cut, "route-model-triage").Prepend(""),
            "the light model offers the row's models after 'same as above'");
        cut.FindAll("[data-testid='route-light-effort-default'] option").Select(o => o.GetAttribute("value"))
            .Should().Equal("", "auto", "low", "medium", "high", "max");
        cut.FindAll("[data-testid='route-light-effort-decomposition'] option").Select(o => o.GetAttribute("value"))
            .Should().Equal("", "auto", "low", "medium", "high", "xhigh", "max");
        cut.FindAll("[data-testid='route-light-hint']").Should().BeEmpty("the hint moved into the Light models switch");
    }

    public static TheoryData<string, string, string> LightEffortsOnAProfileChange() => new()
    {
        { "xhigh", Kiro.Id, "" },
        { "low", Kiro.Id, "low" },
        { "auto", Kiro.Id, "auto" },
        { "", Kiro.Id, "" },
        { "low", OpenCode.Id, "" },
    };

    [Theory]
    [MemberData(nameof(LightEffortsOnAProfileChange))]
    public void ProfileChange_ClearsALightEffortTheToolDoesNotTake(string lightEffort, string newProfileId, string expected)
    {
        var rows = RouteRow.ForRouting(Global);
        rows[3].LightModel = LightModel;
        var cut = RenderTable(rows);

        cut.Find("[data-testid='route-light-effort-decomposition']").Change(lightEffort);
        rows[3].LightEffort.Should().Be(lightEffort);
        cut.Find("[data-testid='route-profile-decomposition']").Change(newProfileId);

        rows[3].LightEffort.Should().Be(expected);
        rows[3].LightModel.Should().Be(LightModel, "a model does not depend on the tool's efforts");
    }

    [Fact]
    public void UseForAll_CopiesLightFields()
    {
        var rows = RouteRow.ForRepository(new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Review] = new(Claude.Id, "claude-opus-5-5", "high"),
            [WorkItemTaskType.Triage] = new(Kiro.Id, "auto", "low", "claude-sonnet-4", "max"),
        });
        var cut = RenderTable(rows, Global);
        cut.Find("[data-testid='route-light-model-review']").Change($"  {LightModel} ");
        cut.Find("[data-testid='route-light-effort-review']").Change("low");

        cut.Find("[data-testid='route-use-for-all-review']").Click();

        RouteRow.ToRepositoryRoutes(rows).Should().HaveCount(5).And.AllSatisfy(r => r.Value.Should().Be(new AgentRoute(Claude.Id, "claude-opus-5-5", "high", LightModel, "low")));

        cut.Find("[data-testid='route-light-model-review']").Change("");
        cut.Find("[data-testid='route-light-effort-review']").Change("");
        cut.Find("[data-testid='route-use-for-all-review']").Click();

        RouteRow.ToRepositoryRoutes(rows).Should().HaveCount(5).And.AllSatisfy(r => r.Value.Should().Be(new AgentRoute(Claude.Id, "claude-opus-5-5", "high")));
    }

    [Fact]
    public void SetRoute_CopiesTheInheritedLightFields()
    {
        var inherited = Global with { ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = ClaudeWithLight } };
        var rows = RouteRow.ForRepository(null);
        var cut = RenderTable(rows, inherited);

        cut.Find("[data-testid='route-set-decomposition']").Click();

        rows[2].Should().BeEquivalentTo(new { UseRoute = true, ProfileId = Claude.Id, LightModel, LightEffort = "low" });
        cut.Find("[data-testid='route-light-model-decomposition']").GetAttribute("value").Should().Be(LightModel);
        cut.Find("[data-testid='route-light-effort-decomposition']").GetAttribute("value").Should().Be("low");
    }

    [Fact]
    public void SetRoute_ReplacesTheLightFieldsARowHeldBefore_WhenTheInheritedRouteHasNone()
    {
        var rows = RouteRow.ForRepository(null);
        var cut = RenderTable(rows, Global);
        cut.Find("[data-testid='route-set-implementation']").Click();
        cut.Find("[data-testid='route-light-model-implementation']").Change(LightModel);
        cut.Find("[data-testid='route-light-effort-implementation']").Change("low");
        rows[0].Should().BeEquivalentTo(new { LightModel, LightEffort = "low" });
        cut.Find("[data-testid='route-inherit-button-implementation']").Click();

        cut.Find("[data-testid='route-set-implementation']").Click();

        rows[0].Should().BeEquivalentTo(new { UseRoute = true, ProfileId = Kiro.Id, LightModel = "", LightEffort = "" });
        cut.Find("[data-testid='route-light-model-implementation']").GetAttribute("value").Should().BeNullOrEmpty();
        cut.Find("[data-testid='route-light-effort-implementation']").GetAttribute("value").Should().BeNullOrEmpty();
    }

    [Fact]
    public void SetRoute_OnTheRoutingPage_CopiesTheDefaultRowsLightFields()
    {
        var rows = RouteRow.ForRouting(new AgentRouting { Default = new AgentRoute(Kiro.Id, "auto", "high", LightModel, "low") });
        var cut = RenderTable(rows);

        cut.Find("[data-testid='route-set-review']").Click();

        rows[2].Should().BeEquivalentTo(new { UseRoute = true, ProfileId = Kiro.Id, LightModel, LightEffort = "low" });
    }

    [Fact]
    public void AProfileChange_ResetsAnUnlistedModelToAuto_AndClosesCustom_Spec061D14()
    {
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-9", "max", "claude-haiku-9"),
            },
        };
        var rows = RouteRow.ForRouting(routing);
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4.6")]);
        cut.Find("[data-testid='route-model-decomposition']").Change(ModelPicker.CustomSentinel);
        cut.FindAll("[data-testid='route-model-decomposition-custom']").Should().ContainSingle();
        cut.Find("[data-testid='route-profile-decomposition']").Change(Kiro.Id);

        rows[3].Model.Should().Be("auto");
        rows[3].LightModel.Should().Be("");
        cut.FindAll("[data-testid='route-model-decomposition-custom']").Should().BeEmpty();
    }

    [Fact]
    public void AProfileChange_KeepsTheModel_WhenTheNewListIsEmpty_Spec061S8()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-9", "max") },
        });
        var cut = RenderTable(rows);

        cut.Find("[data-testid='route-profile-decomposition']").Change(OpenCode.Id);

        rows[3].Model.Should().Be("claude-opus-9");
    }

    [Theory]
    [InlineData("claude-opus-9", "auto")]
    [InlineData("claude-sonnet-5-5", "claude-sonnet-5-5")]
    public void AProfileChange_FromSubscriptionToApiKey_UsesTheKeysList_Spec061S8(string model, string expected)
    {
        var claudeKey = new UiRoutingProfile("p-claude-key", "Claude key", JobTemplateProviderType.Claude, "claude,dotnet")
        {
            BaseCredential = AgentCredentials.ClaudeApiKey,
        };
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Claude.Id, model, "max") },
        });
        var list = List(JobTemplateProviderType.Claude, "claude-sonnet-5-5") with { Credential = AgentCredentials.ClaudeApiKey };
        var cut = RenderTable(rows, modelLists: [list], profiles: [Kiro, Claude, OpenCode, Retired, claudeKey]);

        cut.Find("[data-testid='route-profile-decomposition']").Change("p-claude-key");

        rows[3].Model.Should().Be(expected);
    }

    [Fact]
    public void AnOpenCodeRow_IsPausedOnlyByItsOwnBackend_Spec061Req2_1()
    {
        const string text = "OpenCode · commandcode paused — quota used up, since 2026-12-18 15:00 UTC";
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Triage] = new(OpenCode.Id, "commandcode/deepseek/deepseek-v4.1-flash", "auto"),
                [WorkItemTaskType.Decomposition] = new(OpenCode.Id, "inferx/deepseek-v4.1", "auto"),
            },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing),
            paused: new Dictionary<string, string> { ["opencode:commandcode"] = text });

        cut.Find("[data-testid='route-paused-triage']").TextContent.Should().Be(text);
        cut.FindAll("[data-testid='route-paused-decomposition']").Should().BeEmpty();
    }

    [Fact]
    public void APausedLightModelBackend_MarksTheRow_Spec061Req2_2()
    {
        const string text = "OpenCode · commandcode paused — quota used up, since 2026-12-18 15:00 UTC";
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Triage] = new(OpenCode.Id, "inferx/deepseek-v4.1", "auto", "commandcode/deepseek/deepseek-v4.1-flash"),
            },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing),
            paused: new Dictionary<string, string> { ["opencode:commandcode"] = text });

        cut.Find("[data-testid='route-paused-triage']").TextContent.Should().Be(text);
    }

    [Fact]
    public void AFallbackRoute_NamesItsModelsForAListWithoutAStoredList_Spec061Req6_1()
    {
        var inherited = new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "auto", Fallback: new AgentRoute(Claude.Id, "fallback-model", "auto", "fallback-light")),
        };
        var rows = RouteRow.ForRepository(new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Review] = new(Claude.Id, "auto", "auto") });
        var cut = RenderTable(rows, inherited);

        OptionValues(cut, "route-model-review").Should().Equal("auto", "fallback-model", "fallback-light", ModelPicker.CustomSentinel);
        OptionValues(cut, "route-light-model-review").Should().Equal("", "auto", "fallback-model", "fallback-light", ModelPicker.CustomSentinel);
    }

    [Fact]
    public void ARowsFallback_NamesItsModelsForAListWithoutAStoredList_Spec061Req6_1()
    {
        var routing = new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "auto"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Review] = new(Claude.Id, "auto", "auto",
                    Fallback: new AgentRoute(Claude.Id, "row-fallback-model", "auto", "row-fallback-light")),
            },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing));

        OptionValues(cut, "route-model-review").Should().Equal(
            "auto", "row-fallback-model", "row-fallback-light", ModelPicker.CustomSentinel);
        OptionValues(cut, "route-light-model-review").Should().Equal(
            "", "auto", "row-fallback-model", "row-fallback-light", ModelPicker.CustomSentinel);
    }

    [Theory]
    [InlineData("p-retired")]
    [InlineData("")]
    public void AProfileChange_WithinTheSameListKeyOrToAnUnknownProfile_KeepsTheModel_Spec061D14(string newProfileId)
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = new(Kiro.Id, "claude-opus-9", "max") },
        });
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4.6")]);

        cut.Find("[data-testid='route-profile-decomposition']").Change(newProfileId);

        rows[3].Model.Should().Be("claude-opus-9");
    }

    [Fact]
    public void ARowWithABlankModel_IsStillMarkedPaused_ByItsBaseCredential_Spec061Req2_2()
    {
        const string text = "Claude subscription paused — quota used up, since 2026-11-02 05:00 UTC";
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Triage] = new(Claude.Id, "", "auto") },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing),
            paused: new Dictionary<string, string> { [AgentCredentials.ClaudeSubscription] = text });

        cut.Find("[data-testid='route-paused-triage']").TextContent.Should().Be(text);
    }

    [Fact]
    public void TwoClaudeLists_AreLookedUpByTheProfilesCredential_Spec061Req6_1()
    {
        var claudeKey = new UiRoutingProfile("p-claude-key", "Claude key", JobTemplateProviderType.Claude, "claude,dotnet")
        {
            BaseCredential = AgentCredentials.ClaudeApiKey,
        };
        var claudeSubscriptionList = List(JobTemplateProviderType.Claude, "sub-model") with { Credential = AgentCredentials.ClaudeSubscription };
        var claudeApiKeyList = List(JobTemplateProviderType.Claude, "key-model") with { Credential = AgentCredentials.ClaudeApiKey };
        var profiles = new List<UiRoutingProfile> { Kiro, Claude, OpenCode, Retired, claudeKey };
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-9", "auto"),
                [WorkItemTaskType.Triage] = new(claudeKey.Id, "claude-opus-9", "auto"),
            },
        });
        var cut = RenderTable(rows, modelLists: [claudeSubscriptionList, claudeApiKeyList], profiles: profiles);

        OptionValues(cut, "route-model-decomposition").Should().Equal("auto", "sub-model", "claude-opus-9", ModelPicker.CustomSentinel);
        OptionValues(cut, "route-model-triage").Should().Equal("auto", "key-model", "claude-opus-9", ModelPicker.CustomSentinel);
        Text(cut, "route-unlisted-decomposition").Should().Be("Not on Claude subscription's model list (updated 2026-11-28)");
        Text(cut, "route-unlisted-triage").Should().Be("Not on Claude API key's model list (updated 2026-11-28)");
        RouteTable.Unlisted(rows, profiles, [claudeSubscriptionList, claudeApiKeyList]).Should().Equal(
            new CodingAgent.Pipeline.Services.UnlistedModel("Decomposition", "claude-subscription", "claude-opus-9"),
            new CodingAgent.Pipeline.Services.UnlistedModel("Triage", "claude-api-key", "claude-opus-9"));

        var noLists = RenderTable(rows, profiles: profiles);

        Text(noLists, "route-no-list-claude-subscription").Should().Be("No model list for Claude subscription yet — update it under Model lists");
        Text(noLists, "route-no-list-claude-api-key").Should().Be("No model list for Claude API key yet — update it under Model lists");
    }

    // Spec 061 req 1.2, 5.2: the switch hides the fallback rows; the fallback fields stay in the table.
    [Fact]
    public void TheFallbackRows_AreHidden_WhileTheSwitchIsOff_Spec061Req1_2()
    {
        var routing = Global with
        {
            Default = Global.Default! with { Fallback = new AgentRoute(OpenCode.Id, "auto", "auto") },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing));

        cut.FindAll("[data-testid^='route-fallback-row-']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-no-list-opencode']").Should().BeEmpty("the fallback's list key is hidden with the switch");
    }

    [Fact]
    public void TheFallbackProfile_OffersNoneFirst_AndNoneHidesTheOtherFields_Spec061D2()
    {
        var rows = RouteRow.ForRouting(Global);
        var cut = RenderTable(rows, showFallback: true);

        var profileOptions = cut.FindAll("[data-testid='route-fallback-profile-default'] option");
        profileOptions.First().GetAttribute("value").Should().Be("");
        profileOptions.First().TextContent.Trim().Should().Be("None");
        cut.FindAll("[data-testid='route-fallback-model-default']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-fallback-effort-default']").Should().BeEmpty();

        cut.Find("[data-testid='route-fallback-profile-default']").Change(OpenCode.Id);
        cut.FindAll("[data-testid='route-fallback-model-default']").Should().ContainSingle();
        cut.FindAll("[data-testid='route-fallback-effort-default']").Should().ContainSingle();
        cut.Find("[data-testid='route-no-list-opencode']").TextContent.Should()
            .Be("No model list for OpenCode yet — update it under Model lists");

        rows[0].FallbackModel = "model-before-none";
        rows[0].FallbackEffort = "high";
        rows[0].FallbackLightModel = "light-before-none";
        rows[0].FallbackLightEffort = "low";
        cut.Find("[data-testid='route-fallback-profile-default']").Change("");
        cut.FindAll("[data-testid='route-fallback-model-default']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-fallback-effort-default']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-no-list-opencode']").Should().BeEmpty();
        rows[0].FallbackProfileId.Should().Be("");
        rows[0].FallbackModel.Should().Be("auto");
        rows[0].FallbackEffort.Should().Be("auto");
        rows[0].FallbackLightModel.Should().Be("");
        rows[0].FallbackLightEffort.Should().Be("");
    }

    [Fact]
    public void ARowThatUsesDefault_HasNoFallbackRow_Spec061Req5_3()
    {
        var cut = RenderTable(RouteRow.ForRouting(Global), showFallback: true);

        cut.FindAll("[data-testid='route-fallback-row-review']").Should().BeEmpty();
    }

    [Fact]
    public void TheLightSwitchOff_HidesTheLightFields_AndKeepsTheirValues_Spec061Req1_2()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Decomposition] = ClaudeWithLight },
        });
        var cut = RenderTable(rows, showLight: false);

        cut.FindAll("[data-testid='route-light-model-decomposition']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-light-effort-decomposition']").Should().BeEmpty();
        rows[3].ToRoute().LightModel.Should().Be(LightModel);
        rows[3].ToRoute().LightEffort.Should().Be("low");
    }

    private static IReadOnlyList<RouteRow> OneRouteWithAFallback() => RouteRow.ForRouting(new AgentRouting
    {
        Default = new AgentRoute(Kiro.Id, "auto", "high", Fallback: new AgentRoute(Claude.Id, "auto", "auto")),
    });

    [Fact]
    public void LightFields_HaveCaptions()
    {
        var cut = RenderTable(OneRouteWithAFallback(), showFallback: true);

        foreach (var (testId, caption) in new[]
        {
            ("route-light-model-default", "Light model"),
            ("route-light-effort-default", "Light effort"),
            ("route-fallback-light-model-default", "Light model"),
            ("route-fallback-light-effort-default", "Light effort"),
        })
        {
            var before = cut.Find($"[data-testid='{testId}']").PreviousElementSibling!;
            before.TextContent.Should().Be(caption, "it names {0}", testId);
            before.ClassList.Should().Contain("route-light-label", "the style of the caption of {0} hangs on it", testId);
        }
    }

    [Fact]
    public void WithoutLightModels_ThereAreNoCaptions()
    {
        var cut = RenderTable(OneRouteWithAFallback(), showLight: false, showFallback: true);

        cut.FindAll("[data-testid='route-model-default']").Should().ContainSingle("the route row has to render for the check below to mean anything");
        cut.FindAll("[data-testid='route-fallback-model-default']").Should().ContainSingle("the fallback row has to render for the check below to mean anything");
        cut.FindAll(".route-light-label").Should().BeEmpty();
    }

    [Fact]
    public void AProfileChangeWhileLightIsHidden_KeepsTheLightFields_Spec061Req1_2()
    {
        var rows = RouteRow.ForRouting(Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-5-5", "xhigh", LightModel, "xhigh"),
            },
        });
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4.6")], showLight: false);

        cut.Find("[data-testid='route-profile-decomposition']").Change(Kiro.Id);

        rows[3].Model.Should().Be("auto");
        rows[3].Effort.Should().Be("auto");
        rows[3].LightModel.Should().Be(LightModel);
        rows[3].LightEffort.Should().Be("xhigh");
    }

    [Fact]
    public void RouteRow_RoundTrip_KeepsTheFallback_Spec061Req1_1()
    {
        var routing = new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "auto", Fallback: new AgentRoute(OpenCode.Id, "inferx/deepseek-v4.1", "auto", "inferx/deepseek-v4.1-flash", "low")),
        };

        RouteRow.ToRouting(RouteRow.ForRouting(routing)).Default.Should().Be(routing.Default);
    }

    [Fact]
    public void UseForAll_CopiesTheFallback_Spec061Req1_5()
    {
        var fallback = new AgentRoute(OpenCode.Id, "inferx/deepseek-v4.1", "auto", "inferx/deepseek-v4.1-flash", "low");
        var rows = RouteRow.ForRepository(new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Review] = new(Claude.Id, "claude-opus-5-5", "high", Fallback: fallback),
        });
        var cut = RenderTable(rows, Global, showFallback: true);

        cut.Find("[data-testid='route-use-for-all-review']").Click();

        RouteRow.ToRepositoryRoutes(rows).Should().HaveCount(5)
            .And.AllSatisfy(r => r.Value.Should().Be(new AgentRoute(Claude.Id, "claude-opus-5-5", "high", Fallback: fallback)));
    }

    [Fact]
    public void SetRoute_CopiesTheInheritedFallback_Spec061Req1_5()
    {
        var fallback = new AgentRoute(OpenCode.Id, "inferx/deepseek-v4.1", "auto", "inferx/deepseek-v4.1-flash", "low");
        var inherited = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Decomposition] = new(Claude.Id, "claude-opus-5-5", "high", Fallback: fallback),
            },
        };
        var rows = RouteRow.ForRepository(null);
        var cut = RenderTable(rows, inherited, modelLists: [List(JobTemplateProviderType.Opencode, "other-model")], showFallback: true);

        cut.Find("[data-testid='route-set-decomposition']").Click();

        rows[2].Should().BeEquivalentTo(new
        {
            UseRoute = true,
            ProfileId = Claude.Id,
            FallbackProfileId = OpenCode.Id,
            FallbackModel = "inferx/deepseek-v4.1",
            FallbackEffort = "auto",
            FallbackLightModel = "inferx/deepseek-v4.1-flash",
            FallbackLightEffort = "low",
        });
        cut.Find("[data-testid='route-fallback-profile-decomposition']").GetAttribute("value").Should().Be(OpenCode.Id);
        cut.Find("[data-testid='route-fallback-model-decomposition']").GetAttribute("value").Should().Be("inferx/deepseek-v4.1");
        cut.Find("[data-testid='route-fallback-light-model-decomposition']").GetAttribute("value").Should().Be("inferx/deepseek-v4.1-flash");
        cut.Find("[data-testid='route-fallback-light-effort-decomposition']").GetAttribute("value").Should().Be("low");
        Text(cut, "route-fallback-unlisted-decomposition").Should().Be("Not on OpenCode's model list (updated 2026-11-28)");
        Text(cut, "route-fallback-light-unlisted-decomposition").Should().Be("Not on OpenCode's model list (updated 2026-11-28)");
    }

    [Fact]
    public void AFallbackProfileChange_ResetsAnUnlistedModelToAuto_Spec061D14()
    {
        var routing = new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "auto",
                Fallback: new AgentRoute(Claude.Id, "claude-opus-9", "xhigh", "claude-haiku-4-5", "xhigh")),
        };
        var rows = RouteRow.ForRouting(routing);
        var cut = RenderTable(rows, modelLists: [List(JobTemplateProviderType.Kiro, "claude-sonnet-4.6")], showFallback: true);

        cut.Find("[data-testid='route-fallback-profile-default']").Change(Kiro.Id);

        rows[0].FallbackModel.Should().Be("auto");
        rows[0].FallbackEffort.Should().Be("auto");
        rows[0].FallbackLightModel.Should().Be("");
        rows[0].FallbackLightEffort.Should().Be("");

        rows[0].FallbackEffort = "xhigh";
        rows[0].FallbackLightEffort = "xhigh";
        cut.Find("[data-testid='route-fallback-model-default']").Change("claude-sonnet-4.6");
        rows[0].FallbackModel.Should().Be("claude-sonnet-4.6");
        rows[0].FallbackEffort.Should().Be("auto");
        rows[0].FallbackLightEffort.Should().Be("");
    }

    [Fact]
    public void APausedFallbackCredential_IsShownUnderTheFallbackProfile_Spec061Req5_4()
    {
        var claudeKey = new UiRoutingProfile("p-claude-key", "Claude key", JobTemplateProviderType.Claude, "claude,dotnet")
        {
            BaseCredential = AgentCredentials.ClaudeApiKey,
        };
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Triage] = new AgentRoute(Kiro.Id, "auto", "auto", Fallback: new AgentRoute(claudeKey.Id, "auto", "auto")),
            },
        };
        const string text = "Claude API key paused — paused by an operator, since 2026-12-18 15:05 UTC";
        var cut = RenderTable(RouteRow.ForRouting(routing),
            profiles: [Kiro, Claude, OpenCode, Retired, claudeKey],
            paused: new Dictionary<string, string> { [AgentCredentials.ClaudeApiKey] = text },
            showFallback: true);

        Text(cut, "route-fallback-paused-triage").Should().Be(text);
        cut.FindAll("[data-testid='route-paused-triage']").Should().BeEmpty();
    }

    [Fact]
    public void APausedLightModel_IsNotShown_WhileLightIsHidden_Spec061Req1_2()
    {
        const string text = "OpenCode · commandcode paused — quota used up, since 2026-12-18 15:00 UTC";
        var routing = Global with
        {
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Triage] = new(OpenCode.Id, "inferx/deepseek-v4.1", "auto", "commandcode/deepseek/deepseek-v4.1-flash"),
            },
        };
        var cut = RenderTable(RouteRow.ForRouting(routing),
            paused: new Dictionary<string, string> { ["opencode:commandcode"] = text },
            showLight: false);

        cut.FindAll("[data-testid='route-paused-triage']").Should().BeEmpty();
    }

    [Fact]
    public void AFallbackProfileChangeWhileLightIsHidden_KeepsTheFallbacksLightFields_Spec061Req1_2()
    {
        var routing = new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "auto",
                Fallback: new AgentRoute(Claude.Id, "auto", "auto", "fallback-light", "low")),
        };
        var rows = RouteRow.ForRouting(routing);
        var cut = RenderTable(rows,
            modelLists: [List(JobTemplateProviderType.Opencode, "other-model")],
            showFallback: true, showLight: false);

        cut.Find("[data-testid='route-fallback-profile-default']").Change(OpenCode.Id);

        rows[0].FallbackProfileId.Should().Be(OpenCode.Id);
        rows[0].FallbackLightModel.Should().Be("fallback-light");
        rows[0].FallbackLightEffort.Should().Be("low");
        cut.FindAll("[data-testid='route-fallback-light-model-default']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-fallback-light-effort-default']").Should().BeEmpty();
    }
}
