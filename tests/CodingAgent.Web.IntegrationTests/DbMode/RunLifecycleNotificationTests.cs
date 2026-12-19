using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.IntegrationTests.DbMode;

/// <summary>
/// Spec 059 DD1: the run lifecycle publishes exactly one notification per terminal transition, at the shared
/// terminal cleanup, and stays silent for outcomes without an event, requeues, and losing replicas.
/// </summary>
public sealed class RunLifecycleNotificationTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.NewGuid();

    private readonly DbContextOptions<PipelineDbContext> _dbOptions;
    private readonly InMemoryDbContextFactory _dbFactory;
    private readonly WorkItemTransitionService _transitionService;
    private readonly WorkItemFallbackTransitionService _fallbackTransitionService;
    private readonly OrchestratorRunService _runService;
    private readonly AgentRegistryService _registry;
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService;
    private readonly Mock<ILabelService> _mockLabelService;
    private readonly Mock<ILogger> _mockLogger;
    private readonly FakeNotificationPublisher _publisher = new();

    public RunLifecycleNotificationTests()
    {
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(databaseName: $"RunLifecycleNotification-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        using (var ctx = new InMemoryPipelineDbContext(_dbOptions))
        {
            ctx.Database.EnsureCreated();
        }

        _dbFactory = new InMemoryDbContextFactory(_dbOptions);
        _transitionService = new WorkItemTransitionService(_dbFactory, NullLogger<WorkItemTransitionService>.Instance);
        _mockLogger = new Mock<ILogger>();
        _runService = new OrchestratorRunService(_mockLogger.Object);
        _registry = new AgentRegistryService(_mockLogger.Object);
        _mockHistoryService = new Mock<IPipelineRunHistoryService>();
        _mockLabelService = new Mock<ILabelService>();
        _fallbackTransitionService = new WorkItemFallbackTransitionService(
            _transitionService,
            NullLogger<WorkItemFallbackTransitionService>.Instance);
    }

    public void Dispose()
    {
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        GC.SuppressFinalize(this);
    }

    private RunLifecycleManager CreateManager(INotificationPublisher? notifications) => new(
        new RunLifecycleManagerDependencies(
            _runService,
            _mockHistoryService.Object,
            _registry,
            _mockLabelService.Object,
            _mockLogger.Object,
            WorkItemFallbackTransition: _fallbackTransitionService,
            Notifications: notifications));

    private async Task<PipelineRun> SeedRunAsync(
        Action<PipelineRun>? configure = null,
        WorkItemStatus status = WorkItemStatus.Running,
        PipelineRunType runType = PipelineRunType.Implementation,
        string issueProviderConfigId = "ip-1")
    {
        var id = Guid.NewGuid();
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.WorkItems.Add(new WorkItemEntity
            {
                Id = id,
                IssueIdentifier = "owner/repo#812",
                IssueProviderConfigId = issueProviderConfigId,
                Status = status,
                CreatedAt = DateTime.UtcNow,
                TaskType = WorkItemTaskType.Implementation
            });
            await db.SaveChangesAsync();
        }

        var run = new PipelineRun
        {
            RunId = id.ToString(),
            IssueIdentifier = "owner/repo#812",
            IssueTitle = "Add dark mode toggle",
            IssueProviderConfigId = issueProviderConfigId,
            RepoProviderConfigId = "rp-1",
            StartedAt = DateTime.UtcNow,
            RunType = runType,
            ProjectId = ProjectId.ToString(),
            ProjectName = "frontend"
        };
        configure?.Invoke(run);
        _runService.AddRun(run);
        return run;
    }

    private async Task<WorkItemStatus?> GetWorkItemStatusAsync(string runId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var item = await db.WorkItems.FindAsync(Guid.Parse(runId));
        return item?.Status;
    }

    [Fact]
    public async Task FailRunAsync_PublishesOneRunFailed()
    {
        var run = await SeedRunAsync();
        var manager = CreateManager(_publisher);

        var result = await manager.FailRunAsync(run.RunId, "boom");

        result.Should().NotBeNull();
        var notification = _publisher.Events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(NotificationEventKinds.RunFailed);
        notification.ProjectId.Should().Be(ProjectId);
        notification.RunId.Should().Be(run.RunId);
        notification.OccurredAt.Should().Be(result!.CompletedAtOffset);
        notification.Values["project"].Should().Be("frontend");
    }

    [Fact]
    public async Task CompleteRunAsync_Failed_PublishesOneRunFailed()
    {
        var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.Failed);
        var manager = CreateManager(_publisher);

        await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Failed, "boom", FailureReason.AgentError);

        _publisher.Events.Should().ContainSingle()
            .Which.Kind.Should().Be(NotificationEventKinds.RunFailed);
    }

    [Fact]
    public async Task CompleteRunAsync_DraftPr_PublishesOneRunFailed()
    {
        var run = await SeedRunAsync(r =>
        {
            r.CurrentStep = PipelineStep.Completed;
            r.PullRequestUrl = "https://github.com/owner/repo/pull/813";
            r.IsDraftPr = true;
        });
        var manager = CreateManager(_publisher);

        await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        _publisher.Events.Should().ContainSingle()
            .Which.Kind.Should().Be(NotificationEventKinds.RunFailed);
    }

    [Fact]
    public async Task CompleteRunAsync_PrCreated_PublishesOneRunPrReady()
    {
        var run = await SeedRunAsync(r =>
        {
            r.CurrentStep = PipelineStep.Completed;
            r.PullRequestUrl = "https://github.com/owner/repo/pull/813";
            r.IsDraftPr = false;
        });
        var manager = CreateManager(_publisher);

        await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        _publisher.Events.Should().ContainSingle()
            .Which.Kind.Should().Be(NotificationEventKinds.RunPrReady);
    }

    [Fact]
    public async Task CompleteRunAsync_NotReady_PublishesOneRunNeedsRefinement()
    {
        var run = await SeedRunAsync(r =>
        {
            r.AnalysisRecommendation = AnalysisGateResult.NotReady;
            r.CurrentStep = PipelineStep.Completed;
        });
        var manager = CreateManager(_publisher);

        await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        _publisher.Events.Should().ContainSingle()
            .Which.Kind.Should().Be(NotificationEventKinds.RunNeedsRefinement);
    }

    [Fact]
    public async Task CompleteRunAsync_DecompositionAnalysisSucceeded_PublishesOnePlanReady()
    {
        var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.Completed,
            runType: PipelineRunType.DecompositionAnalysis);
        var manager = CreateManager(_publisher);

        await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        _publisher.Events.Should().ContainSingle()
            .Which.Kind.Should().Be(NotificationEventKinds.PlanReady);
    }

    [Fact]
    public async Task CompleteRunAsync_PlainSucceeded_PublishesNothing()
    {
        var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.Completed);
        var manager = CreateManager(_publisher);

        var result = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        result.Should().NotBeNull();
        (await GetWorkItemStatusAsync(run.RunId)).Should().Be(WorkItemStatus.Succeeded);
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task CompleteRunAsync_WontDo_PublishesNothing()
    {
        var run = await SeedRunAsync(r =>
        {
            r.AnalysisRecommendation = AnalysisGateResult.WontDo;
            r.CurrentStep = PipelineStep.Completed;
        });
        var manager = CreateManager(_publisher);

        var result = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        result.Should().NotBeNull();
        (await GetWorkItemStatusAsync(run.RunId)).Should().Be(WorkItemStatus.Succeeded);
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task CompleteRunAsync_ConflictRestart_PublishesNothing()
    {
        var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.ConflictRestart);
        var manager = CreateManager(_publisher);

        var result = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Failed);

        result.Should().NotBeNull();
        (await GetWorkItemStatusAsync(run.RunId)).Should().Be(WorkItemStatus.Failed);
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task CancelRunAsync_PublishesNothing()
    {
        var run = await SeedRunAsync();
        var manager = CreateManager(_publisher);

        var result = await manager.CancelRunAsync(run.RunId);

        result.Should().NotBeNull();
        (await GetWorkItemStatusAsync(run.RunId)).Should().Be(WorkItemStatus.Cancelled);
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task CancelRunAsync_WhenWorkItemAlreadyFailed_PublishesRunFailed()
    {
        var run = await SeedRunAsync(status: WorkItemStatus.Failed);
        var manager = CreateManager(_publisher);

        var result = await manager.CancelRunAsync(run.RunId);

        result.Should().NotBeNull();
        result!.CurrentStep.Should().Be(PipelineStep.Failed);
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(
                It.Is<PipelineRun>(r => r.ResolveTerminalOutcome() == RunOutcome.Failed),
                It.IsAny<CancellationToken>()), Times.Once);
        var notification = _publisher.Events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(NotificationEventKinds.RunFailed);
        notification.RunId.Should().Be(run.RunId);
    }

    [Fact]
    public async Task RequeueRunAsync_PublishesNothing()
    {
        var run = await SeedRunAsync();
        var manager = CreateManager(_publisher);

        var result = await manager.RequeueRunAsync(run.RunId, "Requeued",
            new RequeueTarget(PipelineRunType.Implementation, "owner/repo#812", "ip-1", "rp-1", null),
            CancellationToken.None);

        result.Should().NotBeNull();
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task FailRunAsync_ConsolidationRun_PublishesNothing()
    {
        var run = await SeedRunAsync(issueProviderConfigId: ConsolidationConstants.ProviderConfigId);
        var manager = CreateManager(_publisher);

        var result = await manager.FailRunAsync(run.RunId, "boom");

        result.Should().NotBeNull();
        (await GetWorkItemStatusAsync(run.RunId)).Should().Be(WorkItemStatus.Failed);
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task CompleteRunAsync_WhenWorkItemAlreadySucceeded_PublishesTheStoredOutcome()
    {
        var run = await SeedRunAsync(
            r =>
            {
                r.CurrentStep = PipelineStep.Completed;
                r.PullRequestUrl = "https://github.com/owner/repo/pull/813";
                r.IsDraftPr = false;
            },
            status: WorkItemStatus.Succeeded);
        var manager = CreateManager(_publisher);

        var result = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Failed);

        result.Should().BeNull();
        _publisher.Events.Should().ContainSingle()
            .Which.Kind.Should().Be(NotificationEventKinds.RunPrReady);
    }

    [Fact]
    public async Task CompleteRunAsync_CalledTwice_PublishesOnce()
    {
        var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.Failed);
        var manager = CreateManager(_publisher);

        var first = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Failed, "boom", FailureReason.AgentError);
        var second = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Failed, "boom", FailureReason.AgentError);

        first.Should().NotBeNull();
        second.Should().BeNull();
        _publisher.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task CompleteRunAsync_TwoReplicasRace_PublishesExactlyOneEvent()
    {
        var managerA = CreateManager(_publisher);
        var managerB = CreateManager(_publisher);

        for (var i = 0; i < 20; i++)
        {
            var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.Failed);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var taskA = Task.Run(async () =>
            {
                await start.Task;
                return await managerA.CompleteRunAsync(run.RunId, WorkItemStatus.Failed, "boom", FailureReason.AgentError);
            });
            var taskB = Task.Run(async () =>
            {
                await start.Task;
                return await managerB.CompleteRunAsync(run.RunId, WorkItemStatus.Failed, "boom", FailureReason.AgentError);
            });

            start.SetResult();
            var results = await Task.WhenAll(taskA, taskB);

            results.Count(r => r is not null).Should().Be(1);
        }

        _publisher.Events.Should().HaveCount(20);
        _publisher.Events.Select(e => e.RunId).Distinct().Should().HaveCount(20);
    }

    [Fact]
    public async Task CompleteAndFailRace_PublishesExactlyOneEvent()
    {
        var managerA = CreateManager(_publisher);
        var managerB = CreateManager(_publisher);

        for (var i = 0; i < 20; i++)
        {
            var run = await SeedRunAsync(r => r.CurrentStep = PipelineStep.Failed);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var taskA = Task.Run(async () =>
            {
                await start.Task;
                return await managerA.CompleteRunAsync(run.RunId, WorkItemStatus.Failed, "boom", FailureReason.AgentError);
            });
            var taskB = Task.Run(async () =>
            {
                await start.Task;
                return await managerB.FailRunAsync(run.RunId, "timeout");
            });

            start.SetResult();
            var results = await Task.WhenAll(taskA, taskB);

            results.Count(r => r is not null).Should().Be(1);
        }

        _publisher.Events.Should().HaveCount(20);
        _publisher.Events.Select(e => e.RunId).Distinct().Should().HaveCount(20);
    }

    [Fact]
    public async Task CompleteRunAsync_WhenPublisherThrows_StillCompletes()
    {
        var throwing = new Mock<INotificationPublisher>();
        throwing.Setup(p => p.Publish(It.IsAny<NotificationEvent>()))
            .Throws(new InvalidOperationException("boom"));
        var run = await SeedRunAsync(r =>
        {
            r.CurrentStep = PipelineStep.Completed;
            r.PullRequestUrl = "https://github.com/owner/repo/pull/813";
            r.IsDraftPr = false;
        });
        var manager = CreateManager(throwing.Object);

        var result = await manager.CompleteRunAsync(run.RunId, WorkItemStatus.Succeeded);

        result.Should().NotBeNull();
        throwing.Verify(p => p.Publish(It.IsAny<NotificationEvent>()), Times.Once);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var item = await db.WorkItems.FindAsync(Guid.Parse(run.RunId));
            item!.Status.Should().Be(WorkItemStatus.Succeeded);
        }
        _mockHistoryService.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class InMemoryPipelineDbContext : PipelineDbContext
    {
        public InMemoryPipelineDbContext(DbContextOptions<PipelineDbContext> options)
            : base(options) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var rowVersionProp = entityType.FindProperty("RowVersion");
                if (rowVersionProp != null)
                {
                    rowVersionProp.IsConcurrencyToken = false;
                    rowVersionProp.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var indexesToRemove = entityType.GetIndexes()
                    .Where(i => i.GetFilter() != null)
                    .ToList();
                foreach (var index in indexesToRemove)
                {
                    entityType.RemoveIndex(index);
                }
            }
        }
    }

    private sealed class InMemoryDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;

        public InMemoryDbContextFactory(DbContextOptions<PipelineDbContext> options)
            => _options = options;

        public PipelineDbContext CreateDbContext()
            => new InMemoryPipelineDbContext(_options);

        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }
}
