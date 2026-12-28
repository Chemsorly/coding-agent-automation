using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>The loop creates the labels its connections need: once, again when the need changes, later after a failure.</summary>
public class AgentLabelProvisionerTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly ProviderCacheManager _cache = new(Mock.Of<IProviderFactory>(), Mock.Of<Serilog.ILogger>());
    private readonly Mock<IIssueProvider> _tracker = Tracker();
    private readonly Mock<IRepositoryProvider> _repository = new();
    private readonly AgentLabelProvisioner _sut;

    public AgentLabelProvisionerTests()
    {
        _repository.Setup(r => r.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _cache.IssueProviders["tracker"] = _tracker.Object;
        _cache.RepoProviders["repository"] = _repository.Object;
        _sut = new AgentLabelProvisioner(_cache, Mock.Of<Serilog.ILogger>(), _time);
    }

    private static Mock<IIssueProvider> Tracker()
    {
        var tracker = new Mock<IIssueProvider>();
        tracker.Setup(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return tracker;
    }

    private static PipelineJobTemplate Template(bool triage = false) => new()
    {
        Id = "t-1",
        Name = "t-1",
        IssueProviderId = "tracker",
        RepoProviderId = "repository",
        TriageEnabled = triage,
    };

    private Task EnsureAsync(PipelineJobTemplate template, params PipelineProject[] projects) =>
        _sut.EnsureAsync([template], [template], projects, CancellationToken.None);

    private static void VerifyAsked(Mock<IIssueProvider> tracker, Times times) =>
        tracker.Verify(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task AsksTheTrackerAndTheRepository_ForTheirOwnLabels_OncePerProcess()
    {
        await EnsureAsync(Template());
        await EnsureAsync(Template());

        _tracker.Verify(t => t.EnsureAgentLabelsAsync(
            It.Is<IReadOnlySet<string>>(l => l.Contains(AgentLabels.NeedsRefinement) && !l.Contains(AgentLabels.Rework)), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.EnsureAgentLabelsAsync(
            It.Is<IReadOnlySet<string>>(l => l.Contains(AgentLabels.Rework) && !l.Contains(AgentLabels.NeedsRefinement)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenAFeatureIsSwitchedOn_ItsLabelsAreCreated()
    {
        await EnsureAsync(Template());
        await EnsureAsync(Template(triage: true));

        VerifyAsked(_tracker, Times.Exactly(2));
        _tracker.Verify(t => t.EnsureAgentLabelsAsync(
            It.Is<IReadOnlySet<string>>(l => l.Contains(AgentLabels.Triage)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenTheConnectionWasEdited_TheNewTrackerIsAsked()
    {
        await EnsureAsync(Template());
        var edited = Tracker();
        _cache.IssueProviders["tracker"] = edited.Object;

        await EnsureAsync(Template());

        VerifyAsked(edited, Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAFailure_TheOtherConnectionsAreAsked_AndTheTrackerAgainAnHourLater(bool throws)
    {
        var setup = _tracker.Setup(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()));
        if (throws)
            setup.ThrowsAsync(new InvalidOperationException("no access"));
        else
            setup.ReturnsAsync(false);

        await EnsureAsync(Template());
        _repository.Verify(r => r.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), Times.Once);

        _time.Advance(AgentLabelProvisioner.RetryAfter - TimeSpan.FromSeconds(1));
        await EnsureAsync(Template());
        VerifyAsked(_tracker, Times.Once());

        _time.Advance(TimeSpan.FromSeconds(1));
        await EnsureAsync(Template());
        VerifyAsked(_tracker, Times.Exactly(2));
    }

    [Fact]
    public async Task AProjectsEpicTracker_IsAskedToo()
    {
        var epics = Tracker();
        _cache.IssueProviders["epics"] = epics.Object;

        await EnsureAsync(Template(triage: true),
            new PipelineProject { Id = "p", Name = "p", EpicIssueProviderId = "epics", TemplateIds = ["t-1"] });

        epics.Verify(t => t.EnsureAgentLabelsAsync(
            It.Is<IReadOnlySet<string>>(l => l.Contains(AgentLabels.Triage)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ATemplateThatIsNotPolledThisCycle_IsNotAsked()
    {
        await _sut.EnsureAsync([], [Template()], [], CancellationToken.None);

        VerifyAsked(_tracker, Times.Never());
    }

    [Fact]
    public async Task WhenTheLoopStops_TheCancellationIsPassedOn()
    {
        using var stop = new CancellationTokenSource();
        _tracker.Setup(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { await stop.CancelAsync(); throw new OperationCanceledException(stop.Token); });

        var act = () => _sut.EnsureAsync([Template()], [Template()], [], stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
