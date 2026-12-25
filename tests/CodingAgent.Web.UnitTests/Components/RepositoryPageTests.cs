using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for RepositoryPage — the per-template page at /pipelines/{id}.
/// </summary>
public partial class RepositoryPageTests : BunitContext
{
    private const string TestProjectId = "proj-1";
    private const string TestTemplateId = "tmpl-1";

    private readonly Mock<IUiProjectConnectionClient> _connections = new();
    private readonly Mock<IUiProviderClient> _providers = new();

    private static readonly PipelineJobTemplate DefaultTemplate = new()
    {
        Id = TestTemplateId,
        Name = "DotNet Repo",
        IssueProviderId = "ip-1",
        RepoProviderId = "rp-1",
        Enabled = true,
        ImplementationEnabled = true,
        ReviewEnabled = true,
        DecompositionEnabled = false,
        HousekeepingEnabled = false,
    };

    private static readonly PipelineProject DefaultProject = new()
    {
        Id = TestProjectId,
        Name = "My Project",
        TemplateIds = [TestTemplateId],
        Enabled = true,
    };

    private static UiPipelinesPage MakePage(
        PipelineJobTemplate? template = null,
        PipelineProject? project = null,
        IReadOnlyList<UiResolvedRoute>? routes = null) =>
        new(
            Projects: [project ?? DefaultProject],
            Templates: [template ?? DefaultTemplate],
            IssueProviders: [new ProviderConfig { Id = "ip-1", DisplayName = "GitHub Issues", Kind = ProviderKind.Issue, ProviderType = "GitHub" }],
            RepoProviders: [new ProviderConfig { Id = "rp-1", DisplayName = "GitHub Repo", Kind = ProviderKind.Repository, ProviderType = "GitHub", Settings = new Dictionary<string, string> { ["owner"] = "org", ["repo"] = "myrepo" } }],
            PipelineProviders: [],
            QualityGateConfigs: [],
            ReviewerConfigs: [],
            AgentProfiles: [],
            Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>> { [TestTemplateId] = routes ?? [] },
            MaxRetries: 3);

    private static Mock<IUiConfigClient> SetupConfigClient(UiPipelinesPage page)
    {
        var client = new Mock<IUiConfigClient>();
        client.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>())).ReturnsAsync(page);
        return client;
    }

    private static Mock<IUiSettingsClient> SetupSettingsClient()
    {
        var settings = new Mock<IUiSettingsClient>();
        settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return settings;
    }

    private static Mock<IUiConsolidationClient> SetupConsolidationClient()
    {
        var client = new Mock<IUiConsolidationClient>();
        return client;
    }

    private void RegisterServices(
        Mock<IUiConfigClient> configClient,
        Mock<IUiSettingsClient> settingsClient,
        Mock<IUiConsolidationClient>? consolidationClient = null,
        TimeProvider? time = null)
    {
        Services.AddSingleton(time ?? TimeProvider.System); // times the success toast of a refactoring scan
        Services.AddSingleton(configClient.Object);
        Services.AddSingleton(settingsClient.Object);
        Services.AddSingleton((consolidationClient ?? SetupConsolidationClient()).Object);
        Services.AddSingleton(_connections.Object);
        Services.AddSingleton(_providers.Object);
        Services.AddScoped<RepositoryPageClients>();
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.UiAgentClientStub.With().Object);

        // Minimal dispatch drawer mocks
        var issueDrawer = new Mock<IIssueDrawerService>();
        issueDrawer.Setup(d => d.DrawerState).Returns(new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((false, null, null)), false));
        issueDrawer.Setup(d => d.DrawerReadiness).Returns(new Dictionary<string, DependencyCheckResult>());
        var prDrawer = new Mock<IPrReviewDrawerService>();
        prDrawer.Setup(d => d.DrawerState).Returns(new DrawerStateService<PullRequestSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((false, null, null)), false));
        var epicDrawer = new Mock<IEpicDrawerService>();
        epicDrawer.Setup(d => d.DrawerState).Returns(new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((false, null, null)), false));

        Services.AddSingleton(issueDrawer.Object);
        Services.AddSingleton(prDrawer.Object);
        Services.AddSingleton(epicDrawer.Object);
        Services.AddSingleton(sp => new DispatchDrawers(
            sp.GetRequiredService<IIssueDrawerService>(),
            sp.GetRequiredService<IPrReviewDrawerService>(),
            sp.GetRequiredService<IEpicDrawerService>()));
        Services.AddScoped<RepositoryPageService>();
    }

    // NOTE: No test covers PR/Epic button visibility. The issue requires "Browse pull requests" and
    // "Browse epics" to be hidden when ReviewEnabled=false and DecompositionEnabled=false respectively.
    // DefaultTemplate already sets DecompositionEnabled=false, so the epic-button case is trivially
    // testable. Add two facts: one asserting the PR button is hidden when ReviewEnabled=false, one
    // asserting the epic button is hidden when DecompositionEnabled=false (which is the default).
    // (TestQualityReviewer finding, issue #3576)

    [Fact]
    public void GlobalAdmin_CanEditBindingCard()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Admin sees editable inputs in the Binding card
        var bindingCard = cut.Find("[data-testid='binding-card']");
        Assert.NotNull(bindingCard.QuerySelector("select")); // provider selects
        Assert.NotNull(bindingCard.QuerySelector("button.btn-save")); // Save button
        Assert.DoesNotContain("Managed by the global admin", bindingCard.TextContent);
    }

    [Fact]
    public void GlobalAdmin_CanEditBehaviourCard()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Admin sees editable inputs in the Behaviour card
        var behaviourCard = cut.Find("[data-testid='behaviour-card']");
        Assert.NotNull(behaviourCard.QuerySelector("input[type='text']")); // Name input
        Assert.NotNull(behaviourCard.QuerySelector("button.btn-save")); // Save button
    }

    [Fact]
    public void ProjectOperator_BothCardsReadOnly_CanOpenDispatchButtons()
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Non-admin sees read-only binding card with "Managed by the global admin"
        var bindingCard = cut.Find("[data-testid='binding-card']");
        Assert.Contains("Managed by the global admin", bindingCard.TextContent);
        Assert.Null(bindingCard.QuerySelector("button.btn-save")); // No Save button

        // NOTE: The Behaviour card is not checked for read-only state here.
        // A project operator who could edit the Behaviour card would violate the permission model
        // ("only global admins edit"). Add assertions that the Behaviour card has no Save button and
        // no editable name input to guard against that regression. (TestQualityReviewer finding, issue #3576)

        // Dispatch buttons are present (operator can dispatch)
        var browseIssuesBtn = cut.Find("[data-testid='browse-issues-btn']");
        Assert.NotNull(browseIssuesBtn);
        Assert.False(browseIssuesBtn.HasAttribute("disabled"), "Browse issues button should be enabled for project operator");
    }

    [Fact]
    public void ReadOnlyUser_CannotDispatch()
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.ReadOnly)));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Browse issues button should be disabled (no dispatch permission)
        var browseIssuesBtn = cut.Find("[data-testid='browse-issues-btn']");
        Assert.NotNull(browseIssuesBtn);
        Assert.True(browseIssuesBtn.HasAttribute("disabled"), "Browse issues button should be disabled for read-only user");
    }

    [Fact]
    public void UserWithoutProjectAccess_ShowsNotFoundState()
    {
        // User has access to a different project, not the template's project
        Services.AddTestAccess(TestAccess.Scoped(("other-project", AccessRole.Operator)));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        Assert.Contains("Template not found", cut.Markup);
    }

    [Fact]
    public void UnknownTemplateId_ShowsNotFoundState()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var configClient = SetupConfigClient(MakePage()); // page has TestTemplateId, not "unknown"
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, "unknown-id"));

        Assert.Contains("Template not found", cut.Markup);
    }

    [Fact]
    public void HousekeepingOptions_HiddenWhenHousekeepingOff()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var template = DefaultTemplate with { HousekeepingEnabled = false };
        var configClient = SetupConfigClient(MakePage(template));
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Housekeeping limit and cleanup are hidden when HousekeepingEnabled = false
        Assert.Empty(cut.FindAll("[data-testid='housekeeping-limit']"));
        Assert.Empty(cut.FindAll("[data-testid='housekeeping-cleanup']"));
    }

    [Fact]
    public async Task SaveBehaviourCard_ChangesOnlyBehaviourFields()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var template = DefaultTemplate with
        {
            BrainProviderId = "brain-1",
            BrainReadOnly = true,
            RequiredLabels = ["kiro"],
            Enabled = true,
        };
        var configClient = SetupConfigClient(MakePage(template));
        var settingsClient = SetupSettingsClient();
        PipelineJobTemplate? savedTemplate = null;
        settingsClient.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => savedTemplate = t)
            .Returns(Task.CompletedTask);
        RegisterServices(configClient, settingsClient);

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Click the Behaviour card Save button
        await cut.InvokeAsync(() => cut.Find("[data-testid='behaviour-card'] button.btn-save").Click());

        // Verify binding fields are preserved
        Assert.NotNull(savedTemplate);
        Assert.Equal("brain-1", savedTemplate!.BrainProviderId);
        Assert.True(savedTemplate.BrainReadOnly);
        Assert.Equal(["kiro"], savedTemplate.RequiredLabels);
        Assert.True(savedTemplate.Enabled);
        // NOTE: The name assertion below is tautological — no behaviour field is mutated before Save,
        // so Assert.Equal(template.Name, savedTemplate.Name) passes even if behaviour-field edits are
        // silently dropped by a broken form binding. Improve by pre-populating _behaviourForm.Name
        // with a different value before clicking Save and asserting the new value was persisted.
        // (TestQualityReviewer finding, issue #3576)
        // Behaviour fields applied
        Assert.Equal(template.Name, savedTemplate.Name);
    }

    [Fact]
    public void StoredSecretValues_NeverAppearsInMarkup()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var template = DefaultTemplate with
        {
            Secrets = new Dictionary<string, string> { ["MY_KEY"] = "super-secret-value-xyz" }
        };
        var configClient = SetupConfigClient(MakePage(template));
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // The secret value must NEVER appear anywhere in the rendered HTML, not even in hidden markup
        Assert.DoesNotContain("super-secret-value-xyz", cut.Markup);
    }

    // ── Binding card: stack labels and agent routing (spec 053 req 1.7, 3.2, 3.3, 3.7, 5.3, 5.5) ──

    private static readonly UiRoutingProfile KiroProfile = new("p-kiro", "Kiro dotnet", JobTemplateProviderType.Kiro, "dotnet,kiro");

    private static UiResolvedRoute Resolved(WorkItemTaskType taskType) =>
        new(taskType, "Kiro dotnet", JobTemplateProviderType.Kiro, "auto", "high", AgentRouteSource.GlobalDefault, "dotnet,kiro", null);

    private static Mock<IUiSettingsClient> SettingsWithRouting()
    {
        var settings = SetupSettingsClient();
        settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UiAgentRoutingPage(
            new AgentRouting { Default = new AgentRoute(KiroProfile.Id, "auto", "high") }, [KiroProfile], []));
        return settings;
    }

    [Fact]
    public void GlobalAdmin_EditsTheRepositoryRows_ForAllFiveTaskTypes_AndSavesThem()
    {
        // The template enables only implementation and review; the rows still cover all five task types (req 3.7).
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var settings = SettingsWithRouting();
        PipelineJobTemplate? saved = null;
        settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => saved = t)
            .Returns(Task.CompletedTask);
        RegisterServices(SetupConfigClient(MakePage()), settings);
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        var routing = cut.Find("[data-testid='binding-routing']");
        routing.QuerySelectorAll("[data-testid='route-table'] tbody tr").Should().HaveCount(5);
        cut.Find("[data-testid='route-inherit-decomposition']").TextContent.Should().Contain("global default");
        cut.Find("[data-testid='route-set-review']").Click();
        cut.Find("[data-testid='route-model-review']").Change("claude-sonnet-4");
        cut.Find("[data-testid='binding-routing-save']").Click();

        saved!.AgentRoutes.Should().BeEquivalentTo(new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Review] = new(KiroProfile.Id, "claude-sonnet-4", "high"),
        });
        cut.FindAll("[data-testid='binding-routes']").Should().BeEmpty("the admin edits the rows instead");
    }

    // Spec 058 req 3.1, 4.2, DD8: the Binding card offers the stored lists and confirms a save with an unlisted model.
    [Fact]
    public void BindingCard_SavingAModelNotOnItsToolsList_AsksFirst_Spec058Req4_2()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var settings = SetupSettingsClient();
        settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UiAgentRoutingPage(
            new AgentRouting { Default = new AgentRoute(KiroProfile.Id, "auto", "high") }, [KiroProfile], [])
        {
            ModelLists = [new AgentModelList(JobTemplateProviderType.Kiro, [new AgentModelEntry("claude-sonnet-4.6", null)], DateTimeOffset.UtcNow, "j", null, null)],
        });
        PipelineJobTemplate? saved = null;
        settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => saved = t)
            .Returns(Task.CompletedTask);
        RegisterServices(SetupConfigClient(MakePage()), settings);
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));
        cut.Find("[data-testid='route-set-review']").Click();
        cut.FindAll("[data-testid='route-model-review'] option").Select(o => o.GetAttribute("value")).Should().Contain("claude-sonnet-4.6");
        cut.Find("[data-testid='route-model-review']").Change("typo-model");

        cut.Find("[data-testid='binding-routing-save']").Click();

        cut.Find("[data-testid='binding-routing-save-confirm']").TextContent.Should()
            .Contain("1 model is not on their tool's list: PR review: typo-model (Kiro). Save anyway?");
        saved.Should().BeNull();
        cut.Find("[data-testid='binding-routing-save-cancel-button']").Click();
        saved.Should().BeNull("Cancel saves nothing");

        cut.Find("[data-testid='binding-routing-save']").Click();
        cut.Find("[data-testid='binding-routing-save-confirm-button']").Click();
        saved!.AgentRoutes![WorkItemTaskType.Review].Model.Should().Be("typo-model");
    }

    // PR review: "Save anyway" re-checks the rows (an edit since asks again), and a clean save removes the question.
    [Fact]
    public void BindingCard_SaveAnywayAfterAnEdit_AsksAgain_AndACleanSaveClearsIt_Spec058Req4_2()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var settings = SetupSettingsClient();
        settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UiAgentRoutingPage(
            new AgentRouting { Default = new AgentRoute(KiroProfile.Id, "auto", "high") }, [KiroProfile], [])
        {
            ModelLists = [new AgentModelList(JobTemplateProviderType.Kiro, [new AgentModelEntry("claude-sonnet-4.6", null)], DateTimeOffset.UtcNow, "j", null, null)],
        });
        PipelineJobTemplate? saved = null;
        settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => saved = t)
            .Returns(Task.CompletedTask);
        RegisterServices(SetupConfigClient(MakePage()), settings);
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));
        cut.Find("[data-testid='route-set-review']").Click();
        cut.Find("[data-testid='route-model-review']").Change("typo-model");
        cut.Find("[data-testid='binding-routing-save']").Click();

        cut.Find("[data-testid='route-model-review']").Change("other-typo");
        cut.Find("[data-testid='binding-routing-save-confirm-button']").Click();

        saved.Should().BeNull("other-typo was not confirmed");
        cut.Find("[data-testid='binding-routing-save-confirm']").TextContent.Should().Contain("PR review: other-typo (Kiro)");

        cut.Find("[data-testid='route-model-review']").Change("claude-sonnet-4.6");
        cut.Find("[data-testid='binding-routing-save']").Click();
        saved!.AgentRoutes![WorkItemTaskType.Review].Model.Should().Be("claude-sonnet-4.6");
        cut.FindAll("[data-testid='binding-routing-save-confirm']").Should().BeEmpty();
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly)]
    [InlineData(AccessRole.Operator)]
    public void Others_SeeTheResolvedRoutesReadOnly_WithoutProfileInternals(AccessRole role)
    {
        Services.AddTestAccess(TestAccess.Global(role));
        RegisterServices(SetupConfigClient(MakePage(routes: AgentRouteLabels.TaskTypes.Select(Resolved).ToList())), SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("[data-testid='route-table']").Should().BeEmpty();
        cut.Find("[data-testid='binding-route-triage']").TextContent.Should()
            .Contain("Kiro dotnet · Kiro · auto (the tool chooses) · effort high").And.Contain("global default");
        cut.FindAll("[data-testid='binding-routes'] tbody tr").Should().HaveCount(5);
    }

    [Fact]
    public void BindingCard_ShowsTheFallbackRows_WhenTheSwitchIsOn_Spec061Req5_7()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var settings = SetupSettingsClient();
        settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UiAgentRoutingPage(
            new AgentRouting { Default = new AgentRoute(KiroProfile.Id, "auto", "high"), FallbackEnabled = true, LightEnabled = true }, [KiroProfile], []));
        RegisterServices(SetupConfigClient(MakePage()), settings);
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.Find("[data-testid='route-set-review']").Click();

        cut.FindAll("[data-testid='route-fallback-row-review']").Should().ContainSingle();
        cut.FindAll("[data-testid='route-light-model-review']").Should().ContainSingle();
        cut.FindAll("[data-testid='routing-fallback-switch']").Should().BeEmpty();
    }

    [Fact]
    public void BindingCard_HidesTheFallbackRowsAndLightFields_WhenTheSwitchesAreOff_Spec061Req5_7()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        RegisterServices(SetupConfigClient(MakePage()), SettingsWithRouting());
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.Find("[data-testid='route-set-review']").Click();

        cut.FindAll("[data-testid='route-fallback-row-review']").Should().BeEmpty();
        cut.FindAll("[data-testid='route-light-model-review']").Should().BeEmpty();
    }

    [Fact]
    public void Others_SeeTheFallbackOfAResolvedRoute_Spec061Req5_7()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        var routes = AgentRouteLabels.TaskTypes.Select(Resolved)
            .Select(r => r.TaskType == WorkItemTaskType.Triage
                ? r with { FallbackText = "Fallback: Claude key · claude-haiku-5-5 · low" }
                : r)
            .ToList();
        RegisterServices(SetupConfigClient(MakePage(routes: routes)), SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.Find("[data-testid='binding-route-fallback-triage']").TextContent.Trim().Should()
            .Be("Fallback: Claude key · claude-haiku-5-5 · low");
        cut.FindAll("[data-testid='binding-route-fallback-review']").Should().BeEmpty();
    }

    [Fact]
    public void ATemplateWithoutStackLabels_SaysThatOnlyConfigsWithoutMatchLabelsApply()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        RegisterServices(SetupConfigClient(MakePage()), SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.Find("[data-testid='binding-no-labels-note']").TextContent.Should()
            .Be("Without stack labels, only the quality gates and reviewers that have no match labels apply.");
    }

    [Fact]
    public void TheStackLabelsField_IsNamedAndHinted()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        RegisterServices(SetupConfigClient(MakePage(DefaultTemplate with { RequiredLabels = ["dotnet"] })), SettingsWithRouting());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        var field = cut.Find("[data-testid='binding-card']").TextContent;
        field.Should().Contain("Stack labels").And.Contain("Comma-separated. They pick the quality gates and reviewers.");
        cut.FindAll("[data-testid='binding-no-labels-note']").Should().BeEmpty();
    }

    [Fact]
    public void ConnectionLinks_OpenSettingsSectionsThatExist()
    {
        // Req 1.7: the section names used to be unknown to Settings, which then opened its first node.
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        RegisterServices(SetupConfigClient(MakePage()), SettingsWithRouting());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("[data-testid='binding-card'] a")
            .Where(a => a.TextContent.Contains("Connection ›"))
            .Select(a => a.GetAttribute("href"))
            .Should().BeSubsetOf([
                $"settings?section={SettingsNodes.ProvidersRepository}",
                $"settings?section={SettingsNodes.ProvidersIssue}",
                $"settings?section={SettingsNodes.ProvidersPipeline}",
            ]).And.Contain($"settings?section={SettingsNodes.ProvidersIssue}");
    }

    [Fact]
    public void ProjectAdmin_CanEditBothCards_ButNotTheRouting()
    {
        // A project admin edits both cards; the agent routing and, on global connections, the switch stay the global admin's.
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Admin)));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // Behaviour card: project admin can edit
        var behaviourCard = cut.Find("[data-testid='behaviour-card']");
        Assert.NotNull(behaviourCard.QuerySelector("input[type='text']")); // Name input
        Assert.NotNull(behaviourCard.QuerySelector("button.btn-save")); // Save button

        // Binding card: what only the global admin changes says so
        var bindingCard = cut.Find("[data-testid='binding-card']");
        Assert.Contains("Managed by the global admin", bindingCard.TextContent);
        Assert.NotNull(bindingCard.QuerySelector("button.btn-save"));
        Assert.Empty(cut.FindAll("[data-testid=binding-routing]")); // No routing editor
    }

    [Fact]
    public void BehaviourCard_GlobalAdmin_HasATriageSwitch()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var template = DefaultTemplate with { TriageEnabled = true };
        RegisterServices(SetupConfigClient(MakePage(template)), SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("input[aria-label='Enable Triage for DotNet Repo']").Should().ContainSingle()
            .Which.HasAttribute("checked").Should().BeTrue("the repository runs triages");
    }

    [Fact]
    public void BehaviourCard_ProjectAdmin_SeesTheTriageState_ButNoSwitch()
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Admin)));
        var template = DefaultTemplate with { TriageEnabled = true };
        RegisterServices(SetupConfigClient(MakePage(template)), SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("input[aria-label='Enable Triage for DotNet Repo']").Should().BeEmpty();
        cut.FindAll("[data-testid=triage-readonly]").Should().ContainSingle()
            .Which.TextContent.Should().Contain("On");
    }

    [Fact]
    public void ProjectOperator_BehaviourCard_IsReadOnly()
    {
        // The operator fixes the NOTE from ProjectOperator_BothCardsReadOnly_CanOpenDispatchButtons:
        // a project operator must NOT be able to edit the Behaviour card.
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        var configClient = SetupConfigClient(MakePage());
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        var behaviourCard = cut.Find("[data-testid='behaviour-card']");
        Assert.Null(behaviourCard.QuerySelector("button.btn-save")); // No Save button
        Assert.Null(behaviourCard.QuerySelector("input[type='text']")); // No name input
    }

    [Fact]
    public void ProjectOperator_CanStartRefactoringScan()
    {
        // A project operator on the template's project can see the Scan for refactorings button.
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        var template = DefaultTemplate with { RepoProviderId = "rp-1" };
        var configClient = SetupConfigClient(MakePage(template));
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        // The scan button should be visible for a project operator
        Assert.Contains("Scan for refactorings", cut.Markup);
    }

    [Fact]
    public void ProjectReadOnly_CannotStartRefactoringScan()
    {
        // A project read-only user cannot see the Scan for refactorings button.
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.ReadOnly)));
        var template = DefaultTemplate with { RepoProviderId = "rp-1" };
        var configClient = SetupConfigClient(MakePage(template));
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        Assert.DoesNotContain("Scan for refactorings", cut.Markup);
    }

    [Fact]
    public void RefactoringModal_EnterKeyOnOverlay_DoesNotStartTheScan()
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        var template = DefaultTemplate with { RepoProviderId = "rp-1" };
        var configClient = SetupConfigClient(MakePage(template));
        var consolidation = new Mock<IUiConsolidationClient>();
        RegisterServices(configClient, SetupSettingsClient(), consolidation);

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("button").First(b => b.TextContent.Contains("Scan for refactorings")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find(".modal-overlay").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Enter" });

        Assert.NotEmpty(cut.FindAll(".modal-overlay"));
        consolidation.Verify(c => c.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void RefactoringModal_EscapeKeyOnCheckbox_ClosesModal()
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        var template = DefaultTemplate with { RepoProviderId = "rp-1" };
        var configClient = SetupConfigClient(MakePage(template));
        var consolidation = new Mock<IUiConsolidationClient>();
        RegisterServices(configClient, SetupSettingsClient(), consolidation);

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("button").First(b => b.TextContent.Contains("Scan for refactorings")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find(".modal-card input[type='checkbox']").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        Assert.Empty(cut.FindAll(".modal-overlay"));
    }

    [Fact]
    public void RefactoringModal_EscapeKeyOnFocusSelect_ClosesModal()
    {
        Services.AddTestAccess(TestAccess.Scoped((TestProjectId, AccessRole.Operator)));
        var template = DefaultTemplate with { RepoProviderId = "rp-1" };
        var configClient = SetupConfigClient(MakePage(template));
        var consolidation = new Mock<IUiConsolidationClient>();
        RegisterServices(configClient, SetupSettingsClient(), consolidation);

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        cut.FindAll("button").First(b => b.TextContent.Contains("Scan for refactorings")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find("[data-testid='refactoring-focus']").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        Assert.Empty(cut.FindAll(".modal-overlay"));
    }

    [Fact]
    public void HeaderActions_OnlyBrowseIssuesIsPrimary()
    {
        // Four filled primary buttons side by side read as one block (issue #4210): only Browse issues stays primary.
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var template = DefaultTemplate with { RepoProviderId = "rp-1", ReviewEnabled = true, DecompositionEnabled = true };
        var configClient = SetupConfigClient(MakePage(template));
        RegisterServices(configClient, SetupSettingsClient());

        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));

        var buttons = cut.FindAll(".cockpit-page-actions button");
        buttons.Should().HaveCount(4);

        cut.FindAll(".cockpit-page-actions button.btn-save")
            .Select(b => b.GetAttribute("data-testid") ?? b.TextContent.Trim())
            .Should().Equal("browse-issues-btn");

        var scanButton = buttons.Single(b => b.TextContent.Contains("Scan for refactorings"));
        scanButton.ClassList.Should().Contain("btn-edit").And.NotContain("btn-save");
        foreach (var testId in new[] { "browse-prs-btn", "browse-epics-btn" })
        {
            var button = cut.Find($"[data-testid='{testId}']");
            button.ClassList.Should().Contain("btn-edit").And.NotContain("btn-save");
        }
    }

    // ── Behaviour card: repository secrets (issue #4822) ──

    private const string BehaviourCard = "[data-testid='behaviour-card']";

    /// <summary>A settings client that adds every saved template to <paramref name="saved"/>.</summary>
    private static Mock<IUiSettingsClient> SettingsCapturingSaves(List<PipelineJobTemplate> saved)
    {
        var settings = SetupSettingsClient();
        settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => saved.Add(t))
            .Returns(Task.CompletedTask);
        return settings;
    }

    /// <summary>The page of a template with one stored secret, seen by a global admin, with the Secrets section open.</summary>
    private IRenderedComponent<RepositoryPage> RenderWithOpenSecrets(
        string key, string value, Mock<IUiSettingsClient> settingsClient)
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var template = DefaultTemplate with { Secrets = new Dictionary<string, string> { [key] = value } };
        RegisterServices(SetupConfigClient(MakePage(template)), settingsClient);
        var cut = Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));
        cut.Find($"{BehaviourCard} .secrets-section-header").Click();
        return cut;
    }

    private static Task ClickInBehaviourCardAsync(IRenderedComponent<RepositoryPage> cut, string selector) =>
        cut.InvokeAsync(() => cut.Find($"{BehaviourCard} {selector}").Click());

    [Fact]
    public async Task SaveBehaviour_WithANewSecret_SavesItNextToTheStoredOnes()
    {
        var saved = new List<PipelineJobTemplate>();
        var cut = RenderWithOpenSecrets("OLD", "****", SettingsCapturingSaves(saved));

        await ClickInBehaviourCardAsync(cut, ".secrets-section-body button.btn-add-inline");
        cut.Find($"{BehaviourCard} input.secret-key-input").Change("NUGET_TOKEN");
        cut.Find($"{BehaviourCard} input.secret-value-input").Change("new-value");
        await ClickInBehaviourCardAsync(cut, "button.btn-save");

        saved.Should().ContainSingle().Which.Secrets.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["OLD"] = "****", ["NUGET_TOKEN"] = "new-value" });
    }

    [Fact]
    public async Task SaveBehaviour_WithAnIncompleteNewSecret_SavesNothingAndSaysWhy()
    {
        var settingsClient = SetupSettingsClient();
        var cut = RenderWithOpenSecrets("OLD", "****", settingsClient);

        await ClickInBehaviourCardAsync(cut, ".secrets-section-body button.btn-add-inline");
        cut.Find($"{BehaviourCard} input.secret-value-input").Change("new-value");
        await ClickInBehaviourCardAsync(cut, "button.btn-save");

        settingsClient.Verify(
            s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()),
            Times.Never());
        cut.Find($"{BehaviourCard} .settings-status.status-error").TextContent.Should()
            .Contain("Nothing was saved: a new secret is incomplete or invalid.");
        cut.FindAll($"{BehaviourCard} .settings-status.status-success").Should().BeEmpty();
        cut.Find($"{BehaviourCard} input.secret-value-input").GetAttribute("value").Should().Be("new-value");
    }

    [Fact]
    public async Task SaveBehaviour_AfterSavingAReplacedSecret_TheRowIsStoredAgain()
    {
        var saved = new List<PipelineJobTemplate>();
        var cut = RenderWithOpenSecrets("DB_PASS", "old-pass", SettingsCapturingSaves(saved));
        await ClickInBehaviourCardAsync(cut, "button[title='Replace']");
        cut.Find($"{BehaviourCard} input.secret-value-input").Change("new-pass");
        await ClickInBehaviourCardAsync(cut, "button.btn-save");

        // The new editor starts collapsed. The Replace button shows that this click opened the section: without it the
        // two checks below would also pass on a closed section.
        await ClickInBehaviourCardAsync(cut, ".secrets-section-header");
        cut.FindAll($"{BehaviourCard} button[title='Replace']").Should().ContainSingle();
        cut.FindAll($"{BehaviourCard} button[title='Cancel replace']").Should().BeEmpty();
        cut.Markup.Should().NotContain("old-pass").And.NotContain("new-pass");

        // A cancelled replacement now falls back to the saved value, not to the one from before the save.
        await ClickInBehaviourCardAsync(cut, "button[title='Replace']");
        await ClickInBehaviourCardAsync(cut, "button[title='Cancel replace']");
        await ClickInBehaviourCardAsync(cut, "button.btn-save");

        saved.Should().HaveCount(2);
        saved[1].Secrets!["DB_PASS"].Should().Be("new-pass");
    }

    [Fact]
    public async Task SaveBehaviour_WhenTheSaveFails_KeepsTheTypedSecret()
    {
        var settingsClient = SetupSettingsClient();
        settingsClient.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the API is down"));
        var cut = RenderWithOpenSecrets("OLD", "****", settingsClient);

        await ClickInBehaviourCardAsync(cut, ".secrets-section-body button.btn-add-inline");
        cut.Find($"{BehaviourCard} input.secret-key-input").Change("NUGET_TOKEN");
        cut.Find($"{BehaviourCard} input.secret-value-input").Change("new-value");
        await ClickInBehaviourCardAsync(cut, "button.btn-save");

        cut.Find($"{BehaviourCard} .settings-status.status-error").TextContent.Should().Contain("the API is down");
        cut.Find($"{BehaviourCard} input.secret-key-input").GetAttribute("value").Should().Be("NUGET_TOKEN");
        cut.Find($"{BehaviourCard} input.secret-value-input").GetAttribute("value").Should().Be("new-value");
    }
}
