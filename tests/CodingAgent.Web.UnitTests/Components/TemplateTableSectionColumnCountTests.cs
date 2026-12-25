using AwesomeAssertions;
using Bunit;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Serilog;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The table on the Pipelines page is for running pipelines: which connections one has, and moving or removing it, is on the
/// project's Pipelines tab. Everyone sees the same columns, and the rows below a pipeline span them.
/// </summary>
public class TemplateTableSectionColumnCountTests : BunitContext
{
    private static readonly string TemplateId = "t-col-1";
    private static readonly string IssueProviderId = "ip-col-1";
    private static readonly string RepoProviderId = "rp-col-1";

    private static PipelineJobTemplate DefaultTemplate => new()
    {
        Id = TemplateId,
        Name = "Test Template",
        IssueProviderId = IssueProviderId,
        RepoProviderId = RepoProviderId,
        ImplementationEnabled = true,
        ReviewEnabled = true,
        DecompositionEnabled = false,
        HousekeepingEnabled = false,
        Enabled = true,
    };

    private static PipelineProject DefaultProject => new()
    {
        Id = "proj-col-1",
        Name = "Test Project",
        TemplateIds = [TemplateId],
    };

    private static List<ProviderConfig> IssueProviders =>
    [
        new ProviderConfig { Id = IssueProviderId, DisplayName = "Issue Provider", Kind = ProviderKind.Issue, ProviderType = "GitHub" }
    ];

    private static List<ProviderConfig> RepoProviders =>
    [
        new ProviderConfig { Id = RepoProviderId, DisplayName = "Repo Provider", Kind = ProviderKind.Repository, ProviderType = "GitHub" }
    ];

    public TemplateTableSectionColumnCountTests()
    {
        var mockLogger = new Mock<ILogger>();
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.UiAgentClientStub.With().Object);
    }

    private IRenderedComponent<TemplateTableSection> RenderSection(bool isLoopActive, bool canEdit = true) =>
        Render<TemplateTableSection>(p => p
            .Add(s => s.Templates, new List<PipelineJobTemplate> { DefaultTemplate })
            .Add(s => s.Projects, new List<PipelineProject> { DefaultProject })
            .Add(s => s.IssueProviders, IssueProviders)
            .Add(s => s.RepoProviders, RepoProviders)
            .Add(s => s.IsLoopActive, isLoopActive)
            .Add(s => s.CanEdit, canEdit)
            .Add(s => s.RecentlyToggled, new HashSet<string>())
            .Add(s => s.TemplateStatuses, new Dictionary<string, ConfigStatusSnapshot>())
            .Add(s => s.QualityGateConfigs, [])
            .Add(s => s.ReviewerConfigs, []));

    [Fact]
    public async Task TheFeatureRow_SpansTheTable()
    {
        var cut = RenderSection(isLoopActive: true, canEdit: true);

        // Expand the feature-config row by clicking the feature-badge-bar button.
        var expandButton = cut.Find("button.feature-badge-bar");
        await expandButton.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var featureRow = cut.Find("tr.feature-config-row");
        var td = featureRow.QuerySelector("td[colspan]");
        td.Should().NotBeNull("the feature-config row must contain a colspan td");
        td!.GetAttribute("colspan").Should().Be(cut.FindAll("thead th").Count.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryoneSeesTheSameColumns_WithoutActions(bool canEdit)
    {
        var cut = RenderSection(isLoopActive: true, canEdit);

        cut.FindAll("thead th").Select(th => th.TextContent.Trim()).Should().Equal("Name", "Features", "Enabled", "Status");
        cut.FindAll("tbody .btn-edit, tbody .btn-delete").Should().BeEmpty();
    }

    [Fact]
    public void WhoeverAdministersAProject_GetsTheLinkToItsConnections()
    {
        var cut = RenderSection(isLoopActive: false);
        cut.FindAll("[data-testid=set-up-link]").Should().BeEmpty();

        cut.Render(p => p.Add(s => s.AddTargets, [DefaultProject]));

        cut.Find("[data-testid=set-up-link]").GetAttribute("href").Should().Be($"projects/{DefaultProject.Id}?tab=pipelines");
    }
}
