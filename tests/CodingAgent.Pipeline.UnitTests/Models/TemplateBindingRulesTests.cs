using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Tests for <see cref="TemplateBindingRules"/>: among enabled templates, a repository and an issue tracker
/// each belong to one template, and a name is unique within its project.
/// </summary>
public class TemplateBindingRulesTests
{
    private const string ProjectA = "project-a";
    private const string ProjectB = "project-b";

    private static PipelineJobTemplate Template(
        string id, string name, string issue, string repo, bool enabled = true) => new()
    {
        Id = id, Name = name, IssueProviderId = issue, RepoProviderId = repo, Enabled = enabled
    };

    private static PipelineProject Project(string id, params string[] templateIds) => new()
    {
        Id = id, Name = id, TemplateIds = templateIds
    };

    [Fact]
    public void Validate_UniqueTemplate_IsAccepted()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", "issues-2", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectA, [existing], [Project(ProjectA, "t1")], [])
            .Should().BeNull();
    }

    [Fact]
    public void Validate_RepositoryOfAnotherEnabledTemplate_IsRefused()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", "issues-2", "repo-1");

        TemplateBindingRules.Validate(candidate, ProjectB, [existing], [Project(ProjectA, "t1"), Project(ProjectB)], [])
            .Should().Contain("repository").And.Contain("\"Api\"");
    }

    [Fact]
    public void Validate_TrackerOfAnotherEnabledTemplate_IsRefused()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", "issues-1", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectB, [existing], [Project(ProjectA, "t1"), Project(ProjectB)], [])
            .Should().Contain("issue tracker").And.Contain("\"Api\"");
    }

    [Theory]
    [InlineData("issues-2", "repo-1", "This repository is already connected in another project. Ask a global admin.")]
    [InlineData("issues-1", "repo-2", "This issue tracker is already connected in another project. Ask a global admin.")]
    public void Validate_ATemplateTheUserCannotRead_IsNotNamed(string issue, string repo, string expected)
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", issue, repo);
        string? Validate(Func<string, bool>? mayName) =>
            TemplateBindingRules.Validate(candidate, ProjectB, [existing], [Project(ProjectA, "t1"), Project(ProjectB)], [], mayName);

        Validate(id => id != "t1").Should().Be(expected);
        Validate(id => id == "t1").Should().Contain("\"Api\"");
    }

    [Theory]
    [InlineData("Api")]
    [InlineData(" api ")]
    public void Validate_NameOfAnotherEnabledTemplateInTheSameProject_IsRefused(string name)
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", name, "issues-2", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectA, [existing], [Project(ProjectA, "t1")], [])
            .Should().Contain("unique within a project");
    }

    [Fact]
    public void Validate_SameNameInAnotherProject_IsAccepted()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Api", "issues-2", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectB, [existing], [Project(ProjectA, "t1"), Project(ProjectB)], [])
            .Should().BeNull();
    }

    [Fact]
    public void Validate_DisabledCandidate_IsAccepted_SoAConflictCanBeSwitchedOff()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Api", "issues-1", "repo-1", enabled: false);

        TemplateBindingRules.Validate(candidate, ProjectA, [existing, candidate], [Project(ProjectA, "t1", "t2")], [])
            .Should().BeNull();
    }

    [Fact]
    public void Validate_ConflictWithADisabledTemplate_IsAccepted()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1", enabled: false);
        var candidate = Template("t2", "Api", "issues-1", "repo-1");

        TemplateBindingRules.Validate(candidate, ProjectA, [existing], [Project(ProjectA, "t1")], [])
            .Should().BeNull();
    }

    [Fact]
    public void Validate_TheTemplateItself_IsNotAConflict()
    {
        var saved = Template("t1", "Api", "issues-1", "repo-1");
        var edited = saved with { ReviewEnabled = false };

        TemplateBindingRules.Validate(edited, ProjectA, [saved], [Project(ProjectA, "t1")], [])
            .Should().BeNull();
    }

    [Fact]
    public void Validate_EditedNameBrainAndCi_AreAccepted()
    {
        var saved = Template("t1", "Api", "issues-1", "repo-1");
        var edited = saved with { Name = "Api v2", BrainProviderId = "brain-1", BrainReadOnly = true, PipelineProviderId = "ci-1" };

        TemplateBindingRules.Validate(edited, ProjectA, [saved], [Project(ProjectA, "t1")], [])
            .Should().BeNull();
    }

    [Theory]
    [InlineData("issues-2", "repo-1")]
    [InlineData("issues-1", "repo-2")]
    public void Validate_ChangedRepositoryOrTrackerOfASavedTemplate_IsRefused(string issue, string repo)
    {
        var saved = Template("t1", "Api", "issues-1", "repo-1", enabled: false);
        var edited = saved with { IssueProviderId = issue, RepoProviderId = repo };

        TemplateBindingRules.Validate(edited, ProjectA, [saved], [Project(ProjectA, "t1")], [])
            .Should().Be("A template keeps its repository and issue tracker. To use another one, add a new template.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EmptyName_IsRefused(string name)
    {
        TemplateBindingRules.Validate(Template("t1", name, "issues-1", "repo-1"), ProjectA, [], [Project(ProjectA)], [])
            .Should().Be("A template needs a name.");
    }

    [Fact]
    public void FindConflicts_ReportsEachGroupOfEnabledTemplates()
    {
        var templates = new[]
        {
            Template("t1", "Api", "issues-1", "repo-1"),
            Template("t2", "Api copy", "issues-2", "repo-1"),
            Template("t3", "Web", "issues-3", "repo-3"),
            Template("t4", "web", "issues-4", "repo-4"),
            Template("t5", "Off", "issues-3", "repo-5", enabled: false),
        };
        var projects = new[] { Project(ProjectA, "t1", "t3", "t4"), Project(ProjectB, "t2", "t5") };

        var conflicts = TemplateBindingRules.FindConflicts(templates, projects, []);

        conflicts.Should().HaveCount(2);
        conflicts.Should().Contain(c => c.Contains("\"Api\"") && c.Contains("\"Api copy\"") && c.Contains("same repository"));
        conflicts.Should().Contain(c => c.Contains("\"Web\"") && c.Contains("\"web\"") && c.Contains($"project \"{ProjectA}\""));
    }

    [Fact]
    public void FindConflicts_NoConflicts_ReturnsEmpty()
    {
        var templates = new[]
        {
            Template("t1", "Api", "issues-1", "repo-1"),
            Template("t2", "Web", "issues-2", "repo-2"),
        };

        TemplateBindingRules.FindConflicts(templates, [Project(ProjectA, "t1", "t2")], []).Should().BeEmpty();
    }

    // ── One repository through two connections (#5073) ─────────────────────

    private static ProviderConfig Connection(string id, ProviderKind kind, string repo) => new()
    {
        Id = id, DisplayName = $"{kind} {id}", Kind = kind, ProviderType = ProviderTypes.GitHub,
        Settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = repo, [ProviderSettingKeys.PrivateKeyBase64] = $"key-{id}"
        }
    };

    [Fact]
    public void Validate_RepositoryThroughAnotherConnection_IsRefused()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", "issues-2", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectB, [existing], [Project(ProjectA, "t1"), Project(ProjectB)],
                [Connection("repo-1", ProviderKind.Repository, "api"), Connection("repo-2", ProviderKind.Repository, "api")])
            .Should().Be("The repository is already used by the enabled template \"Api\". A repository belongs to one enabled template.");
    }

    [Fact]
    public void Validate_TrackerThroughAnotherConnection_IsRefused()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", "issues-2", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectB, [existing], [Project(ProjectA, "t1"), Project(ProjectB)],
                [Connection("issues-1", ProviderKind.Issue, "api"), Connection("issues-2", ProviderKind.Issue, "api")])
            .Should().Be("The issue tracker is already used by the enabled template \"Api\". An issue tracker belongs to one enabled template.");
    }

    [Fact]
    public void FindConflicts_OneTrackerThroughTwoConnections_IsReported()
    {
        var templates = new[] { Template("t1", "Api", "issues-1", "repo-1"), Template("t2", "Web", "issues-2", "repo-2"), Template("t3", "Docs", "issues-3", "repo-3") };

        TemplateBindingRules.FindConflicts(templates, [Project(ProjectA, "t1", "t3"), Project(ProjectB, "t2")],
            [
                Connection("issues-1", ProviderKind.Issue, "api"), Connection("issues-2", ProviderKind.Issue, "api"),
                Connection("issues-3", ProviderKind.Issue, "docs"),
            ])
            .Should().Equal("Templates \"Api\", \"Web\" use the same issue tracker.");
    }

    [Fact]
    public void Validate_ConnectionsToDifferentRepositories_AreAccepted()
    {
        var existing = Template("t1", "Api", "issues-1", "repo-1");
        var candidate = Template("t2", "Web", "issues-2", "repo-2");

        TemplateBindingRules.Validate(candidate, ProjectA, [existing], [Project(ProjectA, "t1")],
            [
                Connection("repo-1", ProviderKind.Repository, "api"), Connection("repo-2", ProviderKind.Repository, "web"),
                Connection("issues-1", ProviderKind.Issue, "api"), Connection("issues-2", ProviderKind.Issue, "web"),
            ])
            .Should().BeNull();
    }

    [Fact]
    public void Validate_RepositoryAndTrackerOfOneTemplateInTheSamePlace_IsAccepted()
    {
        var candidate = Template("t1", "Api", "issues-1", "repo-1");

        TemplateBindingRules.Validate(candidate, ProjectA, [], [Project(ProjectA)],
                [Connection("repo-1", ProviderKind.Repository, "api"), Connection("issues-1", ProviderKind.Issue, "api")])
            .Should().BeNull();
    }

    [Fact]
    public void FindConflicts_TwoConnectionsToOneRepository_AreReported()
    {
        var templates = new[] { Template("t1", "Api", "issues-1", "repo-1"), Template("t2", "Api copy", "issues-2", "repo-2") };

        var conflicts = TemplateBindingRules.FindConflicts(templates, [Project(ProjectA, "t1", "t2")],
            [Connection("repo-1", ProviderKind.Repository, "api"), Connection("repo-2", ProviderKind.Repository, "api")]);

        conflicts.Should().ContainSingle()
            .Which.Should().Contain("use the same repository").And.Contain("\"Api\"").And.Contain("\"Api copy\"");
    }

    [Fact]
    public void TemplateOrder_SortsByNameIgnoringCase_ThenExactName_ThenId()
    {
        var items = new[] { ("b", "beta"), ("a2", "alpha"), ("c", "Gamma"), ("a1", "Alpha"), ("a0", "alpha") };

        TemplateOrder.ByName(items, i => i.Item2, i => i.Item1).Select(i => i.Item1)
            .Should().Equal("a1", "a0", "a2", "b", "c");
    }
}
