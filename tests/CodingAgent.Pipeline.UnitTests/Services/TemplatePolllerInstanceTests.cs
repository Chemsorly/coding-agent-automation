using System.Collections.Concurrent;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Tests for <see cref="TemplatePoller"/> instance methods:
/// <see cref="TemplatePoller.AddProjectEpicsAsync"/> and the private
/// AddSingleProjectEpicsAsync, exercised by pre-populating the ProviderCacheManager.
/// Also covers the Phase 1, Phase 2 and Phase 3 eligibility filters of the private static FetchEpicIssuesAsync,
/// which AddSingleProjectEpicsAsync calls.
/// </summary>
public class TemplatePolllerInstanceTests
{
    private static TemplatePoller CreatePoller(
        Dictionary<string, IIssueProvider>? issueProviders = null,
        Dictionary<string, IRepositoryProvider>? repoProviders = null,
        Mock<Serilog.ILogger>? logger = null)
    {
        var mockFactory = new Mock<IProviderFactory>();
        var loggerMock = logger ?? new Mock<Serilog.ILogger>();
        var cacheManager = new ProviderCacheManager(mockFactory.Object, loggerMock.Object);

        if (issueProviders is not null)
            foreach (var kvp in issueProviders)
                cacheManager.IssueProviders[kvp.Key] = kvp.Value;

        if (repoProviders is not null)
            foreach (var kvp in repoProviders)
                cacheManager.RepoProviders[kvp.Key] = kvp.Value;

        return new TemplatePoller(cacheManager, loggerMock.Object);
    }

    private static PipelineProject MakeProject(
        string id, string epicProviderId, IReadOnlyList<string>? templateIds = null) =>
        new()
        {
            Id = id,
            Name = $"Project-{id}",
            Enabled = true,
            EpicIssueProviderId = epicProviderId,
            TemplateIds = templateIds ?? []
        };

    private static PipelineJobTemplate MakeTemplate(string id, bool enabled = true, bool decompositionEnabled = true) =>
        new()
        {
            Id = id,
            Name = $"Template-{id}",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1",
            Enabled = enabled,
            DecompositionEnabled = decompositionEnabled
        };

    private static IssueSummary MakeIssue(string id, string[]? labels = null, DateTime? createdAt = null) =>
        new() { Identifier = id, Title = $"Issue {id}", Labels = labels ?? [], CreatedAt = createdAt };

    private static PagedResult<IssueSummary> EmptyPage() =>
        new() { Items = [], Page = 1, PageSize = 25, HasMore = false };

    private static PagedResult<IssueSummary> SinglePage(IssueSummary[] items) =>
        new() { Items = items, Page = 1, PageSize = 25, HasMore = false };

    private static Dictionary<string, List<EpicCandidate>> EmptyQueues() => new();

    /// <summary>Queues as PollTemplateQueuesAsync leaves them: one (empty) queue per template polled this cycle.</summary>
    private static Dictionary<string, List<EpicCandidate>> PolledQueues(params string[] polledTemplateIds) =>
        polledTemplateIds.ToDictionary(id => id, _ => new List<EpicCandidate>());

    /// <summary>An epic provider whose agent:epic list returns <paramref name="epics"/> and whose agent:epic-approved list is empty.</summary>
    private static Mock<IIssueProvider> EpicProvider(params IssueSummary[] epics)
    {
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.Epic)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage(epics));
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicApproved)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicInProgress)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        return mockProvider;
    }

    /// <summary>An epic provider whose agent:epic list is empty and whose agent:epic-approved list returns <paramref name="approved"/>.</summary>
    private static Mock<IIssueProvider> ApprovedEpicProvider(params IssueSummary[] approved)
    {
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.Epic)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicApproved)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage(approved));
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicInProgress)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        return mockProvider;
    }

    private static EpicPart ClosedPart(string id) =>
        new() { Identifier = id, Title = $"Part {id}", Url = $"https://example.com/issues/{id}", IsClosed = true, IsAuthorVerified = true };

    private static EpicPart OpenPart(string id) =>
        new() { Identifier = id, Title = $"Part {id}", Url = $"https://example.com/issues/{id}", IsClosed = false, IsAuthorVerified = true };

    /// <summary>A provider whose agent:state:epic list returns <paramref name="epics"/> and whose other epic lists are empty.</summary>
    private static Mock<IIssueProvider> Phase3EpicProvider(params IssueSummary[] epics)
    {
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.Epic)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicApproved)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicInProgress)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage(epics));
        return mockProvider;
    }

    // ── AddProjectEpicsAsync — projects that are skipped ─────────────────────

    [Fact]
    public async Task AddProjectEpicsAsync_NoProjects_LeavesQueuesEmpty()
    {
        var poller = CreatePoller();
        var queues = EmptyQueues();

        await poller.AddProjectEpicsAsync(
            Array.Empty<PipelineProject>(), new Dictionary<string, PipelineJobTemplate>(), 3, queues, CancellationToken.None);

        queues.Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_DisabledProject_SkipsIt()
    {
        var project = new PipelineProject
        {
            Id = "p1",
            Name = "P1",
            Enabled = false,
            EpicIssueProviderId = "ep-1",
            TemplateIds = []
        };
        var poller = CreatePoller();
        var queues = EmptyQueues();

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate>(), 3, queues, CancellationToken.None);

        queues.Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_NullEpicIssueProviderId_SkipsIt()
    {
        var project = new PipelineProject
        {
            Id = "p1",
            Name = "P1",
            Enabled = true,
            EpicIssueProviderId = null,
            TemplateIds = []
        };
        var poller = CreatePoller();
        var queues = EmptyQueues();

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate>(), 3, queues, CancellationToken.None);

        queues.Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_EpicProviderNotInCache_SkipsProject()
    {
        var project = MakeProject("p1", "missing-provider");
        var poller = CreatePoller(); // empty cache
        var queues = EmptyQueues();

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate>(), 3, queues, CancellationToken.None);

        queues.Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_NoDecompositionTemplate_SkipsProject()
    {
        var epicProvider = new Mock<IIssueProvider>().Object;
        var project = MakeProject("p1", "ep-1", ["t1"]);
        var template = MakeTemplate("t1", enabled: false, decompositionEnabled: true);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = epicProvider });
        var queues = EmptyQueues();

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues.Should().BeEmpty();
    }

    // ── AddProjectEpicsAsync — epics join the executor template's queue ──────

    [Fact]
    public async Task AddProjectEpicsAsync_EmptyIssues_AddsNothing()
    {
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());

        var project = MakeProject("p1", "ep-1", ["t1"]);
        var template = MakeTemplate("t1");
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_EpicIssues_JoinExecutorQueueBoundToEpicTracker()
    {
        var mockProvider = EpicProvider(MakeIssue("epic-1", [AgentLabels.Epic]));
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues.Should().ContainKey("t1");
        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Phase.Should().Be(PipelineRunType.DecompositionAnalysis);
        queues["t1"][0].Issue.Identifier.Should().Be("epic-1");
        queues["t1"][0].IssueProviderId.Should().Be("ep-1", "the run is bound to the tracker the epic lives in");
    }

    [Fact]
    public async Task AddProjectEpicsAsync_ApprovedIssues_QueueDecompositionPhase()
    {
        var approvedIssue = MakeIssue("approved-1", [AgentLabels.EpicApproved]);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.Epic)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicApproved)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage([approvedIssue]));
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicInProgress)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());

        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Phase.Should().Be(PipelineRunType.Decomposition);
    }

    // ── AddProjectEpicsAsync — eligibility filters of FetchEpicIssuesAsync ──
    // Expected rules: docs/internals/decomposition-implementation.md, "Eligibility Filters".

    /// <summary>
    /// Phase 1: an agent:epic issue that also carries agent:state:review (its plan awaits human approval),
    /// agent:state:in-progress, agent:state:error or agent:state:done is not queued, while a clean epic next to it is.
    /// </summary>
    [Theory]
    [InlineData(AgentLabels.Review)]
    [InlineData(AgentLabels.InProgress)]
    [InlineData(AgentLabels.Error)]
    [InlineData(AgentLabels.Done)]
    public async Task AddProjectEpicsAsync_Phase1EpicWithExclusionLabel_IsNotQueued(string exclusionLabel)
    {
        var mockProvider = EpicProvider(
            MakeIssue("epic-clean", [AgentLabels.Epic]),
            MakeIssue("epic-excluded", [AgentLabels.Epic, exclusionLabel]));
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle(
            "an agent:epic issue that also carries {0} must not be queued for decomposition analysis", exclusionLabel);
        queues["t1"][0].Issue.Identifier.Should().Be("epic-clean");
        queues["t1"][0].Phase.Should().Be(PipelineRunType.DecompositionAnalysis);
    }

    /// <summary>
    /// Phase 2: an agent:epic-approved issue that also carries agent:state:in-progress, agent:state:error or
    /// agent:state:done is not queued, while a clean approved epic next to it is.
    /// </summary>
    [Theory]
    [InlineData(AgentLabels.InProgress)]
    [InlineData(AgentLabels.Error)]
    [InlineData(AgentLabels.Done)]
    public async Task AddProjectEpicsAsync_Phase2ApprovedEpicWithExclusionLabel_IsNotQueued(string exclusionLabel)
    {
        var mockProvider = ApprovedEpicProvider(
            MakeIssue("approved-clean", [AgentLabels.EpicApproved]),
            MakeIssue("approved-excluded", [AgentLabels.EpicApproved, exclusionLabel]));
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle(
            "an agent:epic-approved issue that also carries {0} must not be queued for decomposition", exclusionLabel);
        queues["t1"][0].Issue.Identifier.Should().Be("approved-clean");
        queues["t1"][0].Phase.Should().Be(PipelineRunType.Decomposition);
    }

    [Fact]
    public async Task AddProjectEpicsAsync_MergesWithExecutorsOwnEpics_OldestFirst()
    {
        var mockProvider = EpicProvider(MakeIssue("project-epic", [AgentLabels.Epic], new DateTime(2026, 1, 1)));
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = EmptyQueues();
        queues["t1"] = [new EpicCandidate(MakeIssue("repo-epic", [AgentLabels.Epic], new DateTime(2026, 1, 2)), PipelineRunType.DecompositionAnalysis, "ip-1")];

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Select(c => (c.Issue.Identifier, c.IssueProviderId)).Should().Equal(
            ("project-epic", "ep-1"),
            ("repo-epic", "ip-1"));
    }

    [Fact]
    public async Task AddProjectEpicsAsync_EpicTrackerIsATemplatesTracker_QueuesEachEpicOnceAsProjectEpic()
    {
        var epic = MakeIssue("epic-1", [AgentLabels.Epic]);
        var mockProvider = EpicProvider(epic);
        var executor = MakeTemplate("t1");
        var trackerOwner = MakeTemplate("t2") with { IssueProviderId = "ep-1" };
        var project = MakeProject("p1", "ep-1", [executor.Id, trackerOwner.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = EmptyQueues();
        queues["t1"] = [];
        queues["t2"] = [new EpicCandidate(epic, PipelineRunType.DecompositionAnalysis, "ep-1")]; // t2's own poll of the same tracker

        var lookup = new Dictionary<string, PipelineJobTemplate> { [executor.Id] = executor, [trackerOwner.Id] = trackerOwner };
        await poller.AddProjectEpicsAsync([project], lookup, 3, queues, CancellationToken.None);

        queues["t2"].Should().BeEmpty("the epic tracker's epics are project epics, run by the executor");
        queues["t1"].Should().ContainSingle()
            .Which.IssueProviderId.Should().Be("ep-1");
    }

    [Fact]
    public async Task AddProjectEpicsAsync_ExecutorNotPolled_EpicsWaitAndTheTrackerOwnersCopiesAreDropped()
    {
        // The executor t1 was not polled this cycle (for example rate-limited), so it has no queue.
        // t2, whose own tracker is the epic tracker, must not run the project's epics in its place.
        var epic = MakeIssue("epic-1", [AgentLabels.Epic]);
        var mockProvider = EpicProvider(epic);
        var executor = MakeTemplate("t1");
        var trackerOwner = MakeTemplate("t2") with { IssueProviderId = "ep-1" };
        var project = MakeProject("p1", "ep-1", [executor.Id, trackerOwner.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t2");
        queues["t2"].Add(new EpicCandidate(epic, PipelineRunType.DecompositionAnalysis, "ep-1"));

        var lookup = new Dictionary<string, PipelineJobTemplate> { [executor.Id] = executor, [trackerOwner.Id] = trackerOwner };
        await poller.AddProjectEpicsAsync([project], lookup, 3, queues, CancellationToken.None);

        queues.Should().NotContainKey("t1", "the scheduler would never dispatch a queue for a template it did not poll");
        queues["t2"].Should().BeEmpty();
        mockProvider.Verify(p => p.ListOpenIssuesAsync(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddProjectEpicsAsync_PollFails_TheTrackerOwnersCopiesAreStillDropped()
    {
        // A failed epic poll must make the epics wait a cycle, not hand them to the template that owns the tracker
        var epic = MakeIssue("epic-1", [AgentLabels.Epic]);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rate limited"));
        var executor = MakeTemplate("t1");
        var trackerOwner = MakeTemplate("t2") with { IssueProviderId = "ep-1" };
        var project = MakeProject("p1", "ep-1", [executor.Id, trackerOwner.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1", "t2");
        queues["t2"].Add(new EpicCandidate(epic, PipelineRunType.DecompositionAnalysis, "ep-1"));

        var lookup = new Dictionary<string, PipelineJobTemplate> { [executor.Id] = executor, [trackerOwner.Id] = trackerOwner };
        await poller.AddProjectEpicsAsync([project], lookup, 3, queues, CancellationToken.None);

        queues["t1"].Should().BeEmpty();
        queues["t2"].Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_TwoProjectsShareAnEpicTracker_TheFirstByNameOwnsIt()
    {
        var mockProvider = EpicProvider(MakeIssue("epic-1", [AgentLabels.Epic]));
        var templateA = MakeTemplate("tA");
        var templateB = MakeTemplate("tB");
        var projectB = new PipelineProject { Id = "p-b", Name = "Beta", Enabled = true, EpicIssueProviderId = "ep-1", TemplateIds = [templateB.Id] };
        var projectA = new PipelineProject { Id = "p-a", Name = "Alpha", Enabled = true, EpicIssueProviderId = "ep-1", TemplateIds = [templateA.Id] };
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("tA", "tB");

        var lookup = new Dictionary<string, PipelineJobTemplate> { [templateA.Id] = templateA, [templateB.Id] = templateB };
        await poller.AddProjectEpicsAsync([projectB, projectA], lookup, 3, queues, CancellationToken.None);

        queues["tA"].Should().ContainSingle();
        queues["tB"].Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_ProviderThrows_SwallowsExceptionAndKeepsQueues()
    {
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network error"));

        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        // Should not throw
        var act = () => poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        await act.Should().NotThrowAsync();
        queues["t1"].Should().BeEmpty();
    }

    [Fact]
    public async Task AddProjectEpicsAsync_CancellationRequestedBeforeLoop_AddsNothing()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var mockProvider = new Mock<IIssueProvider>(); // never called
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = EmptyQueues();

        // Already cancelled — loop breaks immediately
        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, cts.Token);

        queues.Should().BeEmpty("cancellation before loop causes immediate break");
        mockProvider.Verify(p => p.ListOpenIssuesAsync(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddProjectEpicsAsync_MultipleProjects_ProcessesAll()
    {
        var mockProvider1 = EpicProvider(MakeIssue("e1", [AgentLabels.Epic]));
        var mockProvider2 = new Mock<IIssueProvider>();
        mockProvider2
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());

        var template1 = MakeTemplate("t1");
        var template2 = MakeTemplate("t2");
        var project1 = MakeProject("p1", "ep-1", [template1.Id]);
        var project2 = MakeProject("p2", "ep-2", [template2.Id]);

        var poller = CreatePoller(issueProviders: new()
        {
            ["ep-1"] = mockProvider1.Object,
            ["ep-2"] = mockProvider2.Object
        });

        var lookup = new Dictionary<string, PipelineJobTemplate>
        {
            [template1.Id] = template1,
            [template2.Id] = template2
        };
        var queues = PolledQueues("t1", "t2");

        await poller.AddProjectEpicsAsync([project1, project2], lookup, 3, queues, CancellationToken.None);

        // p1 had an epic, p2 was empty so nothing was added to its executor
        queues.Should().ContainKey("t1");
        queues["t2"].Should().BeEmpty();
        queues["t1"].Should().ContainSingle();
    }

    // ── AddProjectEpicsAsync — Phase 3 (epic review) candidates ─────────────

    [Fact]
    public async Task AddProjectEpicsAsync_EpicWithEverySubIssueClosed_IsQueuedForReview()
    {
        var epic = MakeIssue("epic-review", [AgentLabels.EpicInProgress]);
        var mockProvider = Phase3EpicProvider(epic);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClosedPart("1"), ClosedPart("2")]);
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Phase.Should().Be(PipelineRunType.EpicReview);
        queues["t1"][0].Issue.Identifier.Should().Be("epic-review");
        queues["t1"][0].IssueProviderId.Should().Be("ep-1");
    }

    [Fact]
    public async Task AddProjectEpicsAsync_EpicWithAnOpenSubIssue_Waits()
    {
        var openEpic = MakeIssue("epic-open", [AgentLabels.EpicInProgress]);
        var closedEpic = MakeIssue("epic-closed", [AgentLabels.EpicInProgress]);
        var mockProvider = Phase3EpicProvider(openEpic, closedEpic);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-open"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([OpenPart("1"), ClosedPart("2")]);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-closed"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClosedPart("3")]);
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Issue.Identifier.Should().Be("epic-closed");
        queues["t1"][0].Phase.Should().Be(PipelineRunType.EpicReview);
    }

    [Fact]
    public async Task AddProjectEpicsAsync_EpicWithoutSubIssues_IsNotQueued()
    {
        var noParts = MakeIssue("epic-no-parts", [AgentLabels.EpicInProgress]);
        var closedEpic = MakeIssue("epic-closed", [AgentLabels.EpicInProgress]);
        var mockProvider = Phase3EpicProvider(noParts, closedEpic);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-no-parts"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-closed"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClosedPart("1")]);
        var logger = new Mock<Serilog.ILogger>();
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object }, logger: logger);
        var lookup = new Dictionary<string, PipelineJobTemplate> { [template.Id] = template };
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync([project], lookup, 3, queues, CancellationToken.None);
        await poller.AddProjectEpicsAsync([project], lookup, 3, queues, CancellationToken.None);

        queues["t1"].Should().OnlyContain(c => c.Issue.Identifier == "epic-closed");
        queues["t1"].Should().ContainSingle();
        logger.Verify(l => l.Information(
            "Epic #{EpicIdentifier} carries {Label} but has no linked sub-issues; it is not reviewed",
            "epic-no-parts", AgentLabels.EpicInProgress), Times.Exactly(2));
    }

    [Fact]
    public async Task AddProjectEpicsAsync_SubIssuesOfOneEpicCannotBeRead_OtherEpicsAreKept()
    {
        var broken = MakeIssue("epic-broken", [AgentLabels.EpicInProgress]);
        var closedEpic = MakeIssue("epic-closed", [AgentLabels.EpicInProgress]);
        var failure = new HttpRequestException("boom");
        var mockProvider = Phase3EpicProvider(broken, closedEpic);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-broken"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-closed"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClosedPart("1")]);
        var logger = new Mock<Serilog.ILogger>();
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object }, logger: logger);
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Issue.Identifier.Should().Be("epic-closed");
        logger.Verify(l => l.Warning(
            failure,
            "Could not read the sub-issues of epic #{EpicIdentifier}; the next poll asks again",
            "epic-broken"), Times.Once);
    }

    [Theory]
    [InlineData(AgentLabels.Review)]
    [InlineData(AgentLabels.InProgress)]
    [InlineData(AgentLabels.Error)]
    [InlineData(AgentLabels.Done)]
    public async Task AddProjectEpicsAsync_Phase3EpicWithExclusionLabel_IsNotQueued(string exclusionLabel)
    {
        var clean = MakeIssue("epic-clean", [AgentLabels.EpicInProgress]);
        var excluded = MakeIssue("epic-excluded", [AgentLabels.EpicInProgress, exclusionLabel]);
        var mockProvider = Phase3EpicProvider(clean, excluded);
        // Both epics have closed sub-issues: only the exclusion filter keeps the second one out.
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClosedPart("1")]);
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object });
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle(
            "an agent:state:epic issue that also carries {0} must not be queued for review", exclusionLabel);
        queues["t1"][0].Issue.Identifier.Should().Be("epic-clean");
        queues["t1"][0].Phase.Should().Be(PipelineRunType.EpicReview);
        mockProvider.Verify(p => p.ListEpicPartsAsync(
            It.Is<IssueIdentifier>(id => id.Value == "epic-excluded"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddProjectEpicsAsync_RateLimitedWhileReadingSubIssues_KeepsTheFoundEpics_AndAsksForNoFurtherOne()
    {
        var phase1 = MakeIssue("epic-phase1", [AgentLabels.Epic]);
        var first = MakeIssue("epic-third-first", [AgentLabels.EpicInProgress]);
        var second = MakeIssue("epic-third-second", [AgentLabels.EpicInProgress]);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.Epic)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage([phase1]));
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicApproved)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicInProgress)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage([first, second]));
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.Is<IssueIdentifier>(id => id.Value == "epic-third-first"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RateLimitExceededException(DateTimeOffset.UtcNow.AddMinutes(5)));
        var logger = new Mock<Serilog.ILogger>();
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object }, logger: logger);
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Issue.Identifier.Should().Be("epic-phase1");
        queues["t1"][0].Phase.Should().Be(PipelineRunType.DecompositionAnalysis);
        mockProvider.Verify(p => p.ListEpicPartsAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Once);
        mockProvider.Verify(p => p.ListEpicPartsAsync(
            It.Is<IssueIdentifier>(id => id.Value == "epic-third-second"), It.IsAny<CancellationToken>()), Times.Never);
        logger.Verify(l => l.Warning(
            It.IsAny<RateLimitExceededException>(),
            "Rate limited while looking for finished epics in tracker {IssueProviderId}", "ep-1"), Times.Once);
    }

    [Fact]
    public async Task AddProjectEpicsAsync_RateLimitedWhileListingPhase3Epics_KeepsEarlierCandidates()
    {
        var phase1 = MakeIssue("epic-phase1", [AgentLabels.Epic]);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.Epic)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SinglePage([phase1]));
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicApproved)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, It.IsAny<int>(), It.Is<string[]>(l => l.Contains(AgentLabels.EpicInProgress)), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RateLimitExceededException(DateTimeOffset.UtcNow.AddMinutes(5)));
        var logger = new Mock<Serilog.ILogger>();
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object }, logger: logger);
        var queues = PolledQueues("t1");

        await poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, CancellationToken.None);

        queues["t1"].Should().ContainSingle();
        queues["t1"][0].Issue.Identifier.Should().Be("epic-phase1");
        logger.Verify(l => l.Warning(
            It.IsAny<RateLimitExceededException>(),
            "Rate limited while looking for finished epics in tracker {IssueProviderId}", "ep-1"), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddProjectEpicsAsync_SubIssueReadCancelled_PropagatesOperationCanceled(bool callerCancelled)
    {
        var epic = MakeIssue("epic-review", [AgentLabels.EpicInProgress]);
        var mockProvider = Phase3EpicProvider(epic);
        using var cts = new CancellationTokenSource();
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns<IssueIdentifier, CancellationToken>((_, _) =>
            {
                if (callerCancelled) cts.Cancel();
                return Task.FromException<IReadOnlyList<EpicPart>>(
                    callerCancelled ? new OperationCanceledException(cts.Token) : new OperationCanceledException("timeout"));
            });
        var logger = new Mock<Serilog.ILogger>();
        var template = MakeTemplate("t1");
        var project = MakeProject("p1", "ep-1", [template.Id]);
        var poller = CreatePoller(issueProviders: new() { ["ep-1"] = mockProvider.Object }, logger: logger);
        var queues = PolledQueues("t1");

        var act = () => poller.AddProjectEpicsAsync(
            [project], new Dictionary<string, PipelineJobTemplate> { [template.Id] = template }, 3, queues, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Verify(l => l.Warning(
            It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<object?[]>()), Times.Never);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task PollTemplateQueuesAsync_Phase3Epic_IsQueuedOnlyWithDecompositionEnabled(bool decompositionEnabled, int expected)
    {
        var epic = MakeIssue("epic-review", [AgentLabels.EpicInProgress]);
        var mockProvider = Phase3EpicProvider(epic);
        mockProvider
            .Setup(p => p.ListEpicPartsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClosedPart("1")]);
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "Template-t1",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1",
            Enabled = true,
            ImplementationEnabled = false,
            ReviewEnabled = false,
            TriageEnabled = false,
            DecompositionEnabled = decompositionEnabled
        };
        var poller = CreatePoller(
            issueProviders: new() { ["ip-1"] = mockProvider.Object },
            repoProviders: new() { ["rp-1"] = mockRepoProvider.Object });

        var (_, _, decompQueues, _, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, new ConcurrentDictionary<string, ConfigStatusSnapshot>(), _ => { }, _ => { }, () => { },
            CancellationToken.None);

        decompQueues["t1"].Should().HaveCount(expected);
        if (expected > 0)
        {
            decompQueues["t1"][0].Phase.Should().Be(PipelineRunType.EpicReview);
            decompQueues["t1"][0].Issue.Identifier.Should().Be("epic-review");
        }
    }
}
