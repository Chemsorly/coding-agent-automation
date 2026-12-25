using CodingAgent.Web.UnitTests.Auth;
using System.Reflection;
using Bunit;
using Moq;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Health;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
// TODO: Only NotificationService from this namespace is used here; ModelFetchService (the other
// consumer) was removed in #3448. If a future Roslyn analyser run treats unused-using as an error,
// verify whether NotificationService has been moved out of CodingAgent.Web.Services and remove
// this using if it becomes truly dead.
using CodingAgent.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the Settings page.
/// Renders the actual Blazor component and asserts on markup and interactions.
/// </summary>
public class SettingsPageComponentTests : BunitContext
{
    private readonly Mock<CodingAgent.Web.Ui.IUiProviderClient> _mockStore;

    public SettingsPageComponentTests()
    {
        _mockStore = new Mock<CodingAgent.Web.Ui.IUiProviderClient>();
        SetupDefaults();
        Services.AddSingleton(_mockStore.Object);
        // Spec 058 review-1 S7: Settings injects the model list client for the Routing section.
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiModelListClient>());
        // Spec 051 2.1b/2.1c: Settings reads and writes go through the /api/ui/settings clients.
        var settings = new Mock<CodingAgent.Web.Ui.IUiSettingsClient>();
        settings.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        settings.Setup(s => s.UpdatePipelineConfigAsync(It.IsAny<Func<PipelineConfiguration, PipelineConfiguration>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        settings.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PipelineProject>());
        settings.Setup(s => s.GetAgentProfilesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new CodingAgent.Contracts.Ui.UiAgentProfilesPage([], []));
        settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new CodingAgent.Contracts.Ui.UiAgentRoutingPage(new AgentRouting(), [], []));
        // Spec 057: the Capacity section.
        settings.Setup(s => s.GetAgentCapacityAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new CodingAgent.Contracts.Ui.UiAgentCapacityPage(
            new CodingAgent.Contracts.Ui.UiAgentCapacityRow(null, "", 0, 0, 0, 0, null, null), [], 0, 0, true));
        Services.AddSingleton(settings.Object);
        // Spec 059: the Notifications section.
        var notificationClient = new Mock<CodingAgent.Web.Ui.IUiNotificationClient>();
        notificationClient.Setup(c => c.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new CodingAgent.Contracts.Ui.UiNotificationSettings(null, [], new Dictionary<string, CodingAgent.Contracts.Notifications.NotificationTemplate>()));
        Services.AddSingleton(notificationClient.Object);
        Services.AddSingleton(TimeProvider.System);
        Services.AddScoped<NotificationService>();
        Services.AddTestAccess(); // spec 056: the credential banner and card read CurrentAccess and IAccessGuard
        Services.AddNoCredentials();
        // JobTemplateStore is injected into Settings.razor; register empty store for non-k8s tests
        Services.AddSingleton<JobTemplateStore>(JobTemplateStore.CreateEmpty());
        // ModelFetchJobService: resolved via IServiceProvider.GetService<> in Settings.razor
        // No registration needed — GetService returns null when unregistered.
    }

    private void SetupDefaults()
    {
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
    }

    [Fact]
    public void Settings_RendersPageHeader()
    {
        var component = Render<Settings>();

        Assert.Contains("Settings", component.Markup);
        Assert.NotNull(component.Find("h1"));
    }

    [Fact]
    public void Settings_RendersTreeNavAndDefaultSection()
    {
        var component = Render<Settings>();

        // Tree nav contains group headers
        Assert.Contains("Connections", component.Markup);
        Assert.Contains("Pipeline defaults", component.Markup);

        // Default selected node is Issue trackers — its section is visible
        Assert.Contains("Issue trackers", component.Markup);

        // Tree nav is rendered
        Assert.NotNull(component.Find(".settings-tree"));
    }

    [Fact]
    public void Settings_RendersAddButton_ForDefaultSection()
    {
        var component = Render<Settings>();

        // Default section is Issue trackers — its add button is visible
        Assert.Contains("+ Add issue tracker", component.Markup);
    }

    [Fact]
    public void Settings_DisplaysExistingProviders()
    {
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "My GitHub" }
            });

        var component = Render<Settings>();

        Assert.Contains("My GitHub", component.Markup);
        Assert.Contains("GitHub", component.Markup);
    }

    [Fact]
    public void Settings_DisplaysEditAndDeleteButtons_ForExistingProvider()
    {
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test Provider" }
            });

        var component = Render<Settings>();

        var editButtons = component.FindAll(".btn-edit");
        var deleteButtons = component.FindAll(".btn-delete");

        Assert.True(editButtons.Count >= 1);
        Assert.True(deleteButtons.Count >= 1);
    }

    [Fact]
    public void Settings_ClickAddIssueProvider_ShowsForm()
    {
        var component = Render<Settings>();

        // Click the "Add issue tracker" button
        var addButton = component.FindAll(".btn-add").First(b => b.TextContent.Contains("issue tracker"));
        addButton.Click();

        // Form should now be visible
        Assert.Contains("Add issue tracker", component.Markup);
        Assert.Contains("Display Name", component.Markup);
        Assert.Contains("API URL", component.Markup);
        Assert.Contains("Client ID", component.Markup);
        Assert.Contains("Installation ID", component.Markup);
        Assert.Contains("Private Key", component.Markup);
        Assert.Contains("Owner", component.Markup);
        Assert.Contains("Repository", component.Markup);
    }

    [Fact]
    public void Settings_ClickAddRepoProvider_ShowsFormWithBaseBranch()
    {
        // Navigate to Repositories section via URL (NavLink sections are URL-driven)
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersRepository}");

        var component = Render<Settings>();

        var addButton = component.FindAll(".btn-add").First(b => b.TextContent.Contains("repository"));
        addButton.Click();

        Assert.Contains("Add repository", component.Markup);
        Assert.Contains("Base Branch", component.Markup);
    }

    [Fact]
    public void Settings_TheFormerAgentProviderLink_OpensAgentProfiles()
    {
        // Spec 053 req 1.6: the agent provider page is gone; its tool settings are on the profile.
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersAgent}");

        var component = Render<Settings>();

        Assert.EndsWith($"section={SettingsNodes.AgentProfiles}", component.Find("a[aria-current='page']").GetAttribute("href"));
        Assert.Contains("+ Add agent profile", component.Markup);
        Assert.DoesNotContain("Add Agent Provider", component.Markup);
    }

    [Fact]
    public void Settings_TheFormerAdvancedLink_OpensRetentionAndDelivery()
    {
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.PipelineAdvanced}");

        var component = Render<Settings>();

        Assert.EndsWith($"section={SettingsNodes.RetentionDelivery}", component.Find("a[aria-current='page']").GetAttribute("href"));
        Assert.Contains("Data Retention", component.Markup);
    }

    [Theory]
    [InlineData(SettingsNodes.PipelineGeneral)]
    [InlineData(SettingsNodes.PipelineCodeReview)]
    [InlineData(SettingsNodes.PipelinePrompts)]
    public void Settings_APipelineDefaultsPage_ExplainsAndStylesThePerProjectMark(string section)
    {
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={section}");

        var component = Render<Settings>();

        Assert.Contains("can be overridden on a project", component.Find("[data-testid='override-legend']").TextContent);
        Assert.Contains($"[data-setting=\"{nameof(PipelineConfiguration.MaxRetries)}\"]", component.Find("style").TextContent);
    }

    [Theory]
    [InlineData(SettingsNodes.PipelineLoop)]
    [InlineData(SettingsNodes.RetentionDelivery)]
    [InlineData(SettingsNodes.ProvidersIssue)]
    public void Settings_AnyOtherPage_HasNoPerProjectMark(string section)
    {
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={section}");

        var component = Render<Settings>();

        Assert.Empty(component.FindAll("[data-testid='override-legend']"));
        Assert.DoesNotContain("--override-mark", component.Markup);
    }

    [Fact]
    public void Settings_TheRoutingNode_ShowsTheRoutingPage()
    {
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.AgentRouting}");

        var component = Render<Settings>();

        Assert.NotNull(component.Find("[data-testid='agent-routing-section']"));
    }

    [Fact]
    public void Settings_DefaultLoad_ShowsIssueProviders_NotPipelineConfig()
    {
        var component = Render<Settings>();

        // Default node is Issue trackers — its section is visible
        Assert.Contains("Issue trackers", component.Markup);

        // Pipeline config fields should NOT be visible on default load
        Assert.DoesNotContain("Max Retries", component.Markup);
        Assert.DoesNotContain("Agent Timeout", component.Markup);
        Assert.DoesNotContain("Min Coverage Threshold", component.Markup);
    }

    /// <summary>
    /// Every <see cref="SettingsNodes"/> constant except the id-carrying ProjectDetail prefix, the former agent
    /// provider node, which opens Agent Profiles, and the former Advanced node, which opens Retention &amp; delivery.
    /// </summary>
    public static TheoryData<string> AllSectionNodes()
    {
        var data = new TheoryData<string>();
        foreach (var field in typeof(SettingsNodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                     .Where(f => f.IsLiteral && f.Name is not nameof(SettingsNodes.ProjectDetail) and not nameof(SettingsNodes.ProvidersAgent)
                                       and not nameof(SettingsNodes.PipelineAdvanced)))
            data.Add((string)field.GetRawConstantValue()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllSectionNodes))]
    public void Settings_SectionQuery_SelectsThatNode_NotTheDefault(string section)
    {
        // Regression: a node missing from IsKnownSection fell back to Providers/Issue on click.
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={section}");

        var component = Render<Settings>();

        var active = component.Find("a[aria-current='page']");
        Assert.EndsWith($"section={section}", active.GetAttribute("href"));
    }

    [Fact]
    public void Settings_ClickCancelOnForm_HidesForm()
    {
        var component = Render<Settings>();

        // Open the form
        var addButton = component.FindAll(".btn-add").First(b => b.TextContent.Contains("issue tracker"));
        addButton.Click();
        Assert.Contains("Add issue tracker", component.Markup);

        // Click cancel
        var cancelButton = component.Find(".btn-cancel");
        cancelButton.Click();

        // Form should be hidden, add button visible again
        Assert.Contains("+ Add issue tracker", component.Markup);
    }

    [Fact]
    public async Task Settings_DeleteProvider_CallsStoreAndReloads()
    {
        var providers = new List<ProviderConfig>
        {
            new() { Id = "del-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "To Delete" }
        };
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(providers);
        _mockStore.Setup(s => s.DeleteProviderConfigAsync("del-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .Callback(() => providers.Clear())
            .Returns(Task.CompletedTask);

        var component = Render<Settings>();
        Assert.Contains("To Delete", component.Markup);

        // Click delete — shows confirmation
        var deleteButton = component.Find(".btn-delete");
        await deleteButton.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Confirm the deletion
        var confirmButton = component.Find(".agent-detail-confirm .btn-delete");
        await confirmButton.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _mockStore.Verify(s => s.DeleteProviderConfigAsync("del-1", ProviderKind.Issue, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Settings_WhenStoreThrows_ShowsErrorStatus()
    {
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Store unavailable"));

        var component = Render<Settings>();

        Assert.Contains("Failed to load settings", component.Markup);
        Assert.Contains("Store unavailable", component.Markup);
    }

    [Fact]
    public void Settings_RelatedProvidersModal_NotVisibleByDefault()
    {
        var component = Render<Settings>();

        Assert.DoesNotContain("Create related connections", component.Markup);
        Assert.DoesNotContain("modal-overlay", component.Markup);
    }

    [Fact]
    public void Settings_RelatedProvidersModal_NotVisibleBeforeProviderSave()
    {
        // The modal should not appear until a GitHub provider is successfully saved.
        // Since GitHubValidator is a real instance that will reject invalid credentials,
        // we verify the modal remains hidden when the page loads with existing providers.
        var component = Render<Settings>();

        // Default section (Issue trackers) is visible
        Assert.Contains("Issue trackers", component.Markup);
        // Tree nav contains the other connection nodes
        Assert.Contains("Repositories", component.Markup);
        Assert.Contains(">CI<", component.Markup);
        Assert.DoesNotContain("modal-overlay", component.Markup);
        Assert.DoesNotContain("Create related connections", component.Markup);
    }

    [Fact]
    public void Settings_RelatedProvidersModal_RendersExistingProviders_InProviderList()
    {
        // Verify that existing providers for the same owner/repo are displayed in the provider list,
        // which is a prerequisite for the modal's existing-provider detection to work correctly.
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "My Issues",
                    Settings = new() { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp" } }
            });
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "My Repo",
                    Settings = new() { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "webapp", [ProviderSettingKeys.BaseBranch] = "main" } }
            });

        var component = Render<Settings>();

        // Default section is Issue trackers — issue provider is visible
        Assert.Contains("My Issues", component.Markup);

        // Navigate to Repository section to see repo provider — use URL (NavLink sections are URL-driven)
        // TODO [WARNING]: nav.NavigateTo then Render<Settings>() creates a new component instance (running
        // OnInitializedAsync) rather than updating the existing mounted component. The scenario "user clicks
        // a nav link → currently-rendered Settings page updates its section" is therefore untested. To test
        // that, call nav.NavigateTo on the already-rendered component and assert that `component.Markup`
        // (the same instance) reflects the new section without a full re-render.
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersRepository}");
        component = Render<Settings>();
        Assert.Contains("My Repo", component.Markup);
    }

    [Fact]
    public void Settings_ModalMarkup_HasAccessibilityAttributes()
    {
        // Verify the modal markup includes proper ARIA attributes by checking the source file.
        // Use the test assembly location to find the source file relative to the project root.
        var testDir = AppContext.BaseDirectory;
        // Navigate from bin/Debug/net11.0 up to the solution root, then to the source file
        var solutionRoot = Path.GetFullPath(Path.Combine(testDir, "..", "..", "..", "..", ".."));
        var razorPath = Path.Combine(solutionRoot, "src", "CodingAgent.Web.Client", "Components", "Pages", "SettingsModals.razor");

        // Skip if source file not available (e.g., in CI with only binaries)
        if (!File.Exists(razorPath))
        {
            Assert.Fail($"Source file not found at {razorPath}. Skipping accessibility attribute check.");
            return;
        }

        var razorContent = File.ReadAllText(razorPath);

        Assert.Contains("role=\"dialog\"", razorContent);
        Assert.Contains("aria-modal=\"true\"", razorContent);
        Assert.Contains("aria-labelledby=\"related-providers-title\"", razorContent);
        Assert.Contains("HandleModalKeyDown", razorContent);
    }

    [Fact]
    public void Settings_IssueProviderCard_DoesNotShowConfigureLabelsButton()
    {
        _mockStore.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "issue-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "My Issues",
                    Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "org", [ProviderSettingKeys.Repo] = "repo" } }
            });

        var component = Render<Settings>();

        Assert.DoesNotContain("Configure Labels", component.Markup);
    }

    [Fact]
    public void Settings_ConfigureLabelsModal_HasAccessibilityAttributes()
    {
        var razorPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "CodingAgent.Web.Client", "Components", "Pages", "SettingsModals.razor");
        if (!File.Exists(razorPath))
        {
            Assert.Fail($"Source file not found at {razorPath}. Skipping accessibility attribute check.");
            return;
        }

        var razorContent = File.ReadAllText(razorPath);

        Assert.Contains("aria-labelledby=\"configure-labels-title\"", razorContent);
        Assert.Contains("HandleConfigureLabelsKeyDown", razorContent);
    }

    [Fact]
    public void Settings_SectionFromQuery_OnInitialized_ShowsCorrectSection()
    {
        // Arrange: supply section query param via the NavigationManager URL before rendering
        // (bUnit forbids passing SupplyParameterFromQuery params via Render<T>() builder)
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersPipeline}");

        var component = Render<Settings>();

        // The Pipeline provider section should be shown, not the default Issue provider section
        Assert.Contains("+ Add CI connection", component.Markup);
        Assert.DoesNotContain("+ Add issue tracker", component.Markup);
    }

    [Fact]
    public void Settings_SectionFromQuery_OnParametersSet_UpdatesSection()
    {
        // Arrange: render with the default section (Issue trackers)
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("http://localhost/settings");
        var component = Render<Settings>();
        Assert.Contains("Issue trackers", component.Markup);

        // Act: simulate in-app navigation (Back/Forward/NavLink) by navigating with the bUnit
        // FakeNavigationManager. bUnit's FakeNavigationManager raises LocationChanged, which Blazor
        // re-supplies SupplyParameterFromQuery parameters, triggering OnParametersSetAsync on the
        // already-rendered component instance.
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersRepository}");

        // Assert: the displayed section has updated on the same component instance
        Assert.Contains("+ Add repository connection", component.Markup);
    }

    [Fact]
    public void Settings_NoSectionQuery_MarksOnlyIssueNodeActive()
    {
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("http://localhost/settings");

        var component = Render<Settings>();

        // /settings shows the Issue section, so exactly that node is highlighted. In .NET 10 a NavLink with
        // NavLinkMatch.All ignores the query string, so every "settings?section=…" node used to be active.
        var active = Assert.Single(component.FindAll("a.tree-node.active"));
        Assert.Equal("Issue trackers", active.TextContent.Trim());
        Assert.Equal("page", active.GetAttribute("aria-current"));
    }

    [Fact]
    public void Settings_SectionQuery_MarksOnlyThatNodeActive()
    {
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersRepository}");

        var component = Render<Settings>();

        var active = Assert.Single(component.FindAll("a.tree-node.active"));
        Assert.Equal("Repositories", active.TextContent.Trim());
    }

    [Fact]
    public void Settings_NavigatingToBareSettings_ResetsToDefaultSection()
    {
        // The sidebar "Settings" link points at /settings without a section. Following it from another
        // section must show the default section again instead of keeping the previous one.
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo($"http://localhost/settings?section={SettingsNodes.ProvidersRepository}");
        var component = Render<Settings>();
        Assert.Contains("+ Add repository connection", component.Markup);

        nav.NavigateTo("http://localhost/settings");

        Assert.Contains("+ Add issue tracker", component.Markup);
        var active = Assert.Single(component.FindAll("a.tree-node.active"));
        Assert.Equal("Issue trackers", active.TextContent.Trim());
    }
}
