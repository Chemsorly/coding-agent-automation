using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="EpicTrackerRules"/>: two projects do not process the same epics.</summary>
public class EpicTrackerRulesTests
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Payments = "0a620000-0000-4000-8000-00000000000b";

    private static ProviderConfig Tracker(string id, string? repo) => new()
    {
        Id = id, Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = id,
        Settings = repo is null ? new() : new() { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = repo }
    };

    private static readonly IReadOnlyDictionary<string, ProviderConfig> Connections = ConnectionUseRules.ById(
        [Tracker("plan-1", "plan"), Tracker("plan-2", "Plan"), Tracker("web", "web"), Tracker("no-target", null)]);

    private static PipelineProject Project(string id, string? epic, params string[] templates) =>
        new() { Id = id, Name = id, EpicIssueProviderId = epic, TemplateIds = templates };

    private static PipelineJobTemplate Template(string id, string issue, bool enabled = true) =>
        new() { Id = id, Name = id, IssueProviderId = issue, RepoProviderId = $"repo-{id}", Enabled = enabled };

    [Theory]
    [InlineData("plan-1")]
    [InlineData("plan-2")]
    public void TheEpicTrackerOfAnotherProject_IsRefused_WhicheverConnectionNamesIt(string connection) =>
        EpicTrackerRules.EpicTrackerRefusal(connection, Shop, [Project(Shop, null), Project(Payments, "plan-1")], Connections)
            .Should().Be("This tracker is already the epic tracker of another project.");

    [Fact]
    public void AnotherTracker_TheOwnOne_AndNone_AreAccepted()
    {
        PipelineProject[] projects = [Project(Shop, "plan-1"), Project(Payments, "no-target")];

        EpicTrackerRules.EpicTrackerRefusal("web", Shop, projects, Connections).Should().BeNull();
        EpicTrackerRules.EpicTrackerRefusal("plan-2", Shop, projects, Connections).Should().BeNull("only the project itself uses it");
        EpicTrackerRules.EpicTrackerRefusal(null, Shop, projects, Connections).Should().BeNull();
    }

    [Fact]
    public void ConnectionsWithoutATarget_AreComparedByTheirId()
    {
        PipelineProject[] projects = [Project(Shop, null), Project(Payments, "no-target"), Project(Guid.Empty.ToString(), "missing")];

        EpicTrackerRules.EpicTrackerRefusal("no-target", Shop, projects, Connections).Should().NotBeNull();
        EpicTrackerRules.EpicTrackerRefusal("missing", Shop, projects, Connections).Should().NotBeNull();
    }

    [Fact]
    public void AProjectAdmin_CannotUseTheTrackerOfAnotherProjectsRepositoryForEpics()
    {
        PipelineProject[] projects = [Project(Shop, null, "t1"), Project(Payments, null, "t2", "t3")];
        PipelineJobTemplate[] templates = [Template("t1", "web"), Template("t2", "plan-1"), Template("t3", "no-target", enabled: false)];

        EpicTrackerRules.EpicTrackerRefusal("plan-2", Shop, projects, Connections, templates)
            .Should().Be("This tracker is already used in another project.");
        EpicTrackerRules.EpicTrackerRefusal("plan-2", Shop, projects, Connections).Should().BeNull("a global admin may do this");
        EpicTrackerRules.EpicTrackerRefusal("web", Shop, projects, Connections, templates).Should().BeNull("it is the project's own repository");
        EpicTrackerRules.EpicTrackerRefusal("no-target", Shop, projects, Connections, templates).Should().BeNull("a disabled template polls nothing");
    }

    [Fact]
    public void AProjectAdmin_CannotUseAnotherProjectsEpicTrackerForARepository()
    {
        PipelineProject[] projects = [Project(Shop, "web"), Project(Payments, "plan-1")];

        EpicTrackerRules.RepositoryTrackerRefusal("plan-2", Shop, projects, Connections).Should().Be("This tracker is already used in another project.");
        EpicTrackerRules.RepositoryTrackerRefusal("web", Shop, projects, Connections).Should().BeNull();
        EpicTrackerRules.RepositoryTrackerRefusal("", Shop, projects, Connections).Should().BeNull();
    }
}
