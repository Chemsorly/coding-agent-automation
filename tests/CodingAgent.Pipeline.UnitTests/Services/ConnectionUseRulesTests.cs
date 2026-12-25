using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="ConnectionUseRules"/>: which connection a template or an epic tracker may name.</summary>
public class ConnectionUseRulesTests
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Payments = "0a620000-0000-4000-8000-00000000000b";

    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string> { [Shop] = "Shop", [Payments] = "Payments" };

    private static ProviderConfig Connection(string id, ProviderKind kind, string? owner = null, RepositoryRole role = RepositoryRole.Work) => new()
    {
        Id = id, Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = $"{id} name", RepositoryRole = role, OwnerProjectId = owner
    };

    private static ProviderConfig For(ConnectionField field, string id, string? owner = null) => field switch
    {
        ConnectionField.Repository => Connection(id, ProviderKind.Repository, owner),
        ConnectionField.Brain => Connection(id, ProviderKind.Repository, owner, RepositoryRole.Brain),
        ConnectionField.Ci => Connection(id, ProviderKind.Pipeline, owner),
        _ => Connection(id, ProviderKind.Issue, owner),
    };

    private static ProviderConfig Unfit(ConnectionField field, string id, string? owner = null) => field switch
    {
        ConnectionField.Repository => For(ConnectionField.Brain, id, owner),
        ConnectionField.Brain => For(ConnectionField.Repository, id, owner),
        ConnectionField.Ci => For(ConnectionField.IssueTracker, id, owner),
        _ => For(ConnectionField.Ci, id, owner),
    };

    public static TheoryData<ConnectionField, string> Fields => new()
    {
        { ConnectionField.Repository, "repository" }, { ConnectionField.IssueTracker, "issue tracker" }, { ConnectionField.Brain, "brain" },
        { ConnectionField.Ci, "CI" }, { ConnectionField.EpicTracker, "epic tracker" },
    };

    [Theory]
    [InlineData(ConnectionField.Repository)]
    [InlineData(ConnectionField.IssueTracker)]
    [InlineData(ConnectionField.Brain)]
    [InlineData(ConnectionField.Ci)]
    [InlineData(ConnectionField.EpicTracker)]
    public void AGlobalConnection_AndAnOwnOne_MayBeUsed(ConnectionField field)
    {
        var connections = ConnectionUseRules.ById([For(field, "global"), For(field, "own", Shop.ToUpperInvariant())]);

        ConnectionUseRules.Refusal(field, "global", Shop, connections).Should().BeNull();
        ConnectionUseRules.Refusal(field, "own", Shop, connections).Should().BeNull("project IDs are compared as GUIDs");
    }

    [Theory, MemberData(nameof(Fields))]
    public void AnUnknownConnection_AndOneOfAnotherProject_GiveAProjectAdminTheSameText(ConnectionField field, string name)
    {
        var connections = ConnectionUseRules.ById([For(field, "foreign", Payments)]);
        var expected = $"The connection chosen for {name} does not exist.";

        ConnectionUseRules.Refusal(field, "missing", Shop, connections).Should().Be(expected);
        ConnectionUseRules.Refusal(field, "foreign", Shop, connections).Should().Be(expected);
        ConnectionUseRules.Refusal(field, "", Shop, connections).Should().Be(expected);
    }

    [Theory, MemberData(nameof(Fields))]
    public void ForAGlobalAdmin_TheTextNamesTheOwner(ConnectionField field, string name)
    {
        var connections = ConnectionUseRules.ById([For(field, "foreign", Payments), For(field, "orphan", Guid.NewGuid().ToString())]);

        ConnectionUseRules.Refusal(field, "foreign", Shop, connections, Names).Should().Be("\"foreign name\" belongs to the project \"Payments\".");
        ConnectionUseRules.Refusal(field, "orphan", Shop, connections, Names).Should().Be("\"orphan name\" belongs to a project that no longer exists.");
        ConnectionUseRules.Refusal(field, "missing", Shop, connections, Names).Should().Be($"The connection chosen for {name} does not exist.");
    }

    [Theory, MemberData(nameof(Fields))]
    public void AnotherKindOrRole_IsRefused(ConnectionField field, string name)
    {
        var connections = ConnectionUseRules.ById([Unfit(field, "global"), Unfit(field, "own", Shop)]);

        ConnectionUseRules.Refusal(field, "global", Shop, connections, Names).Should().Be($"\"global name\" cannot be used for {name}.");
        ConnectionUseRules.Refusal(field, "own", Shop, connections).Should().Be($"\"own name\" cannot be used for {name}.");
        ConnectionUseRules.Refusal(field, "global", Shop, connections)
            .Should().Be($"The connection chosen for {name} does not exist.", "global connections do not exist for a project admin");
    }

    // ── Templates ───────────────────────────────────────────────────────

    private static PipelineJobTemplate Template(
        string repo = "repo", string issue = "issues", string? brain = "brain", string? ci = "ci", bool enabled = true, string id = "t1", string name = "Api") => new()
    {
        Id = id, Name = name, RepoProviderId = repo, IssueProviderId = issue, BrainProviderId = brain, PipelineProviderId = ci, Enabled = enabled
    };

    private static readonly IReadOnlyDictionary<string, ProviderConfig> Connections = ConnectionUseRules.ById(
        [
            For(ConnectionField.Repository, "repo"), For(ConnectionField.IssueTracker, "issues"), For(ConnectionField.Brain, "brain"),
            For(ConnectionField.Ci, "ci"), For(ConnectionField.Brain, "shop-brain", Shop),
        ]);

    [Fact]
    public void ANewTemplate_IsCheckedInEveryField()
    {
        ConnectionUseRules.TemplateRefusal(Template(), null, Shop, null, Connections).Should().BeNull();
        ConnectionUseRules.TemplateRefusal(Template(brain: null, ci: ""), null, Shop, null, Connections).Should().BeNull("brain and CI are optional");
        ConnectionUseRules.TemplateRefusal(Template(repo: "x"), null, Shop, null, Connections).Should().Contain("for repository does not exist");
        ConnectionUseRules.TemplateRefusal(Template(issue: "x"), null, Shop, null, Connections).Should().Contain("for issue tracker does not exist");
        ConnectionUseRules.TemplateRefusal(Template(brain: "x"), null, Shop, null, Connections).Should().Contain("for brain does not exist");
        ConnectionUseRules.TemplateRefusal(Template(ci: "x"), null, Shop, null, Connections).Should().Contain("for CI does not exist");
    }

    [Fact]
    public void ABrokenStoredTemplate_CanBeRenamedSwitchedOffAndRepairedFieldByField()
    {
        var broken = Template(repo: "gone", brain: "gone-too");

        ConnectionUseRules.TemplateRefusal(broken with { Name = "Renamed" }, broken, Shop, Shop, Connections).Should().BeNull();
        ConnectionUseRules.TemplateRefusal(broken with { Enabled = false }, broken, Shop, Shop, Connections).Should().BeNull();
        ConnectionUseRules.TemplateRefusal(broken with { BrainProviderId = "brain" }, broken, Shop, Shop, Connections).Should().BeNull();
        ConnectionUseRules.TemplateRefusal(broken with { PipelineProviderId = "x" }, broken, Shop, Shop, Connections).Should().Contain("for CI");
    }

    [Fact]
    public void ABrokenStoredTemplate_CannotBeSwitchedOn()
    {
        var broken = Template(repo: "gone", enabled: false);

        ConnectionUseRules.TemplateRefusal(broken with { Enabled = true }, broken, Shop, Shop, Connections).Should().Contain("for repository");
    }

    [Fact]
    public void ATemplateFromAnotherProject_IsCheckedInEveryField()
    {
        var stored = Template(brain: "shop-brain");

        ConnectionUseRules.TemplateRefusal(stored, stored, Shop, Shop, Connections).Should().BeNull();
        ConnectionUseRules.TemplateRefusal(stored, stored, Payments, Shop, Connections).Should().Contain("for brain");
    }

    // ── What keeps an owner from being changed ──────────────────────────

    [Fact]
    public void BlockingUses_AreThoseOfOtherProjects_DisabledOnesIncluded()
    {
        var templates = new[]
        {
            Template(id: "t1", name: "Web"), Template(id: "t2", name: "Ledger", enabled: false), Template(id: "t3", name: "Other", brain: null)
        };
        var projects = new[]
        {
            new PipelineProject { Id = Shop, Name = "Shop", TemplateIds = ["t1"], EpicIssueProviderId = "issues" },
            new PipelineProject { Id = Payments, Name = "Payments", TemplateIds = ["t2", "t3"], EpicIssueProviderId = "issues", Enabled = false },
        };

        ConnectionUseRules.BlockingUses("brain", Shop, templates, projects).Should().Equal("template \"Ledger\" (brain)");
        ConnectionUseRules.BlockingUses("issues", Shop.ToUpperInvariant(), templates, projects).Should().Equal(
            "template \"Ledger\" (issue tracker)", "template \"Other\" (issue tracker)", "project \"Payments\" (epic tracker)");
        ConnectionUseRules.BlockingUses("shop-brain", Payments, templates, projects).Should().BeEmpty();
    }

    [Fact]
    public void AGlobalConnection_IsOwnedByNoProject()
    {
        ConnectionUseRules.IsOwnedBy(For(ConnectionField.Brain, "b"), Shop).Should().BeFalse();
        ConnectionUseRules.IsOwnedBy(null, Shop).Should().BeFalse();
        ConnectionUseRules.IsOwnedBy(For(ConnectionField.Brain, "b", Shop), null).Should().BeFalse();
        ConnectionUseRules.IsOwnedBy(For(ConnectionField.Brain, "b", Shop), Shop).Should().BeTrue();
    }
}
