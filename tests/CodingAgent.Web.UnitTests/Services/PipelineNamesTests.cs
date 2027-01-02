using AwesomeAssertions;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using Microsoft.Extensions.Logging.Testing;
using Moq;

namespace CodingAgent.Web.UnitTests.Services;

public class PipelineNamesTests
{
    private static UiPipelineName Name(
        string id, string name = "pipeline", bool enabled = true, string? project = "Project",
        string issue = "ip", string repo = "rp") =>
        new(id, name, enabled, project, issue, repo);

    private static PipelineRunSummary Run(
        string? issueConnection = null,
        string? repoConnection = null,
        ConsolidationRunType? consolidation = null,
        string? consolidationTemplateId = null) => new()
        {
            RunId = "run-1",
            IssueIdentifier = "1",
            IssueTitle = "Test",
            FinalStep = PipelineStep.Completed,
            IssueProviderConfigId = issueConnection,
            RepoProviderConfigId = repoConnection,
            ConsolidationType = consolidation,
            ConsolidationTemplateId = consolidationTemplateId,
        };

    private static async Task<(PipelineNames Names, Mock<IUiConfigClient> Config, FakeLogger<PipelineNames> Logger)> CreateAsync(
        params UiPipelineName[] names)
    {
        var config = new Mock<IUiConfigClient>();
        config.Setup(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<UiPipelineName>)names);
        var logger = new FakeLogger<PipelineNames>();
        var instance = new PipelineNames(config.Object, logger);
        await instance.LoadAsync(CancellationToken.None);
        return (instance, config, logger);
    }

    [Theory]
    [InlineData("tracker-1")]
    [InlineData("repo-1")]
    public async Task ForConnection_FindsThePipeline_ByItsTrackerOrRepository(string connectionId)
    {
        var pipeline = Name("t1", issue: "tracker-1", repo: "repo-1");
        var (names, _, _) = await CreateAsync(pipeline);

        names.ForConnection(connectionId).Should().Be(pipeline);
    }

    [Fact]
    public async Task ForConnection_EnabledPipelineWins_OverADisabledOneWithTheSameConnection()
    {
        var disabled = Name("t-disabled", "disabled", enabled: false, issue: "shared", repo: "r-disabled");
        var enabled = Name("t-enabled", "enabled", enabled: true, issue: "shared", repo: "r-enabled");
        var (names, _, _) = await CreateAsync(disabled, enabled);

        names.ForConnection("shared").Should().Be(enabled);
    }

    [Fact]
    public async Task ForConnection_UnknownEmptyOrNull_GivesNull()
    {
        var empty = Name("t-empty", issue: "", repo: "");
        var (names, _, _) = await CreateAsync(empty, Name("t1", issue: "tracker-1", repo: "repo-1"));

        names.ForConnection("unknown").Should().BeNull();
        names.ForConnection("").Should().BeNull();
        names.ForConnection(null).Should().BeNull();
    }

    [Fact]
    public async Task ForRun_RefactoringScan_UsesTheTemplateId_EvenWhenTheRunCarriesAnotherPipelinesTracker()
    {
        var other = Name("t-other", "other", issue: "tracker-other", repo: "repo-other");
        var scan = Name("t-scan", "scan", issue: "tracker-scan", repo: "repo-scan");
        var (names, _, _) = await CreateAsync(other, scan);
        var run = Run(
            issueConnection: "tracker-other",
            consolidation: ConsolidationRunType.RefactoringDetection,
            consolidationTemplateId: "t-scan");

        names.ForRun(run).Should().Be(scan);
    }

    [Fact]
    public async Task ForRun_Null_ThrowsArgumentNullException()
    {
        var (names, _, _) = await CreateAsync(Name("t1"));

        var act = () => names.ForRun(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("run");
    }

    [Fact]
    public async Task ForRun_ConsolidationNull_FindsThePipelineByItsConnection()
    {
        var pipeline = Name("t1", issue: "tracker-1", repo: "repo-1");
        var (names, _, _) = await CreateAsync(pipeline);

        names.ForRun(Run(issueConnection: "repo-1")).Should().Be(pipeline);
    }

    [Fact]
    public async Task ForRun_BrainConsolidation_GivesNull_EvenWhenItsConnectionsAndTemplateBelongToAPipeline()
    {
        var pipeline = Name("t1", issue: "tracker-1", repo: "repo-1");
        var (names, _, _) = await CreateAsync(pipeline);
        var run = Run(
            issueConnection: "tracker-1",
            repoConnection: "repo-1",
            consolidation: ConsolidationRunType.BrainConsolidation,
            consolidationTemplateId: "t1");

        names.ForRun(run).Should().BeNull();
    }

    [Fact]
    public async Task LoadAsync_PassesTheCancellationToken_AndMakesTheNamesAvailable()
    {
        var pipeline = Name("t1", issue: "tracker-1", repo: "repo-1");
        var config = new Mock<IUiConfigClient>();
        CancellationToken? received = null;
        config.Setup(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct => received = ct)
            .ReturnsAsync((IReadOnlyList<UiPipelineName>)new[] { pipeline });
        var names = new PipelineNames(config.Object, new FakeLogger<PipelineNames>());
        using var cts = new CancellationTokenSource();

        await names.LoadAsync(cts.Token);

        received.Should().Be(cts.Token);
        names.ForConnection("tracker-1").Should().Be(pipeline);
    }

    [Fact]
    public async Task LoadAsync_Cancellation_KeepsThePreviousNames_AndLogsNoWarning()
    {
        var pipeline = Name("t1", issue: "tracker-1", repo: "repo-1");
        var config = new Mock<IUiConfigClient>();
        config.SetupSequence(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<UiPipelineName>)new[] { pipeline })
            .ThrowsAsync(new OperationCanceledException());
        var logger = new FakeLogger<PipelineNames>();
        var names = new PipelineNames(config.Object, logger);

        await names.LoadAsync(CancellationToken.None);
        await names.LoadAsync(new CancellationToken(canceled: true));

        names.ForConnection("tracker-1").Should().Be(pipeline);
        logger.Collector.GetSnapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task LoadAsync_Failure_KeepsTheNamesLoadedBefore_AndLogsOneWarning()
    {
        var pipeline = Name("t1", issue: "tracker-1", repo: "repo-1");
        var config = new Mock<IUiConfigClient>();
        config.SetupSequence(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<UiPipelineName>)new[] { pipeline })
            .ThrowsAsync(new HttpRequestException("boom"));
        var logger = new FakeLogger<PipelineNames>();
        var names = new PipelineNames(config.Object, logger);

        await names.LoadAsync(CancellationToken.None);
        await names.LoadAsync(CancellationToken.None);

        names.ForConnection("tracker-1").Should().Be(pipeline);
        var record = logger.Collector.GetSnapshot().Should().ContainSingle().Subject;
        record.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Warning);
        record.Message.Should().Contain("pipeline names");
    }

    [Fact]
    public async Task PrefixFor_GivesThePipelineElseTheProjectElseEmpty()
    {
        var pipeline = Name("t1", "alpha-api", project: "Alpha", issue: "tracker-1", repo: "repo-1");
        var (names, _, _) = await CreateAsync(pipeline);
        var withPipeline = new PipelineRunSummary
        {
            RunId = "run-pipeline",
            IssueIdentifier = "1",
            IssueTitle = "Test",
            FinalStep = PipelineStep.Completed,
            IssueProviderConfigId = "tracker-1",
            ProjectName = "RunProject",
        };
        var withProject = new PipelineRunSummary
        {
            RunId = "run-project",
            IssueIdentifier = "2",
            IssueTitle = "Test",
            FinalStep = PipelineStep.Completed,
            ProjectName = "RunProject",
        };
        var withNeither = new PipelineRunSummary
        {
            RunId = "run-none",
            IssueIdentifier = "3",
            IssueTitle = "Test",
            FinalStep = PipelineStep.Completed,
        };
        var withEmptyProject = new PipelineRunSummary
        {
            RunId = "run-empty-project",
            IssueIdentifier = "4",
            IssueTitle = "Test",
            FinalStep = PipelineStep.Completed,
            ProjectName = "",
        };

        names.PrefixFor(withPipeline).Should().Be("alpha-api · ");
        names.PrefixFor(withProject).Should().Be("RunProject · ");
        names.PrefixFor(withNeither).Should().Be("");
        names.PrefixFor(withEmptyProject).Should().Be("");
    }
}
