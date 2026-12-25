using AwesomeAssertions;
using Bunit;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Serilog;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The Pipelines page warns about templates saved before the binding rules were enforced
/// (<see cref="TemplateBindingRules"/>): a repository or an issue tracker used by two enabled templates,
/// or two enabled templates with the same name in one project.
/// </summary>
public class TemplateTableSectionBindingConflictTests : BunitContext
{
    public TemplateTableSectionBindingConflictTests()
    {
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.UiAgentClientStub.With().Object);
    }

    private static PipelineJobTemplate Template(string id, string name, string repo, bool enabled = true) => new()
    {
        Id = id, Name = name, IssueProviderId = $"issues-{id}", RepoProviderId = repo, Enabled = enabled
    };

    private IRenderedComponent<TemplateTableSection> RenderSection(params PipelineJobTemplate[] templates) =>
        RenderSection([], templates);

    private IRenderedComponent<TemplateTableSection> RenderSection(
        List<ProviderConfig> repoProviders, params PipelineJobTemplate[] templates) => RenderSection(repoProviders, [], templates);

    private IRenderedComponent<TemplateTableSection> RenderSection(
        List<ProviderConfig> repoProviders, List<ProviderConfig> issueProviders, params PipelineJobTemplate[] templates) =>
        Render<TemplateTableSection>(p => p
            .Add(s => s.Templates, templates.ToList())
            .Add(s => s.Projects, new List<PipelineProject>
            {
                new() { Id = "proj-1", Name = "Product", TemplateIds = templates.Select(t => t.Id).ToList() }
            })
            .Add(s => s.IssueProviders, issueProviders)
            .Add(s => s.RepoProviders, repoProviders)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.RecentlyToggled, new HashSet<string>())
            .Add(s => s.TemplateStatuses, new Dictionary<string, ConfigStatusSnapshot>())
            .Add(s => s.QualityGateConfigs, [])
            .Add(s => s.ReviewerConfigs, []));

    [Fact]
    public void TwoEnabledTemplatesOnOneRepository_ShowTheWarning()
    {
        var cut = RenderSection(Template("t1", "Api", "repo-1"), Template("t2", "Api again", "repo-1"));

        var banner = cut.Find(".pipeline-warning-banner");
        banner.TextContent.Should().Contain("\"Api\"").And.Contain("\"Api again\"").And.Contain("same repository");
    }

    private static List<ProviderConfig> ToOnePlace(ProviderKind kind, params string[] ids) => ids.Select(id => new ProviderConfig
    {
        Id = id, DisplayName = id, Kind = kind, ProviderType = ProviderTypes.GitHub,
        Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "api" }
    }).ToList();

    [Fact]
    public void TwoConnectionsToOneTracker_ShowTheWarning()
    {
        var cut = RenderSection([], ToOnePlace(ProviderKind.Issue, "issues-t1", "issues-t2"), Template("t1", "Api", "repo-1"), Template("t2", "Web", "repo-2"));

        cut.Find(".pipeline-warning-banner").TextContent
            .Should().Contain("\"Api\"").And.Contain("\"Web\"").And.Contain("same issue tracker");
    }

    [Fact]
    public void TwoConnectionsToOneRepository_ShowTheWarning()
    {
        var cut = RenderSection(ToOnePlace(ProviderKind.Repository, "repo-1", "repo-2"), Template("t1", "Api", "repo-1"), Template("t2", "Api again", "repo-2"));

        cut.Find(".pipeline-warning-banner").TextContent
            .Should().Contain("\"Api\"").And.Contain("\"Api again\"").And.Contain("same repository");
    }

    [Fact]
    public void ConflictWithADisabledTemplate_ShowsNoWarning()
    {
        var cut = RenderSection(Template("t1", "Api", "repo-1"), Template("t2", "Api again", "repo-1", enabled: false));

        cut.FindAll(".pipeline-warning-banner").Should().BeEmpty();
    }
}
