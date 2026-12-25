using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="ConnectionReferences"/>: what keeps a connection from being deleted.</summary>
public class ConnectionReferencesTests
{
    private static PipelineJobTemplate Template(string name, string repo = "other-repo", string issue = "other-issues",
        string? brain = null, string? ci = null, bool enabled = true) => new()
    {
        Id = name, Name = name, RepoProviderId = repo, IssueProviderId = issue, BrainProviderId = brain, PipelineProviderId = ci, Enabled = enabled
    };

    [Fact]
    public void Find_NamesEveryUse_TemplatesFirst_ByName()
    {
        var templates = new[] { Template("Web", repo: "c1"), Template("api", issue: "c1", brain: "c1", ci: "c1") };
        var projects = new[] { new PipelineProject { Id = "p1", Name = "Shop", EpicIssueProviderId = "c1" } };

        ConnectionReferences.Find("c1", templates, projects).Should().Equal(
            "template \"api\" (issue tracker)",
            "template \"api\" (brain)",
            "template \"api\" (CI)",
            "template \"Web\" (repository)",
            "project \"Shop\" (epic tracker)");
    }

    [Fact]
    public void Find_DisabledTemplatesAndProjects_Count()
    {
        var templates = new[] { Template("Api", repo: "c1", enabled: false) };
        var projects = new[] { new PipelineProject { Id = "p1", Name = "Shop", EpicIssueProviderId = "c1", Enabled = false } };

        ConnectionReferences.Find("c1", templates, projects)
            .Should().Equal("template \"Api\" (repository)", "project \"Shop\" (epic tracker)");
    }

    [Fact]
    public void Find_UnusedConnection_IsEmpty() =>
        ConnectionReferences.Find("c1", [Template("Api")], [new PipelineProject { Id = "p1", Name = "Shop" }]).Should().BeEmpty();

    [Fact]
    public void RefusalText_NamesTheConnectionAndItsUses() =>
        ConnectionReferences.RefusalText("Shop brain", ["template \"Api\" (brain)", "project \"Shop\" (epic tracker)"]).Should().Be(
            "Connection 'Shop brain' cannot be deleted while it is in use: template \"Api\" (brain), project \"Shop\" (epic tracker). Remove these uses first.");
}
