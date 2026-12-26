using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the SettingsTreeNav component: the groups in setup order, their nodes and links,
/// expand/collapse and the active node. Tree nodes are plain &lt;a&gt; elements and group headers are &lt;button&gt;s.
/// </summary>
public class SettingsTreeNavComponentTests : BunitContext
{
    private static readonly string[] Groups = ["Connections", "Agents", "Projects", "Pipeline defaults", "Quality", "System"];

    public SettingsTreeNavComponentTests()
    {
        var mockConfigClient = new Mock<CodingAgent.Web.Ui.IUiSettingsClient>();
        mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineProject>());
        Services.AddSingleton(mockConfigClient.Object);
    }

    [Fact]
    public void Groups_FollowTheSetupOrder()
    {
        var cut = Render<SettingsTreeNav>();

        // Connections, then the agents that work on them, then the projects that use both.
        cut.FindAll("button.tree-group-header").Select(h => h.TextContent.Trim()).Should().Equal(Groups);
    }

    [Fact]
    public void EachGroup_HasItsNodesInOrder()
    {
        var cut = Render<SettingsTreeNav>();

        GroupNodes(cut, "Connections").Should().Equal("Issue trackers", "Repositories", "CI");
        GroupNodes(cut, "Agents").Should().Equal("Profiles", "Routing", "Capacity", "Credentials");
        GroupNodes(cut, "Projects").Should().Equal("Manage");
        // The same order as the project page's Settings tab, so a default and its override are found in one place.
        GroupNodes(cut, "Pipeline defaults").Should().Equal(
            "General", "External CI", "Code review", "Decomposition", "Consolidation", "Triage", "Prompts");
        GroupNodes(cut, "Quality").Should().Equal("Quality gates", "Reviewers");
        GroupNodes(cut, "System").Should().Equal("Pipeline loop", "Issue images", "Retention & delivery", "Notifications", "Import / Export");
    }

    [Theory]
    [InlineData("Issue trackers", SettingsNodes.ProvidersIssue)]
    [InlineData("CI", SettingsNodes.ProvidersPipeline)]
    [InlineData("Profiles", SettingsNodes.AgentProfiles)]
    [InlineData("General", SettingsNodes.PipelineGeneral)]
    [InlineData("Pipeline loop", SettingsNodes.PipelineLoop)]
    [InlineData("Issue images", SettingsNodes.IssueImages)]
    [InlineData("Retention & delivery", SettingsNodes.RetentionDelivery)]
    [InlineData("Notifications", SettingsNodes.Notifications)]
    [InlineData("Import / Export", SettingsNodes.ConfigImportExport)]
    public void Node_LinksToItsSection(string label, string section)
    {
        var cut = Render<SettingsTreeNav>();

        var node = cut.FindAll("a.tree-node").Single(n => n.TextContent.Trim() == label);
        node.GetAttribute("href").Should().Be($"settings?section={Uri.EscapeDataString(section)}");
    }

    [Fact]
    public void ProjectNodes_FollowManage_AndLinkToTheProjectPage()
    {
        var mockConfigClient = new Mock<CodingAgent.Web.Ui.IUiSettingsClient>();
        mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new PipelineProject { Id = "p-1", Name = "Alpha" } });
        Services.AddSingleton(mockConfigClient.Object);

        var cut = Render<SettingsTreeNav>();

        GroupNodes(cut, "Projects").Should().Equal("Manage", "Alpha");
        cut.FindAll("a.tree-node").Single(n => n.TextContent.Trim() == "Alpha").GetAttribute("href").Should().Be("/projects/p-1");
    }

    [Fact]
    public void TheFormerAdvancedNode_IsGone()
    {
        var cut = Render<SettingsTreeNav>();

        cut.FindAll("a.tree-node").Should().NotContain(n => n.TextContent.Trim() == "Advanced");
        cut.Markup.Should().NotContain("Global Defaults").And.NotContain("Label Routing");
    }

    [Fact]
    public void GroupHeaders_AreButtons_ExpandedByDefault_WithADownChevron()
    {
        var cut = Render<SettingsTreeNav>();

        var headers = cut.FindAll("button.tree-group-header");
        headers.Should().HaveCount(Groups.Length);
        headers.Should().AllSatisfy(h => h.GetAttribute("aria-expanded").Should().Be("true"));
        cut.FindAll(".tree-group-children").Should().HaveCount(Groups.Length);
        cut.FindAll(".tree-chevron").Should().AllSatisfy(c => c.QuerySelector("[data-icon='chevron-down']").Should().NotBeNull());
    }

    [Fact]
    public async Task ClickingAGroupHeader_CollapsesOnlyThatGroup()
    {
        var cut = Render<SettingsTreeNav>();

        await cut.InvokeAsync(() => Header(cut, "Connections").Click());

        Header(cut, "Connections").GetAttribute("aria-expanded").Should().Be("false");
        Header(cut, "Connections").QuerySelector("[data-icon='chevron-right']").Should().NotBeNull();
        cut.FindAll(".tree-group-children").Should().HaveCount(Groups.Length - 1);
        cut.FindAll("a.tree-node").Should().NotContain(n => n.TextContent.Trim() == "Issue trackers");
    }

    [Fact]
    public async Task ClickingACollapsedHeader_ExpandsItAgain()
    {
        var cut = Render<SettingsTreeNav>();

        await cut.InvokeAsync(() => Header(cut, "Pipeline defaults").Click());
        await cut.InvokeAsync(() => Header(cut, "Pipeline defaults").Click());

        GroupNodes(cut, "Pipeline defaults").Should().Contain("General");
    }

    [Fact]
    public void SelectedNode_IsTheOnlyActiveNode()
    {
        var cut = Render<SettingsTreeNav>(p => p.Add(t => t.SelectedNode, SettingsNodes.PipelineLoop));

        var active = cut.FindAll("a.tree-node.active").Should().ContainSingle().Subject;
        active.TextContent.Trim().Should().Be("Pipeline loop");
        active.GetAttribute("aria-current").Should().Be("page");
        cut.FindAll("a.tree-node:not(.active)").Should().AllSatisfy(n => n.GetAttribute("aria-current").Should().BeNull());
    }

    [Fact]
    public void NoSelectedNode_HasNoActiveNode()
    {
        var cut = Render<SettingsTreeNav>();

        cut.FindAll("a.tree-node.active").Should().BeEmpty();
    }

    [Fact]
    public void SelectedProjectNode_IsActive()
    {
        var mockConfigClient = new Mock<CodingAgent.Web.Ui.IUiSettingsClient>();
        mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new PipelineProject { Id = "p-1", Name = "Alpha" } });
        Services.AddSingleton(mockConfigClient.Object);

        var cut = Render<SettingsTreeNav>(p => p.Add(t => t.SelectedNode, SettingsNodes.ForProject("p-1")));

        var active = cut.FindAll("a.tree-node.active").Should().ContainSingle().Subject;
        active.TextContent.Trim().Should().Be("Alpha");
    }

    [Theory]
    [InlineData(SettingsNodes.AgentRouting, "Agents · Routing")]
    [InlineData(SettingsNodes.PipelineGeneral, "Pipeline defaults · General")]
    [InlineData(null, "Settings menu")]
    public void MenuToggle_NamesTheSelectedSection(string? selected, string label)
    {
        var cut = Render<SettingsTreeNav>(p => p.Add(t => t.SelectedNode, selected));

        cut.Find("[data-testid='settings-tree-toggle']").TextContent.Trim().Should().Be(label);
    }

    [Fact]
    public void MenuToggle_NamesTheSelectedProject()
    {
        var mockConfigClient = new Mock<CodingAgent.Web.Ui.IUiSettingsClient>();
        mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new PipelineProject { Id = "p-1", Name = "Alpha" } });
        Services.AddSingleton(mockConfigClient.Object);

        var cut = Render<SettingsTreeNav>(p => p.Add(t => t.SelectedNode, SettingsNodes.ForProject("p-1")));

        cut.Find("[data-testid='settings-tree-toggle']").TextContent.Trim().Should().Be("Projects · Alpha");
    }

    [Fact]
    public void MenuToggle_OpensTheMenu_AndChoosingASectionClosesIt()
    {
        var cut = Render<SettingsTreeNav>(p => p.Add(t => t.SelectedNode, SettingsNodes.AgentRouting));
        cut.Find(".settings-tree").ClassList.Should().NotContain("is-open");
        cut.Find("[data-testid='settings-tree-toggle']").GetAttribute("aria-expanded").Should().Be("false");

        cut.Find("[data-testid='settings-tree-toggle']").Click();

        cut.Find(".settings-tree").ClassList.Should().Contain("is-open");
        cut.Find("[data-testid='settings-tree-toggle']").GetAttribute("aria-expanded").Should().Be("true");

        cut.FindAll("a.tree-node").Single(n => n.TextContent.Trim() == "Capacity").Click();

        cut.Find(".settings-tree").ClassList.Should().NotContain("is-open");
    }

    [Fact]
    public void MenuToggle_SecondClickClosesTheMenu_AndTheChevronFollows()
    {
        var cut = Render<SettingsTreeNav>();
        MenuToggle(cut).GetAttribute("type").Should().Be("button");
        MenuToggle(cut).ClassList.Should().Contain("settings-tree-toggle", "cockpit.css hides and styles the button by this class");
        MenuToggle(cut).QuerySelector("[data-icon='chevron-right']").Should().NotBeNull();

        MenuToggle(cut).Click();

        MenuToggle(cut).QuerySelector("[data-icon='chevron-down']").Should().NotBeNull();

        MenuToggle(cut).Click();

        cut.Find(".settings-tree").ClassList.Should().NotContain("is-open");
        MenuToggle(cut).GetAttribute("aria-expanded").Should().Be("false");
        MenuToggle(cut).QuerySelector("[data-icon='chevron-right']").Should().NotBeNull();
    }

    [Fact]
    public void ChoosingAProject_ClosesTheMenu()
    {
        AddProjects(new PipelineProject { Id = "p-1", Name = "Alpha" });
        var cut = Render<SettingsTreeNav>();
        MenuToggle(cut).Click();
        cut.Find(".settings-tree").ClassList.Should().Contain("is-open");

        cut.Find("a.tree-node[href='/projects/p-1']").Click();

        cut.Find(".settings-tree").ClassList.Should().NotContain("is-open");
    }

    [Theory]
    [InlineData("p-2", "Projects · Beta")]
    [InlineData("gone", "Settings menu")]
    public void MenuToggle_NamesOnlyTheProjectThatIsSelected(string projectId, string label)
    {
        AddProjects(
            new PipelineProject { Id = "p-1", Name = "Alpha" },
            new PipelineProject { Id = "p-2", Name = "Beta" });

        var cut = Render<SettingsTreeNav>(p => p.Add(t => t.SelectedNode, SettingsNodes.ForProject(projectId)));

        MenuToggle(cut).TextContent.Trim().Should().Be(label);
    }

    private void AddProjects(params PipelineProject[] projects)
    {
        var mockConfigClient = new Mock<CodingAgent.Web.Ui.IUiSettingsClient>();
        mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(projects);
        Services.AddSingleton(mockConfigClient.Object);
    }

    private static AngleSharp.Dom.IElement MenuToggle(IRenderedComponent<SettingsTreeNav> cut) =>
        cut.Find("[data-testid='settings-tree-toggle']");

    private static AngleSharp.Dom.IElement Header(IRenderedComponent<SettingsTreeNav> cut, string group) =>
        cut.FindAll("button.tree-group-header").Single(h => h.TextContent.Trim() == group);

    private static List<string> GroupNodes(IRenderedComponent<SettingsTreeNav> cut, string group) =>
        cut.FindAll(".tree-group")
            .Single(g => g.QuerySelector("button.tree-group-header")!.TextContent.Trim() == group)
            .QuerySelectorAll(".tree-group-children a")
            .Select(a => a.TextContent.Trim())
            .ToList();
}
