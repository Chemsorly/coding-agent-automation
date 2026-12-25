using Microsoft.Extensions.DependencyInjection;
using CodingAgent.Web.Ui;
using AngleSharp.Dom;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.AspNetCore.Components;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Every setting has a field on a settings page, and every setting a project can override can be added on the project's
/// Settings tab. Fields mark the setting they edit with <c>data-setting</c>; a setting added without a field, or a field
/// left behind for a removed setting, fails here.
/// </summary>
public class SettingsCoverageTests : BunitContext
{
    /// <summary>Not operator settings, so no page offers them (see <see cref="PipelineConfiguration"/>).</summary>
    private static readonly string[] InternalSettings =
    [
        nameof(PipelineConfiguration.ClosedLoopAutoStart),
        nameof(PipelineConfiguration.LoopResumeRequestedAt),
        nameof(PipelineConfiguration.PipelineInjectedPaths),
        nameof(PipelineConfiguration.TransientRetryDelay),
        nameof(PipelineConfiguration.WorkspaceBaseDirectory),
    ];

    private readonly Mock<IUiSettingsClient> _configClient = new();
    private readonly Mock<IUiProviderClient> _providerClient = new();

    public SettingsCoverageTests()
    {
        _configClient.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        _configClient.Setup(c => c.GetAgentRoutingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiAgentRoutingPage(new AgentRouting(), [], []));
    }

    [Fact]
    public void EverySetting_HasAFieldOnASettingsPage()
    {
        var offered = new List<string>();
        offered.AddRange(SettingsOn(Render<PipelineGeneralSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelineLoopSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelinePromptsSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelineDecompositionSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelineCiSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelineCodeReviewSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelineConsolidationSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<PipelineTriageSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<IssueImagesSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<RetentionDeliverySection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        offered.AddRange(SettingsOn(Render<AgentRoutingSection>(p => p
            .Add(s => s.SettingsClient, _configClient.Object)
            .Add(s => s.ModelListClient, Mock.Of<IUiModelListClient>()))));

        var settings = PipelineSettingsValidator.SettingPaths();
        settings.Except(InternalSettings).Except(offered).Should().BeEmpty(
            "every setting needs a field on a settings page (or, if it is not an operator setting, an entry in InternalSettings)");
        offered.Except(settings).Should().BeEmpty("a field must edit an existing setting");
        offered.Should().OnlyHaveUniqueItems("each setting is edited in one place");
    }

    [Fact]
    public void SystemPages_HoldNoSettingAProjectCanOverride()
    {
        // Settings → System is what applies to the whole installation; an overridable setting belongs under Pipeline
        // defaults, where its "per project" mark and the project tab's override are found.
        var onSystemPages = new List<string>();
        onSystemPages.AddRange(SettingsOn(Render<PipelineLoopSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        onSystemPages.AddRange(SettingsOn(Render<IssueImagesSection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));
        onSystemPages.AddRange(SettingsOn(Render<RetentionDeliverySection>(p => p.Add(s => s.ConfigClient, _configClient.Object))));

        onSystemPages.Should().NotBeEmpty();
        onSystemPages.Intersect(PipelineSettingsValidator.ProjectOverridablePaths()).Should().BeEmpty();
    }

    [Fact]
    public void EveryProjectOverridableSetting_HasAFieldOnTheProjectSettingsTab()
    {
        var project = new PipelineProject { Id = "p-1", Name = "Product" };
        _configClient.Setup(c => c.GetProjectByIdAsync("p-1", It.IsAny<CancellationToken>())).ReturnsAsync(project);
        Services.AddSingleton(Mock.Of<IUiProviderClient>(c =>
            c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig>())));
        Services.AddSingleton(ProjectPageClients.UiConfig().Object);
        Services.AddSingleton(ProjectPageClients.Connections().Object);
        _configClient.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<PipelineJobTemplate>());
        _configClient.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<PipelineProject> { project });
        // Global admin needed so all settings fields (including BrainReadOnly, BrainConsolidationReviewEnabled)
        // are rendered. Without this, those two fields are hidden for non-admins.
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));

        var cut = Render<ProjectDetailSection>(p => p
            .Add(s => s.ProjectId, "p-1")
            .Add(s => s.ConfigClient, _configClient.Object));
        cut.FindAll(".tab-btn").Single(b => b.TextContent.Trim() == "Settings").Click();

        cut.Find("[data-testid=add-override]").Click();
        var offered = cut.FindAll("[data-add-setting]").Select(e => e.GetAttribute("data-add-setting")!).ToList();

        offered.Should().BeEquivalentTo(PipelineSettingsValidator.ProjectOverridablePaths(),
            "the project Settings tab offers exactly the settings a project can override");
    }

    /// <summary>The settings a rendered page offers, with every "Advanced settings" block expanded.</summary>
    private static List<string> SettingsOn<TComponent>(IRenderedComponent<TComponent> cut) where TComponent : IComponent
    {
        IElement? collapsed;
        while ((collapsed = cut.FindAll(".advanced-toggle").FirstOrDefault(t => t.QuerySelector(".toggle-chevron.expanded") is null)) is not null)
            collapsed.Click();

        return cut.FindAll("[data-setting]").Select(e => e.GetAttribute("data-setting")!).ToList();
    }
}
