using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Infrastructure.IntegrationTests.Persistence;

/// <summary>
/// The "Feedback only" filter of the run history against a real PostgreSQL database. It is raw SQL with a JSONB operator,
/// which EF InMemory cannot run, so no other test executes it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunHistoryFeedbackFilterTests : IClassFixture<WorkItemPostgresFixture>
{
    private readonly WorkItemPostgresFixture _fixture;

    public RunHistoryFeedbackFilterTests(WorkItemPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private static PipelineRunSummary Run(string projectId, PipelineRunType type, bool withFeedback) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "1",
        IssueTitle = "Run",
        FinalStep = PipelineStep.Completed,
        Outcome = RunOutcome.Succeeded,
        RunType = type,
        ProjectId = projectId,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAtOffset = DateTimeOffset.UtcNow,
        Feedback = withFeedback
            ? new RunFeedback { Outcome = FeedbackOutcome.Success, CollectedAtUtc = DateTime.UtcNow, Harness = new HarnessFeedback() }
            : null,
    };

    [Fact]
    public async Task FeedbackOnly_ReturnsOnlyRunsWithFeedback_AlsoWithTheOtherFilters()
    {
        if (_fixture.IsDockerUnavailable) return;
        _fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");
        var service = new PostgresPipelineRunHistoryService(_fixture.CreateReplica().Factory, Serilog.Core.Logger.None);
        // The tests of this class share one database: every test uses its own project.
        var project = Guid.NewGuid().ToString();
        var with = Run(project, PipelineRunType.Implementation, withFeedback: true);
        var without = Run(project, PipelineRunType.Implementation, withFeedback: false);
        var otherProject = Run(Guid.NewGuid().ToString(), PipelineRunType.Implementation, withFeedback: true);
        foreach (var run in new[] { with, without, otherProject })
            await service.AddRunSummaryAsync(run, CancellationToken.None);

        var all = await service.GetRunHistoryAsync(new RunHistoryQuery(FeedbackOnly: true));
        var filtered = await service.GetRunHistoryAsync(new RunHistoryQuery(
            FeedbackOnly: true, FinalStep: PipelineStep.Completed, ProjectId: project,
            Since: DateTimeOffset.UtcNow.AddHours(-1), RunType: PipelineRunType.Implementation, Outcomes: [RunOutcome.Succeeded]));

        all.Items.Select(r => r.RunId).Should().Contain([with.RunId, otherProject.RunId]).And.NotContain(without.RunId);
        filtered.Items.Select(r => r.RunId).Should().Equal(with.RunId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunTypes_ReturnsOnlyRunsOfTheseTypes(bool feedbackOnly)
    {
        if (_fixture.IsDockerUnavailable) return;
        _fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");
        var service = new PostgresPipelineRunHistoryService(_fixture.CreateReplica().Factory, Serilog.Core.Logger.None);
        var project = Guid.NewGuid().ToString();
        var analysis = Run(project, PipelineRunType.DecompositionAnalysis, withFeedback: true);
        var decomposition = Run(project, PipelineRunType.Decomposition, withFeedback: true);
        var implementation = Run(project, PipelineRunType.Implementation, withFeedback: true);
        foreach (var run in new[] { analysis, decomposition, implementation })
            await service.AddRunSummaryAsync(run, CancellationToken.None);

        var result = await service.GetRunHistoryAsync(new RunHistoryQuery(
            FeedbackOnly: feedbackOnly, ProjectId: project, Outcomes: [RunOutcome.Succeeded],
            RunTypes: [PipelineRunType.DecompositionAnalysis, PipelineRunType.Decomposition]));

        result.Items.Select(r => r.RunId).Should().BeEquivalentTo([analysis.RunId, decomposition.RunId]);
    }
}
