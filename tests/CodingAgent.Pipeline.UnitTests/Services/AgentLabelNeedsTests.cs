using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>A repository gets the labels of the features that are switched on there, and no others.</summary>
public class AgentLabelNeedsTests
{
    private const string Tracker = "tracker";
    private const string Repository = "repository";
    private const string EpicTracker = "epic-tracker";

    private static PipelineJobTemplate Template(
        bool implementation = false, bool review = false, bool decomposition = false, bool triage = false,
        bool enabled = true, string id = "t-1", string trackerId = Tracker) => new()
        {
            Id = id,
            Name = id,
            IssueProviderId = trackerId,
            RepoProviderId = Repository,
            Enabled = enabled,
            ImplementationEnabled = implementation,
            ReviewEnabled = review,
            DecompositionEnabled = decomposition,
            TriageEnabled = triage,
        };

    private static PipelineProject Project(bool enabled = true, params string[] templateIds) =>
        new() { Id = "p-1", Name = "p-1", Enabled = enabled, EpicIssueProviderId = EpicTracker, TemplateIds = templateIds };

    private static IEnumerable<string> OnOneGitHubRepository(PipelineJobTemplate template) =>
        AgentLabelNeeds.ForTracker(Tracker, [template], []).Union(AgentLabelNeeds.ForRepository(Repository, [template]));

    [Fact]
    public void WithEpicsAndTriageOff_ARepositoryGetsNineLabels()
    {
        OnOneGitHubRepository(Template(implementation: true, review: true)).Should().BeEquivalentTo(
        [
            AgentLabels.Next, AgentLabels.Rework, AgentLabels.InProgress, AgentLabels.Done, AgentLabels.Error,
            AgentLabels.Cancelled, AgentLabels.NeedsRefinement, AgentLabels.WontDo, AgentLabels.Generated,
        ]);
    }

    [Fact]
    public void WithEverythingOn_ARepositoryGetsEveryLabel()
    {
        OnOneGitHubRepository(Template(implementation: true, review: true, decomposition: true, triage: true))
            .Should().BeEquivalentTo(AgentLabels.All);
    }

    [Fact]
    public void ForTracker_WithDecomposition_AddsTheEpicLabels_AndNoTriageLabel()
    {
        AgentLabelNeeds.ForTracker(Tracker, [Template(decomposition: true)], [])
            .Should().Contain([AgentLabels.Epic, AgentLabels.EpicApproved, AgentLabels.EpicInProgress, AgentLabels.Review])
            .And.NotContain([AgentLabels.Triage]);
    }

    [Fact]
    public void ForTracker_WithTriage_AddsTheTriageLabels_AndNoDecompositionLabel()
    {
        AgentLabelNeeds.ForTracker(Tracker, [Template(triage: true)], [])
            .Should().Contain([AgentLabels.Triage, AgentLabels.Review, AgentLabels.WontDo])
            .And.NotContain([AgentLabels.Epic, AgentLabels.EpicApproved, AgentLabels.EpicInProgress]);
    }

    [Fact]
    public void ForTracker_WithReviewsOnly_NeedsNothing_BecauseTheLabelsAreOnPullRequests()
    {
        AgentLabelNeeds.ForTracker(Tracker, [Template(review: true)], []).Should().BeEmpty();
        AgentLabelNeeds.ForRepository(Repository, [Template(review: true)]).Should().BeEquivalentTo(
            [AgentLabels.Next, AgentLabels.InProgress, AgentLabels.Done, AgentLabels.Error, AgentLabels.Cancelled]);
    }

    [Fact]
    public void ForTracker_OfAProjectsEpics_GetsTheEpicAndTriageLabels_ButNotTheImplementationLabels()
    {
        var template = Template(implementation: true, decomposition: true);

        AgentLabelNeeds.ForTracker(EpicTracker, [template], [Project(templateIds: "t-1")])
            .Should().Contain([AgentLabels.Epic, AgentLabels.EpicApproved])
            .And.NotContain([AgentLabels.NeedsRefinement, AgentLabels.Triage]);
    }

    [Fact]
    public void ForTracker_IgnoresOtherProjectsTemplates_AndDisabledProjectsAndTemplates()
    {
        var on = Template(decomposition: true, triage: true);
        var off = Template(implementation: true, decomposition: true, triage: true, enabled: false);

        AgentLabelNeeds.ForTracker(EpicTracker, [on], [Project(templateIds: "another")]).Should().BeEmpty();
        AgentLabelNeeds.ForTracker(EpicTracker, [on], [Project(enabled: false, "t-1")]).Should().BeEmpty();
        AgentLabelNeeds.ForTracker(Tracker, [off], []).Should().BeEmpty();
        AgentLabelNeeds.ForRepository(Repository, [off]).Should().BeEmpty();
    }

    [Fact]
    public void ForTracker_CombinesTheTemplatesThatShareIt()
    {
        AgentLabelNeeds.ForTracker(Tracker, [Template(implementation: true), Template(triage: true, id: "t-2")], [])
            .Should().Contain([AgentLabels.NeedsRefinement, AgentLabels.Triage]);
    }
}
