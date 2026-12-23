using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Spec 053 req 2.1–2.8: the Routing page edits the global routing table, says that a change applies at the next
/// dispatch and shows the API's refusal line by line. Spec 058 req 2.1, 4.2, DD8: the Model lists card updates
/// each tool's list (one cancellation per tool), and a save with models not on their tool's list asks first.
/// </summary>
public class AgentRoutingSectionComponentTests : BunitContext
{
    private static readonly UiRoutingProfile Kiro = new("p-kiro", "Kiro dotnet", JobTemplateProviderType.Kiro, "dotnet,kiro");
    private static readonly UiRoutingProfile Claude = new("p-claude", "Claude", JobTemplateProviderType.Claude, "claude");
    private static readonly DateTimeOffset Updated = DateTimeOffset.UtcNow.AddDays(-3);

    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Mock<IUiModelListClient> _modelLists = new();
    private readonly List<(string Message, bool IsError)> _statuses = [];
    private AgentRouting? _saved;
    private PipelineConfiguration _config = new() { ModelFetchTimeoutSeconds = 120 };
    private UiAgentRoutingPage _page = new(new AgentRouting { Default = new AgentRoute(Kiro.Id, "auto", "auto") }, [Kiro], []);

    public AgentRoutingSectionComponentTests()
    {
        _settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _page);
        _settings.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _config);
        _settings.Setup(s => s.SaveAgentRoutingAsync(It.IsAny<AgentRouting>(), It.IsAny<CancellationToken>()))
            .Callback<AgentRouting, CancellationToken>((r, _) => _saved = r)
            .Returns(Task.CompletedTask);
        _settings.Setup(s => s.UpdatePipelineConfigAsync(It.IsAny<Func<PipelineConfiguration, PipelineConfiguration>>(), It.IsAny<CancellationToken>()))
            .Callback<Func<PipelineConfiguration, PipelineConfiguration>, CancellationToken>((transform, _) => _config = transform(_config))
            .Returns(Task.CompletedTask);
    }

    private static AgentModelList List(string tool, params string[] names) =>
        new(tool, names.Select(n => new AgentModelEntry(n, null)).ToList(), Updated, "caa-models-1", null, null);

    private void UseTemplatesAndLists(params AgentModelList[] lists) =>
        _page = new UiAgentRoutingPage(
            new AgentRouting { Default = new AgentRoute(Claude.Id, "claude-opus-9", "auto") }, [Kiro, Claude],
            [new UiJobTemplate("dotnet,kiro", "kiro"), new UiJobTemplate("claude", "claude"), new UiJobTemplate("claude,python", "claude")])
        {
            ModelLists = lists,
        };

    private IRenderedComponent<AgentRoutingSection> RenderSection() =>
        Render<AgentRoutingSection>(p => p
            .Add(s => s.SettingsClient, _settings.Object)
            .Add(s => s.ModelListClient, _modelLists.Object)
            .Add(s => s.OnShowStatus, (ValueTuple<string, bool> s) => _statuses.Add(s)));

    [Fact]
    public void ThePage_SaysThatAChangeAppliesToQueuedWorkAtItsNextDispatch_Spec056()
    {
        var cut = RenderSection();

        cut.Find("[data-testid='routing-applies-note']").TextContent.Should().Contain("Changes apply at the next dispatch; running work keeps its route.");
        cut.FindAll("[data-testid='route-table'] tbody tr").Should().HaveCount(6);
    }

    [Fact]
    public void Save_SendsTheEditedTable()
    {
        var cut = RenderSection();
        cut.Find("[data-testid='route-set-triage']").Click();
        cut.Find("[data-testid='route-model-triage']").Change("claude-sonnet-4");

        cut.Find("[data-testid='routing-save']").Click();

        _saved.Should().BeEquivalentTo(new AgentRouting
        {
            Default = new AgentRoute(Kiro.Id, "auto", "auto"),
            ByTaskType = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Triage] = new(Kiro.Id, "claude-sonnet-4", "auto") },
        });
        _statuses.Should().ContainSingle(s => !s.IsError);
        _settings.Verify(s => s.UpdatePipelineConfigAsync(It.IsAny<Func<PipelineConfiguration, PipelineConfiguration>>(), It.IsAny<CancellationToken>()),
            Times.Never, "the timeout did not change");
    }

    [Fact]
    public void Save_SaysThatItAppliesAtTheNextDispatch()
    {
        var cut = RenderSection();

        cut.Find("[data-testid='routing-save']").Click();

        _statuses.Should().Equal(("Routing saved. It applies at the next dispatch; running work keeps its route.", false));
    }

    [Fact]
    public void ARefusedSave_ShowsTheApisLines()
    {
        _settings.Setup(s => s.SaveAgentRoutingAsync(It.IsAny<AgentRouting>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Decomposition: model is required (auto lets the tool choose)\nTriage: OpenCode has no effort setting; use auto"));
        var cut = RenderSection();

        cut.Find("[data-testid='routing-save']").Click();

        cut.Find("[data-testid='routing-save-error']").TextContent.Should()
            .Be("Decomposition: model is required (auto lets the tool choose)\nTriage: OpenCode has no effort setting; use auto");
    }

    private const string SectionLandmarks =
        "[data-testid='routing-switches'], [data-testid='route-table'], [data-testid='routing-save-error'], [data-testid='routing-save'], "
        + "[data-testid='model-lists-section'], [data-testid='model-lists-table'], [data-setting='ModelFetchTimeoutSeconds'], "
        + "[data-testid='model-lists-save']";

    // The landmarks of the section in document order; querying one selector list returns them in that order.
    private static IReadOnlyList<string> LandmarkNames(IRenderedComponent<AgentRoutingSection> cut) =>
        cut.FindAll(SectionLandmarks)
            .Select(e => e.GetAttribute("data-testid") ?? e.GetAttribute("data-setting") ?? e.LocalName)
            .ToList();

    [Fact]
    public void TheLightHint_LeadsTheTable_AndModelListsIsACardOfItsOwnBelowTheRoutingSave_Spec058Req2_1()
    {
        var cut = RenderSection();

        LandmarkNames(cut).Should().Equal(
            "routing-switches", "route-table", "routing-save",
            "model-lists-section", "model-lists-table", "ModelFetchTimeoutSeconds", "model-lists-save");
        cut.Find("[data-testid='model-lists-section']").ParentElement!.GetAttribute("data-testid")
            .Should().NotBe("agent-routing-section", "Model lists is its own card, not part of the routing card");
    }

    [Fact]
    public void ARefusedSave_ShowsItsErrorBetweenTheTableAndSave()
    {
        _settings.Setup(s => s.SaveAgentRoutingAsync(It.IsAny<AgentRouting>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Triage: OpenCode has no effort setting; use auto"));
        var cut = RenderSection();

        cut.Find("[data-testid='routing-save']").Click();

        LandmarkNames(cut).Take(4).Should().Equal("routing-switches", "route-table", "routing-save-error", "routing-save");
    }

    [Fact]
    public void TheFetchTimeout_IsSavedByTheModelListsSave_NotByTheRoutingSave()
    {
        var cut = RenderSection();
        cut.Find("[data-setting='ModelFetchTimeoutSeconds'] input").Change(300);

        cut.Find("[data-testid='routing-save']").Click();
        _config.ModelFetchTimeoutSeconds.Should().Be(120, "the routing Save saves the routing only");

        cut.Find("[data-testid='model-lists-save']").Click();
        _config.ModelFetchTimeoutSeconds.Should().Be(300);
        cut.Find("[data-testid='model-lists-save']").HasAttribute("disabled").Should().BeTrue("nothing is left to save");
    }

    [Fact]
    public void TheHints_NameTheRealCredentialKey_AndTheWaitCap_Spec058F8()
    {
        var cut = RenderSection();

        cut.Find("[data-testid='model-lists-hint']").TextContent.Trim().Should().Be("Fetched per credential on demand and stored in the database.");
        cut.Find("[data-setting='ModelFetchTimeoutSeconds'] .form-hint").TextContent.Should()
            .Contain("The API waits at most 200 s for the pod. A Kiro update needs a free credential PVC (credentialPools.kiro).");
    }

    // ── Model lists card (req 2.1) ─────────────────────────────────────────

    [Fact]
    public void TheCard_HasOneRowPerToolWithAJobTemplate_WithCountAndUpdateTime_Spec058Req2_1()
    {
        UseTemplatesAndLists(List("claude", "sonnet", "opus"));
        var cut = RenderSection();

        cut.FindAll("[data-testid^='model-list-row-']").Select(r => r.GetAttribute("data-testid"))
            .Should().Equal("model-list-row-kiro", "model-list-row-claude-subscription");
        cut.Find("[data-testid='model-list-count-claude-subscription']").TextContent.Should().Be("2 models");
        cut.Find("[data-testid='model-list-row-claude-subscription']").TextContent.Should().Contain("updated 3d ago");
        cut.Find("[data-testid='model-list-count-kiro']").TextContent.Should().Be("no list");
        cut.Find("[data-testid='model-list-row-kiro']").TextContent.Should().Contain("never updated");
    }

    [Fact]
    public void ASuccessfulUpdate_ReplacesTheRowsListAndCount_Spec058Req2_1()
    {
        UseTemplatesAndLists();
        _modelLists.Setup(m => m.UpdateAsync("kiro", It.IsAny<CancellationToken>()))
            .ReturnsAsync((List("kiro", "claude-sonnet-4.6", "claude-opus-4.6", "auto-x"), (string?)null));
        var cut = RenderSection();

        cut.Find("[data-testid='model-list-update-kiro']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='model-list-count-kiro']").TextContent.Should().Be("3 models"), TimeSpan.FromSeconds(5));
        _statuses.Should().Contain(("3 models for Kiro.", false));
    }

    [Fact]
    public void AFailedUpdate_ShowsTheStoredError_AndKeepsTheList_Spec058Req2_8()
    {
        const string error = "The model-fetch pod could not be scheduled: 0/3 nodes are available.";
        UseTemplatesAndLists(List("claude", "sonnet"));
        _modelLists.Setup(m => m.UpdateAsync("claude-subscription", It.IsAny<CancellationToken>()))
            .Callback(() => UseTemplatesAndLists(List("claude", "sonnet") with { LastError = error, LastErrorAt = Updated.AddHours(1) }))
            .ReturnsAsync(((AgentModelList?)null, error));
        var cut = RenderSection();

        cut.Find("[data-testid='model-list-update-claude-subscription']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='model-list-error-claude-subscription']").TextContent.Should()
            .Be("Last update failed: The model-fetch pod could not be scheduled: 0/3 nodes are available."), TimeSpan.FromSeconds(5));
        cut.Find("[data-testid='model-list-count-claude-subscription']").TextContent.Should().Be("1 model");
        _statuses.Should().Contain(("The model-fetch pod could not be scheduled: 0/3 nodes are available.", true));
    }

    [Fact]
    public void AnUpdateAlreadyRunning_ShowsThe409Text_Spec058Req2_9()
    {
        UseTemplatesAndLists();
        _modelLists.Setup(m => m.UpdateAsync("claude-subscription", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((AgentModelList?)null, "An update of Claude Code models is running."));
        var cut = RenderSection();

        cut.Find("[data-testid='model-list-update-claude-subscription']").Click();

        cut.WaitForAssertion(() => _statuses.Should().Contain(("An update of Claude Code models is running.", true)), TimeSpan.FromSeconds(5));
    }

    // PR review: a failure the API did not store (409, 400, auth) is not shown on the row as "Last update failed".
    [Fact]
    public void AnUnstoredFailure_ShowsOnlyTheStatus_NotARowError_Spec058Req2_9()
    {
        UseTemplatesAndLists(List("claude", "sonnet"));
        _modelLists.Setup(m => m.UpdateAsync("claude-subscription", It.IsAny<CancellationToken>()))
            .ReturnsAsync(((AgentModelList?)null, "An update of Claude Code models is running."));
        var cut = RenderSection();

        cut.Find("[data-testid='model-list-update-claude-subscription']").Click();

        cut.WaitForAssertion(() => _statuses.Should().Contain(("An update of Claude Code models is running.", true)), TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => cut.FindAll("[data-testid='model-list-update-claude-subscription']").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-testid='model-list-error-claude-subscription']").Should().BeEmpty();
        _settings.Verify(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>()), Times.Exactly(2), "the row reloads what the API stored");
    }

    [Fact]
    public void CancellingOneToolsUpdate_CancelsNeitherAnotherToolsUpdateNorASave_ReviewS7()
    {
        UseTemplatesAndLists();
        var tokens = new Dictionary<string, CancellationToken>();
        var kiro = new TaskCompletionSource<(AgentModelList?, string?)>();
        var claude = new TaskCompletionSource<(AgentModelList?, string?)>();
        _modelLists.Setup(m => m.UpdateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string tool, CancellationToken ct) =>
            {
                tokens[tool] = ct;
                var source = tool == "kiro" ? kiro : claude;
                ct.Register(() => source.TrySetCanceled(ct));
                return source.Task;
            });
        var cut = RenderSection();

        cut.Find("[data-testid='model-list-update-kiro']").Click();
        cut.Find("[data-testid='model-list-update-claude-subscription']").Click();
        cut.Find("[data-testid='model-list-cancel-kiro']").Click();

        tokens["kiro"].IsCancellationRequested.Should().BeTrue();
        tokens["claude-subscription"].IsCancellationRequested.Should().BeFalse();
        cut.WaitForAssertion(() => cut.FindAll("[data-testid='model-list-update-kiro']").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-testid='model-list-cancel-claude-subscription']").Should().ContainSingle("Claude's update goes on");

        cut.Find("[data-testid='route-model-default']").Change("auto");
        cut.Find("[data-testid='routing-save']").Click();
        // The timer (started by the still-running claude update) dispatches InvokeAsync(StateHasChanged) on a
        // background thread. In slower CI environments this can race with the save button's async handler. Use
        // WaitForAssertion (consistent with the kiro-cancel assertion above) to tolerate that timing variation.
        cut.WaitForAssertion(
            () => _saved.Should().NotBeNull("a save still works after a cancel"),
            TimeSpan.FromSeconds(5));
        claude.TrySetResult((List("claude", "sonnet"), null));
    }

    // ── Save confirmation (req 4.2) ────────────────────────────────────────

    [Fact]
    public void SavingAnUnlistedModel_AsksFirst_AndCancelSavesNothing_Spec058Req4_2()
    {
        UseTemplatesAndLists(List("claude", "sonnet"));
        var cut = RenderSection();

        cut.Find("[data-testid='routing-save']").Click();

        cut.Find("[data-testid='routing-save-confirm']").TextContent.Should()
            .Contain("1 model is not on their tool's list: Default: claude-opus-9 (Claude subscription). Save anyway?");
        _saved.Should().BeNull();
        cut.Find("[data-testid='routing-save-cancel-button']").Click();
        cut.FindAll("[data-testid='routing-save-confirm']").Should().BeEmpty();
        _saved.Should().BeNull("Cancel saves nothing");
    }

    [Fact]
    public void SaveAnyway_SavesTheTable_Spec058Req4_2()
    {
        UseTemplatesAndLists(List("claude", "sonnet"));
        var cut = RenderSection();
        cut.Find("[data-testid='routing-save']").Click();

        cut.Find("[data-testid='routing-save-confirm-button']").Click();

        _saved!.Default.Should().Be(new AgentRoute(Claude.Id, "claude-opus-9", "auto"));
        cut.FindAll("[data-testid='routing-save-confirm']").Should().BeEmpty();
    }

    [Fact]
    public void SavingOnlyListedModels_SavesAtOnce_Spec058Req4_2()
    {
        UseTemplatesAndLists(List("claude", "sonnet", "claude-opus-9"));
        var cut = RenderSection();

        cut.Find("[data-testid='routing-save']").Click();

        cut.FindAll("[data-testid='routing-save-confirm']").Should().BeEmpty();
        _saved.Should().NotBeNull();
    }

    // PR review: a clean Save after the confirmation appeared removes it.
    [Fact]
    public void ACleanSave_RemovesAnEarlierConfirmation_Spec058Req4_2()
    {
        UseTemplatesAndLists(List("claude", "sonnet"));
        var cut = RenderSection();
        cut.Find("[data-testid='routing-save']").Click();
        cut.FindAll("[data-testid='routing-save-confirm']").Should().ContainSingle();

        cut.Find("[data-testid='route-model-default']").Change("sonnet");
        cut.Find("[data-testid='routing-save']").Click();

        _saved!.Default.Should().Be(new AgentRoute(Claude.Id, "sonnet", "auto"));
        cut.FindAll("[data-testid='routing-save-confirm']").Should().BeEmpty();
    }

    // PR review: "Save anyway" after another row became unlisted asks again and saves nothing.
    [Fact]
    public void SaveAnyway_AfterAnotherUnlistedEdit_AsksAgain_Spec058Req4_2()
    {
        UseTemplatesAndLists(List("claude", "sonnet"));
        var cut = RenderSection();
        cut.Find("[data-testid='routing-save']").Click();
        cut.Find("[data-testid='route-set-triage']").Click();
        cut.Find("[data-testid='route-model-triage']").Change("claude-made-up-2");

        cut.Find("[data-testid='routing-save-confirm-button']").Click();

        _saved.Should().BeNull("the new unlisted model was not confirmed");
        cut.Find("[data-testid='routing-save-confirm']").TextContent.Should()
            .Contain("2 models are not on their tool's list").And.Contain("claude-made-up-2");
        cut.Find("[data-testid='routing-save-confirm-button']").Click();
        _saved!.ByTaskType[WorkItemTaskType.Triage].Model.Should().Be("claude-made-up-2");
    }

    [Fact]
    public void Save_KeepsTheStoredSwitches_Spec061Req1_2()
    {
        _page = new UiAgentRoutingPage(new AgentRouting { Default = new AgentRoute(Kiro.Id, "auto", "auto"), LightEnabled = true, FallbackEnabled = true }, [Kiro], []);
        var cut = RenderSection();

        cut.Find("[data-testid='routing-save']").Click();

        _saved!.LightEnabled.Should().BeTrue();
        _saved.FallbackEnabled.Should().BeTrue();
    }

    [Fact]
    public void TheModelListsCard_HasOneRowPerCredentialList_InTheOrderOfAll_Spec061Req6_1()
    {
        var claudeKey = new UiRoutingProfile("p-claude-key", "Claude key", JobTemplateProviderType.Claude, "claude")
        {
            BaseCredential = AgentCredentials.ClaudeApiKey,
        };
        var openCode = new UiRoutingProfile("p-oc", "OpenCode", JobTemplateProviderType.Opencode, "opencode,python");
        _page = new UiAgentRoutingPage(new AgentRouting(), [Kiro, Claude, claudeKey, openCode], []);
        var cut = RenderSection();

        var rows = cut.FindAll("[data-testid^='model-list-row-']");
        rows.Select(r => r.GetAttribute("data-testid")).Should()
            .Equal("model-list-row-kiro", "model-list-row-claude-subscription", "model-list-row-claude-api-key", "model-list-row-opencode");
        rows.Select(r => r.QuerySelector("td")!.TextContent.Trim()).Should()
            .Equal("Kiro", "Claude subscription", "Claude API key", "OpenCode");
    }

    [Fact]
    public void TheModelListsCard_HasARowForAJobTemplateWithoutProfiles_Spec061Req6_1()
    {
        _page = new UiAgentRoutingPage(new AgentRouting(), [], [new UiJobTemplate("dotnet,kiro", "kiro")]);
        var cut = RenderSection();

        cut.FindAll("[data-testid^='model-list-row-']").Select(r => r.GetAttribute("data-testid"))
            .Should().Equal("model-list-row-kiro");
    }

    [Fact]
    public void UpdateModels_SendsTheListKey_Spec061Req6_2()
    {
        var claudeKey = new UiRoutingProfile("p-claude-key", "Claude key", JobTemplateProviderType.Claude, "claude")
        {
            BaseCredential = AgentCredentials.ClaudeApiKey,
        };
        var openCode = new UiRoutingProfile("p-oc", "OpenCode", JobTemplateProviderType.Opencode, "opencode,python");
        _page = new UiAgentRoutingPage(new AgentRouting(), [Kiro, Claude, claudeKey, openCode], []);
        var cut = RenderSection();

        cut.Find("[data-testid='model-list-update-claude-api-key']").Click();

        cut.WaitForAssertion(() => _modelLists.Verify(m => m.UpdateAsync("claude-api-key", It.IsAny<CancellationToken>()), Times.Once));
    }

    [Fact]
    public void TheSwitches_StartFromTheStoredTable_AndAreSavedWithIt_Spec061Req5_1()
    {
        _page = new UiAgentRoutingPage(new AgentRouting { Default = new AgentRoute(Kiro.Id, "auto", "auto"), LightEnabled = true }, [Kiro], []);
        var cut = RenderSection();

        cut.Find("[data-testid='routing-light-switch']").HasAttribute("checked").Should().BeTrue();
        cut.Find("[data-testid='routing-fallback-switch']").HasAttribute("checked").Should().BeFalse();
        cut.FindAll("[data-testid='route-light-model-default']").Should().ContainSingle();
        cut.FindAll("[data-testid='route-light-effort-default']").Should().ContainSingle();
        cut.Find("[data-testid='routing-light-switch']").Change(false);
        cut.Find("[data-testid='routing-fallback-switch']").Change(true);
        cut.FindAll("[data-testid='route-light-model-default']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-light-effort-default']").Should().BeEmpty();
        cut.Find("[data-testid='routing-save']").Click();

        _saved!.LightEnabled.Should().BeFalse();
        _saved.FallbackEnabled.Should().BeTrue();
    }

    [Fact]
    public void TheFallbackSwitch_ShowsAndHidesTheFallbackRows_Spec061Req5_2()
    {
        UseTemplatesAndLists();
        var cut = RenderSection();

        cut.Find("[data-testid='routing-fallback-switch']").Change(true);
        cut.Find("[data-testid='route-fallback-row-default']").Should().NotBeNull();
        cut.Find("[data-testid='route-fallback-profile-default']").Change(Kiro.Id);
        cut.Find("[data-testid='routing-fallback-switch']").Change(false);

        cut.FindAll("[data-testid='route-fallback-row-default']").Should().BeEmpty();
        cut.Find("[data-testid='routing-save']").Click();

        _saved!.Default!.Fallback!.ProfileId.Should().Be(Kiro.Id);
        _saved.FallbackEnabled.Should().BeFalse();
    }
}
