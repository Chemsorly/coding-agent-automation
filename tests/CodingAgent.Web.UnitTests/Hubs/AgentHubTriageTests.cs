using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Serilog;
using Xunit;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// The agent hub's triage operations: recording a reported result against the run's own triage, refusing
/// results from other runs, refusing issue creation for triage runs, and letting a triage list the open
/// issues of its project's trackers.
/// </summary>
public sealed class AgentHubTriageTests
{
    private const string ValidResult = """
        { "verdict": "cause_found", "summary": "s", "investigated": [ { "check": "c", "where": "w", "result": "r" } ] }
        """;

    private static readonly Guid ProjectId = Guid.NewGuid();

    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<ITriageStore> _store = new();
    private readonly Mock<ILogger> _logger = new();
    private readonly Mock<IAgentTokenRefreshService> _tokens = new();

    public AgentHubTriageTests()
    {
        _facade.Setup(f => f.LoadTemplatesForProjectAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "tpl-api", Name = "api", RepoProviderId = "rp-1", IssueProviderId = "t-1", Enabled = true },
                new() { Id = "tpl-web", Name = "web", RepoProviderId = "rp-2", IssueProviderId = "t-1", Enabled = true },
                new() { Id = "tpl-old", Name = "old", RepoProviderId = "rp-3", IssueProviderId = "t-1", Enabled = false },
            });
    }

    private HubTriageOperations Ops() => new(_facade.Object, _store.Object, _logger.Object);

    private AgentHub CreateHub(IHubTriageOperations? triageOps)
    {
        var hub = new AgentHub(new AgentHubDependencies(
            Facade: _facade.Object,
            ChatNotifier: Mock.Of<IChatNotifier>(),
            ChangeNotifier: Mock.Of<IChangeNotifier>(),
            ConsolidationOps: Mock.Of<IHubConsolidationOperations>(),
            IssueOps: Mock.Of<IHubIssueOperations>(),
            LifecycleService: Mock.Of<IAgentJobLifecycleService>(),
            TokenRefreshService: _tokens.Object,
            Logger: _logger.Object,
            OrphanRecoveryService: Mock.Of<IAgentOrphanRecoveryService>(),
            UiContext: HubTestHelpers.CreateNoOpHubContext(),
            TriageOps: triageOps));
        var ctx = new Mock<HubCallerContext>();
        ctx.Setup(c => c.ConnectionId).Returns("conn-1");
        hub.Context = ctx.Object;
        hub.Groups = new Mock<IGroupManager>().Object;
        return hub;
    }

    private void SetupRecord(WorkItemTaskType taskType, string tracker, string identifier, Guid? projectId = null) =>
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemRunRecord
            {
                TaskType = taskType,
                IssueIdentifier = identifier,
                IssueProviderConfigId = tracker,
                RepoProviderConfigId = "rp-1",
                ProjectId = projectId ?? ProjectId,
            });

    private static PipelineRun Run(PipelineRunType runType, string tracker = "t-1", string? projectId = null) => new()
    {
        RunId = "job-1",
        IssueIdentifier = "431",
        IssueTitle = "Order confirmation spins forever",
        IssueUrl = "https://tracker/431",
        IssueProviderConfigId = tracker,
        RepoProviderConfigId = "rp-1",
        RunType = runType,
        ProjectId = projectId ?? ProjectId.ToString(),
    };

    // ── RecordResultAsync ─────────────────────────────────────────────────────

    [Fact]
    public async Task RecordResult_OperatorTriage_UsesTheKeyFromTheWorkItemRecord()
    {
        var triageId = Guid.NewGuid();
        SetupRecord(WorkItemTaskType.Triage, TriageConstants.ProviderConfigId, TriageConstants.IssueIdentifierFor(triageId));
        TriageResultReport? report = null;
        _store.Setup(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()))
            .Callback<TriageResultReport, CancellationToken>((r, _) => report = r)
            .ReturnsAsync(new TriageRecord
            {
                Id = triageId,
                ProjectId = ProjectId.ToString(),
                Source = TriageSource.Operator,
                Title = "t",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        await Ops().RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        report!.Source.Should().Be(TriageSource.Operator);
        report.KeyProviderConfigId.Should().Be(TriageConstants.ProviderConfigId);
        report.KeyIdentifier.Should().Be(TriageConstants.IssueIdentifierFor(triageId));
        report.WorkItemId.Should().Be("job-1");
        report.ProjectId.Should().Be(ProjectId.ToString("D"));
        report.Result.Verdict.Should().Be(TriageVerdict.CauseFound);
    }

    [Fact]
    public async Task RecordResult_TrackerTriage_PassesTheIssueTitleAndUrlFromTheRun()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(Run(PipelineRunType.Triage));
        TriageResultReport? report = null;
        _store.Setup(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()))
            .Callback<TriageResultReport, CancellationToken>((r, _) => report = r)
            .ReturnsAsync(new TriageRecord
            {
                Id = Guid.NewGuid(),
                ProjectId = ProjectId.ToString(),
                Source = TriageSource.Issue,
                Title = "t",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        await Ops().RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        report!.Source.Should().Be(TriageSource.Issue);
        report.KeyProviderConfigId.Should().Be("t-1");
        report.KeyIdentifier.Should().Be("431");
        report.IssueTitle.Should().Be("Order confirmation spins forever");
        report.IssueUrl.Should().Be("https://tracker/431");
    }

    [Theory]
    [InlineData(WorkItemTaskType.Implementation)]
    [InlineData(WorkItemTaskType.Decomposition)]
    public async Task RecordResult_FromAnotherRunType_IsRefused(WorkItemTaskType taskType)
    {
        // An implementation run on the same issue must not be able to write a triage's result
        SetupRecord(taskType, "t-1", "431");

        var act = () => Ops().RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        await act.Should().ThrowAsync<HubException>().WithMessage("*not a triage run*");
        _store.Verify(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecordResult_UnknownJob_IsRefused()
    {
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemRunRecord?)null);

        var act = () => Ops().RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        await act.Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task RecordResult_UnreadableResult_IsRefused()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");

        var act = () => Ops().RecordResultAsync(new JobId("job-1"), """{ "verdict": "maybe" }""", CancellationToken.None);

        await act.Should().ThrowAsync<HubException>().WithMessage("*could not be read*");
    }

    [Fact]
    public async Task RecordResult_CauseWithoutChecks_IsRefusedByTheServersValidation()
    {
        // The agent pod validates too, but the hub is the boundary the stored record relies on
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");

        var act = () => Ops().RecordResultAsync(new JobId("job-1"),
            """{ "verdict": "cause_found", "summary": "s", "investigated": [] }""", CancellationToken.None);

        await act.Should().ThrowAsync<HubException>().WithMessage("*is not valid*");
        _store.Verify(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecordResult_DraftForARepositoryOutsideTheProject_MovesToTheExecutorsRepository()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");
        TriageResultReport? report = null;
        _store.Setup(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()))
            .Callback<TriageResultReport, CancellationToken>((r, _) => report = r)
            .ReturnsAsync(new TriageRecord
            {
                Id = Guid.NewGuid(),
                ProjectId = ProjectId.ToString(),
                Source = TriageSource.Issue,
                Title = "t",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        await Ops().RecordResultAsync(new JobId("job-1"), """
            {
              "verdict": "cause_found", "summary": "s",
              "investigated": [ { "check": "c", "where": "w", "result": "r" } ],
              "drafts": [
                { "id": "d1", "targetRepository": "web", "title": "Fix web", "body": "b" },
                { "id": "d2", "targetRepository": "old", "title": "Fix old", "body": "b" }
              ]
            }
            """, CancellationToken.None);

        report!.Result.Drafts.Select(d => d.TargetRepository).Should().Equal("web", "api");
        report.Result.Drafts[1].Warning.Should().NotBeNullOrEmpty("a disabled repository is not one of the project's");
    }

    [Fact]
    public async Task RecordResult_RunWithoutProject_IsRefused()
    {
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemRunRecord
            {
                TaskType = WorkItemTaskType.Triage,
                IssueIdentifier = "431",
                IssueProviderConfigId = "t-1",
                ProjectId = null,
            });

        var act = () => Ops().RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        await act.Should().ThrowAsync<HubException>().WithMessage("*has no project*");
    }

    [Fact]
    public async Task RecordResult_StoreRefuses_IsReportedToTheAgent()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");
        _store.Setup(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("belongs to another project"));

        var act = () => Ops().RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        await act.Should().ThrowAsync<HubException>().WithMessage("*could not be recorded: belongs to another project");
    }

    [Fact]
    public async Task IsTriageRun_UsesTheInMemoryRun_ThenTheWorkItem_AndFailsClosed()
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(Run(PipelineRunType.Implementation));
        (await Ops().IsTriageRunAsync(new JobId("job-1"), CancellationToken.None)).Should().BeFalse();

        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        SetupRecord(WorkItemTaskType.Implementation, "t-1", "431");
        (await Ops().IsTriageRunAsync(new JobId("job-1"), CancellationToken.None)).Should().BeFalse();

        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemRunRecord?)null);
        (await Ops().IsTriageRunAsync(new JobId("job-1"), CancellationToken.None)).Should().BeTrue("an unknown job fails closed");
    }

    private async Task<(FakeNotificationPublisher Publisher, Guid TriageId, DateTimeOffset UpdatedAt)> RecordWithStateAsync(
        TriageState state, PipelineRun? run = null)
    {
        var triageId = Guid.NewGuid();
        var updatedAt = DateTimeOffset.UtcNow;
        if (run is not null)
            _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _store.Setup(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TriageRecord
            {
                Id = triageId,
                ProjectId = ProjectId.ToString(),
                Source = TriageSource.Issue,
                Title = "Checkout spins forever",
                CreatedAt = updatedAt,
                UpdatedAt = updatedAt,
                State = state,
            });
        var publisher = new FakeNotificationPublisher();
        await new HubTriageOperations(_facade.Object, _store.Object, _logger.Object, publisher)
            .RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);
        return (publisher, triageId, updatedAt);
    }

    [Fact]
    public async Task RecordResult_NeedsReview_PublishesOneTriageNeedsYou()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");
        var run = Run(PipelineRunType.Triage);
        run.ProjectName = "checkout";

        var (publisher, triageId, updatedAt) = await RecordWithStateAsync(TriageState.NeedsReview, run);

        var notification = publisher.Events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(NotificationEventKinds.TriageNeedsYou);
        notification.TriageId.Should().Be(triageId);
        notification.OccurredAt.Should().Be(updatedAt);
        notification.Values["project"].Should().Be("checkout");
    }

    [Fact]
    public async Task RecordResult_NeedsInput_PublishesOneTriageNeedsYou()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");

        var (publisher, triageId, _) = await RecordWithStateAsync(TriageState.NeedsInput);

        var notification = publisher.Events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(NotificationEventKinds.TriageNeedsYou);
        notification.TriageId.Should().Be(triageId);
    }

    [Fact]
    public async Task RecordResult_NotABug_PublishesNothing()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");

        var (publisher, _, _) = await RecordWithStateAsync(TriageState.NotABug);

        publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task RecordResult_FromAnotherRunType_PublishesNothing()
    {
        SetupRecord(WorkItemTaskType.Implementation, "t-1", "431");
        var publisher = new FakeNotificationPublisher();

        var act = () => new HubTriageOperations(_facade.Object, _store.Object, _logger.Object, publisher)
            .RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        await act.Should().ThrowAsync<HubException>();
        publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task RecordResult_WhenPublisherThrows_IsStillRecorded()
    {
        SetupRecord(WorkItemTaskType.Triage, "t-1", "431");
        _store.Setup(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TriageRecord
            {
                Id = Guid.NewGuid(),
                ProjectId = ProjectId.ToString(),
                Source = TriageSource.Issue,
                Title = "Checkout spins forever",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                State = TriageState.NeedsReview,
            });
        var throwing = new Mock<INotificationPublisher>();
        throwing.Setup(p => p.Publish(It.IsAny<NotificationEvent>()))
            .Throws(new InvalidOperationException("boom"));

        var act = () => new HubTriageOperations(_facade.Object, _store.Object, _logger.Object, throwing.Object)
            .RecordResultAsync(new JobId("job-1"), ValidResult, CancellationToken.None);

        await act.Should().NotThrowAsync();
        throwing.Verify(p => p.Publish(It.IsAny<NotificationEvent>()), Times.Once);
        _store.Verify(s => s.RecordResultAsync(It.IsAny<TriageResultReport>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Token refresh ─────────────────────────────────────────────────────────

    [Fact]
    public async Task RequestTokenRefresh_ForATriageRun_NeverGrantsIssueWriteAccess()
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(Run(PipelineRunType.Triage));
        SetupTokens();

        await CreateHub(Ops()).RequestTokenRefresh(new JobId("job-1"), ProviderKind.Repository, includeIssuePermission: true);

        _tokens.Verify(t => t.RefreshTokenAsync("job-1", ProviderKind.Repository, It.IsAny<CancellationToken>(), false), Times.Once);
    }

    [Fact]
    public async Task RequestTokenRefresh_ForAnImplementationRun_NeverGrantsIssueWriteAccess()
    {
        SetupTokens();

        await CreateHub(Ops()).RequestTokenRefresh(new JobId("job-1"), ProviderKind.Repository, includeIssuePermission: true);

        _tokens.Verify(t => t.RefreshTokenAsync("job-1", ProviderKind.Repository, It.IsAny<CancellationToken>(), false), Times.Once);
    }

    private void SetupTokens() =>
        _tokens.Setup(t => t.RefreshTokenAsync(It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new TokenRefreshResponse { Token = "tok", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });

    [Fact]
    public async Task ReportTriageResult_WithoutTriageOperations_IsRefused()
    {
        var act = () => CreateHub(triageOps: null).ReportTriageResult(new JobId("job-1"), ValidResult);

        await act.Should().ThrowAsync<HubException>();
    }

    // ── Issue creation ────────────────────────────────────────────────────────

    [Fact]
    public async Task RequestCreateIssue_ForATriageRun_IsRefused()
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(Run(PipelineRunType.Triage));

        var act = () => CreateHub(Ops()).RequestCreateIssue(new JobId("job-1"), "t", "b", []);

        await act.Should().ThrowAsync<HubException>().WithMessage("*triage run*");
        _facade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_ForATriageRunWithoutInMemoryRun_FailsClosed()
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        SetupRecord(WorkItemTaskType.Triage, TriageConstants.ProviderConfigId, "triage:x");

        var act = () => CreateHub(Ops()).RequestCreateIssueForProvider(new JobId("job-1"), "t-2", "t", "b", []);

        await act.Should().ThrowAsync<HubException>().WithMessage("*triage run*");
    }

    [Fact]
    public async Task RequestListOpenIssuesForProvider_ATriageMayListItsProjectsTrackers_ButNoOthers()
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(Run(PipelineRunType.Triage, tracker: TriageConstants.ProviderConfigId));
        _facade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "t-2", DisplayName = "t-2", ProviderType = "GitHub", Kind = ProviderKind.Issue },
                new() { Id = "t-other", DisplayName = "t-other", ProviderType = "GitHub", Kind = ProviderKind.Issue },
            });
        _facade.Setup(f => f.LoadTemplatesForProjectAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "tpl-1", Name = "api", IssueProviderId = "t-2", RepoProviderId = "rp-2", Enabled = true },
            });
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        provider.Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [], Page = 1, PageSize = 50, HasMore = false });
        _facade.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);
        var hub = CreateHub(Ops());

        var allowed = await hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "t-2", 1, 50, null);
        var refused = () => hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "t-other", 1, 50, null);

        allowed.Items.Should().BeEmpty();
        await refused.Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task RequestListClosedIssuesForProvider_ATriageMayListItsProjectsTrackersAndItsOwn_ButNoOthers()
    {
        // The triaged issue lives in the epic tracker, which no template uses
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(Run(PipelineRunType.Triage, tracker: "t-epic"));
        _facade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { "t-epic", "t-2", "t-disabled", "t-other" }
                .Select(id => new ProviderConfig { Id = id, DisplayName = id, ProviderType = "GitHub", Kind = ProviderKind.Issue })
                .ToList());
        _facade.Setup(f => f.LoadTemplatesForProjectAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "tpl-1", Name = "api", IssueProviderId = "t-2", RepoProviderId = "rp-2", Enabled = true },
                new() { Id = "tpl-2", Name = "old", IssueProviderId = "t-disabled", RepoProviderId = "rp-3", Enabled = false },
            });
        var since = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
        var closed = new IssueSummary { Identifier = "5", Title = "Retry storm", Labels = [] };
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        // Without author lookups: a public tracker has hundreds of unknown authors, and each would cost a request
        provider.Setup(p => p.ListClosedIssuesAsync(1, 50, null, since, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [closed], Page = 1, PageSize = 50, HasMore = false });
        _facade.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);
        var hub = CreateHub(Ops());

        foreach (var tracker in new[] { "t-2", "t-epic" })
        {
            var page = await hub.RequestListClosedIssuesForProvider(new JobId("job-1"), tracker, 1, 50, null, since);
            page.Items.Should().ContainSingle().Which.Identifier.Should().Be("5");
        }

        foreach (var tracker in new[] { "t-disabled", "t-other" })
        {
            var refused = () => hub.RequestListClosedIssuesForProvider(new JobId("job-1"), tracker, 1, 50, null, since);
            await refused.Should().ThrowAsync<HubException>().WithMessage($"*{tracker}*not in the scope*");
        }
    }
}
