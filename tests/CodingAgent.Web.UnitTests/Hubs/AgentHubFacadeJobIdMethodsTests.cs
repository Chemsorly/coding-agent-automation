using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Tests for AgentHubFacade methods that were changed by the JobId migration and remain
/// uncovered: GetWorkItemRetryCountAsync, RequeueWorkItemAsync, GetWorkItemProviderConfigIdsAsync,
/// TouchLastProgressAsync, GetWorkItemIssueMetadataAsync, and Signal with PendingDrainService.
/// Uses in-memory SQLite for DB-dependent tests.
/// </summary>
public sealed class AgentHubFacadeJobIdMethodsTests : IDisposable
{
    private readonly DbContextOptions<PipelineDbContext> _dbOptions;
    private readonly InMemoryDbContextFactory _dbFactory;
    private readonly WorkItemTransitionService _transitionService;
    private readonly AgentHubFacade _facade;

    public AgentHubFacadeJobIdMethodsTests()
    {
        var dbName = $"FacadeJobIdMethods-{Guid.NewGuid()}";
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        _dbFactory = new InMemoryDbContextFactory(_dbOptions);
        _transitionService = new WorkItemTransitionService(
            _dbFactory, NullLogger<WorkItemTransitionService>.Instance);

        var mockLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockLogger.Object);
        var runService = new OrchestratorRunService(mockLogger.Object);

        _facade = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry, runService,
            Mock.Of<IPipelineRunHistoryService>(),
            Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(),
            NullLogger<AgentHubFacadeDependencies>.Instance,
            TransitionStore: new PostgresWorkItemTransitionStore(_dbFactory, _transitionService)));
    }

    public void Dispose() { GC.SuppressFinalize(this); }

    private async Task<Guid> SeedWorkItem(
        WorkItemStatus initialStatus = WorkItemStatus.Pending,
        string? payload = null,
        string? issueIdentifier = null,
        string? issueProviderConfigId = null)
    {
        var id = Guid.NewGuid();
        await using var db = _dbFactory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id,
            IssueIdentifier = issueIdentifier ?? "org/repo#1",
            IssueProviderConfigId = issueProviderConfigId ?? "ip-1",
            Status = initialStatus,
            AgentSelector = "dotnet",
            TaskType = WorkItemTaskType.Implementation,
            CreatedAt = DateTimeOffset.UtcNow,
            TimeoutSeconds = 3600,
            Payload = payload ?? "{}"
        });
        await db.SaveChangesAsync();
        return id;
    }

    // ── GetWorkItemRetryCountAsync ────────────────────────────────────────

    [Fact]
    public async Task GetWorkItemRetryCountAsync_NullTransitionService_ReturnsZero()
    {
        var mockLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockLogger.Object);
        var runService = new OrchestratorRunService(mockLogger.Object);

        var facadeWithout = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry, runService,
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance));

        var result = await facadeWithout.GetWorkItemRetryCountAsync(
            new JobId(Guid.NewGuid().ToString()), CancellationToken.None);

        result.Should().Be(0);
    }

    [Fact]
    public async Task GetWorkItemRetryCountAsync_InvalidGuid_ReturnsZero()
    {
        var result = await _facade.GetWorkItemRetryCountAsync("not-a-guid", CancellationToken.None);
        result.Should().Be(0);
    }

    [Fact]
    public async Task GetWorkItemRetryCountAsync_ValidItem_ReturnsRetryCount()
    {
        var id = await SeedWorkItem();
        // Set a retry count
        await using (var db = _dbFactory.CreateDbContext())
        {
            var item = await db.WorkItems.FindAsync(id);
            item!.RetryCount = 2;
            await db.SaveChangesAsync();
        }

        // TODO: [WARNING] Pass new JobId(id.ToString()) instead of id.ToString() (raw string via implicit
        // conversion) to make the JobId type constraint load-bearing. If GetWorkItemRetryCountAsync
        // reverted to string, this test would still compile and pass. The same applies to similar
        // DB-path tests in this file (RequeueWorkItemAsync_ValidItem_TransitionsToPending,
        // TouchLastProgressAsync_FirstTouch_UpdatesLastProgressAt, etc.).
        // See: review-findings.md [WARNING] AgentHubFacadeJobIdMethodsTests.cs:2039
        var result = await _facade.GetWorkItemRetryCountAsync(id.ToString(), CancellationToken.None);
        result.Should().Be(2);
    }

    [Fact]
    public async Task GetWorkItemRetryCountAsync_ItemNotFound_ReturnsZero()
    {
        var nonExistentId = Guid.NewGuid().ToString();
        var result = await _facade.GetWorkItemRetryCountAsync(nonExistentId, CancellationToken.None);
        result.Should().Be(0);
    }

    // ── RequeueWorkItemAsync ──────────────────────────────────────────────

    [Fact]
    public async Task RequeueWorkItemAsync_NullTransitionService_DoesNotThrow()
    {
        var mockLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockLogger.Object);
        var runService = new OrchestratorRunService(mockLogger.Object);

        var facadeWithout = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry, runService,
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance));

        var act = () => facadeWithout.RequeueWorkItemAsync(
            new JobId(Guid.NewGuid().ToString()), CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RequeueWorkItemAsync_InvalidGuid_DoesNotThrow()
    {
        var act = () => _facade.RequeueWorkItemAsync("not-a-guid", CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RequeueWorkItemAsync_ValidItem_TransitionsToPending()
    {
        // The requeue path transitions Failed→Pending (recovery path).
        // Dispatched→Pending was removed (the DispatchLoop that needed it is gone).
        var id = await SeedWorkItem(WorkItemStatus.Failed);

        await _facade.RequeueWorkItemAsync(id.ToString(), CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(id);
        item!.Status.Should().Be(WorkItemStatus.Pending);
    }

    [Fact]
    public async Task RequeueWorkItemAsync_WithEnabledLogger_LogsRequeued()
    {
        // The requeued LogInformation is wrapped in `if (_logger.IsEnabled(LogLevel.Information))`;
        // NullLogger returns false, so this test supplies an enabled logger to execute the body.
        var id = await SeedWorkItem(WorkItemStatus.Failed);
        var serilogLogger = new Mock<Serilog.ILogger>();
        var facadeLogger = new Mock<Microsoft.Extensions.Logging.ILogger<AgentHubFacadeDependencies>>();
        facadeLogger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var facade = new AgentHubFacade(new AgentHubFacadeDependencies(
            new AgentRegistryService(serilogLogger.Object),
            new OrchestratorRunService(serilogLogger.Object),
            Mock.Of<IPipelineRunHistoryService>(),
            Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(),
            facadeLogger.Object,
            TransitionStore: new PostgresWorkItemTransitionStore(_dbFactory, _transitionService)));

        await facade.RequeueWorkItemAsync(id.ToString(), CancellationToken.None);

        facadeLogger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once,
            "the re-queued log must be emitted when Information is enabled");
    }

    // ── GetWorkItemProviderConfigIdsAsync ─────────────────────────────────

    [Fact]
    public async Task GetWorkItemProviderConfigIdsAsync_NullDbFactory_ReturnsNull()
    {
        var mockLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockLogger.Object);
        var runService = new OrchestratorRunService(mockLogger.Object);

        var facadeWithout = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry, runService,
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance));

        var result = await facadeWithout.GetWorkItemProviderConfigIdsAsync(
            new JobId(Guid.NewGuid().ToString()), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemProviderConfigIdsAsync_InvalidGuid_ReturnsNull()
    {
        var result = await _facade.GetWorkItemProviderConfigIdsAsync("not-a-guid", CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemProviderConfigIdsAsync_ItemNotFound_ReturnsNull()
    {
        var result = await _facade.GetWorkItemProviderConfigIdsAsync(
            Guid.NewGuid().ToString(), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemProviderConfigIdsAsync_WithPayload_ReturnsConfigIds()
    {
        var payload = """{"repoProviderConfigId":"repo-cfg-1","brainProviderConfigId":"brain-cfg-1"}""";
        var id = await SeedWorkItem(payload: payload);

        var result = await _facade.GetWorkItemProviderConfigIdsAsync(id.ToString(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.Value.RepoProviderConfigId.Should().Be("repo-cfg-1");
        result.Value.BrainProviderConfigId.Should().Be("brain-cfg-1");
    }

    [Fact]
    public async Task GetWorkItemProviderConfigIdsAsync_EmptyPayload_ReturnsNullValues()
    {
        var id = await SeedWorkItem(payload: "{}");

        var result = await _facade.GetWorkItemProviderConfigIdsAsync(id.ToString(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.Value.RepoProviderConfigId.Should().BeNull();
        result.Value.BrainProviderConfigId.Should().BeNull();
    }

    // ── GetWorkItemRunRecordAsync / CanVerifyWorkItems ────────────────────

    [Fact]
    public void CanVerifyWorkItems_WithStore_IsTrue_WithoutStore_IsFalse()
    {
        var mockLogger = new Mock<ILogger>();
        var facadeWithout = new AgentHubFacade(new AgentHubFacadeDependencies(
            new AgentRegistryService(mockLogger.Object), new OrchestratorRunService(mockLogger.Object),
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance));

        _facade.CanVerifyWorkItems.Should().BeTrue();
        facadeWithout.CanVerifyWorkItems.Should().BeFalse();
    }

    [Fact]
    public async Task GetWorkItemRunRecordAsync_ReturnsOwnershipAndIdentityFromTheDatabase()
    {
        var id = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        await using (var db = _dbFactory.CreateDbContext())
        {
            db.WorkItems.Add(new WorkItemEntity
            {
                Id = id,
                IssueIdentifier = "org/repo#7",
                IssueProviderConfigId = "ip-db",
                Status = WorkItemStatus.Running,
                AgentSelector = "dotnet",
                TaskType = WorkItemTaskType.Review,
                CreatedAt = DateTimeOffset.UtcNow,
                TimeoutSeconds = 3600,
                K8sJobName = "caa-aabbccdd",
                AssignedAgentId = "caa-eeff0011",
                ProjectId = projectId,
                Payload = """{"repoProviderConfigId":"rp-db","brainProviderConfigId":"brain-db","pipelineProviderConfigId":"pipe-db"}"""
            });
            await db.SaveChangesAsync();
        }

        var record = await _facade.GetWorkItemRunRecordAsync(id.ToString(), CancellationToken.None);

        record.Should().NotBeNull();
        record!.TaskType.Should().Be(WorkItemTaskType.Review);
        record.IssueIdentifier.Should().Be("org/repo#7");
        record.IssueProviderConfigId.Should().Be("ip-db");
        record.RepoProviderConfigId.Should().Be("rp-db");
        record.BrainProviderConfigId.Should().Be("brain-db");
        record.PipelineProviderConfigId.Should().Be("pipe-db");
        record.ProjectId.Should().Be(projectId);
        record.IsOwnedBy("caa-aabbccdd").Should().BeTrue("the K8s Job's pod owns the work item");
        record.IsOwnedBy("caa-eeff0011").Should().BeTrue("the assigned agent owns the work item");
        record.IsOwnedBy("caa-11223344").Should().BeFalse();
    }

    [Fact]
    public async Task GetWorkItemRunRecordAsync_ReturnsTheConsolidationTemplateAndWhenThePersonQueuedIt()
    {
        // The payload as dispatch serializes it, so a wrong property name in the reader shows.
        var payload = JsonSerializer.Serialize(new JobDistributionRequest
        {
            IssueIdentifier = "RefactoringDetection:template-1",
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "rp-db",
            InitiatedBy = InitiatedByConstants.Manual,
            TaskType = WorkItemTaskType.Consolidation,
            TimeoutSeconds = 3600,
            ConsolidationTemplateId = "template-1",
            AcceptedAt = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero)
        }, PipelineJsonOptions.Default);
        var id = await SeedWorkItem(payload: payload);

        var record = await _facade.GetWorkItemRunRecordAsync(id.ToString(), CancellationToken.None);

        record!.ConsolidationTemplateId.Should().Be("template-1");
        record.AcceptedAt.Should().Be(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task GetWorkItemRunRecordAsync_ItemNotFound_ReturnsNull()
    {
        var record = await _facade.GetWorkItemRunRecordAsync(Guid.NewGuid().ToString(), CancellationToken.None);

        record.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemRunRecordAsync_NotAWorkItemId_ReturnsNull()
    {
        var record = await _facade.GetWorkItemRunRecordAsync("not-a-guid", CancellationToken.None);

        record.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemRunRecordAsync_StoreFails_Throws()
    {
        // A failed read must not look like "no such work item": the ownership check would then
        // silently reject a legitimate agent.
        var store = new Mock<IWorkItemTransitionStore>();
        store.Setup(s => s.GetWorkItemRunRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection refused"));
        var mockLogger = new Mock<ILogger>();
        var facade = new AgentHubFacade(new AgentHubFacadeDependencies(
            new AgentRegistryService(mockLogger.Object), new OrchestratorRunService(mockLogger.Object),
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance,
            TransitionStore: store.Object));

        var act = () => facade.GetWorkItemRunRecordAsync(Guid.NewGuid().ToString(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // ── GetWorkItemStatusAsync ────────────────────────────────────────────

    private static AgentHubFacade FacadeWithStatusReader(IWorkItemFallbackTransitionService? statusReader)
    {
        var mockLogger = new Mock<ILogger>();
        return new AgentHubFacade(new AgentHubFacadeDependencies(
            new AgentRegistryService(mockLogger.Object), new OrchestratorRunService(mockLogger.Object),
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance,
            WorkItemFallbackTransition: statusReader));
    }

    [Fact]
    public async Task GetWorkItemStatusAsync_ReadsTheStatus_AndReturnsNullWithoutAStoreOrForAnotherId()
    {
        var id = Guid.NewGuid();
        var reader = new Mock<IWorkItemFallbackTransitionService>();
        reader.Setup(r => r.GetCurrentStatusAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(WorkItemStatus.Cancelled);

        (await FacadeWithStatusReader(reader.Object).GetWorkItemStatusAsync(id.ToString(), CancellationToken.None))
            .Should().Be(WorkItemStatus.Cancelled);
        (await FacadeWithStatusReader(reader.Object).GetWorkItemStatusAsync("not-a-guid", CancellationToken.None))
            .Should().BeNull();
        (await FacadeWithStatusReader(null).GetWorkItemStatusAsync(id.ToString(), CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemStatusAsync_StoreFails_Throws()
    {
        // A failed read must not look like "no such work item" to orphan recovery.
        var reader = new Mock<IWorkItemFallbackTransitionService>();
        reader.Setup(r => r.GetCurrentStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection refused"));

        var act = () => FacadeWithStatusReader(reader.Object).GetWorkItemStatusAsync(Guid.NewGuid().ToString(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // ── TouchLastProgressAsync ────────────────────────────────────────────

    [Fact]
    public async Task TouchLastProgressAsync_NullDbFactory_DoesNotThrow()
    {
        var mockLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockLogger.Object);
        var runService = new OrchestratorRunService(mockLogger.Object);

        var facadeWithout = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry, runService,
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance));

        var act = () => facadeWithout.TouchLastProgressAsync(
            new JobId(Guid.NewGuid().ToString()), DateTimeOffset.UtcNow, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task TouchLastProgressAsync_InvalidGuid_DoesNotThrow()
    {
        var act = () => _facade.TouchLastProgressAsync("not-a-guid", DateTimeOffset.UtcNow, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task TouchLastProgressAsync_ItemNotFound_DoesNotThrow()
    {
        var act = () => _facade.TouchLastProgressAsync(
            Guid.NewGuid().ToString(), DateTimeOffset.UtcNow, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task TouchLastProgressAsync_FirstTouch_UpdatesLastProgressAt()
    {
        var id = await SeedWorkItem();
        var timestamp = DateTimeOffset.UtcNow;

        await _facade.TouchLastProgressAsync(id.ToString(), timestamp, CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(id);
        item!.LastProgressAt.Should().BeCloseTo(timestamp, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task TouchLastProgressAsync_RecentTouch_SkipsWrite()
    {
        var id = await SeedWorkItem();
        var recentTimestamp = DateTimeOffset.UtcNow.AddMinutes(-1); // 1 minute ago — within throttle window
        await using (var db = _dbFactory.CreateDbContext())
        {
            var item = await db.WorkItems.FindAsync(id);
            item!.LastProgressAt = recentTimestamp;
            await db.SaveChangesAsync();
        }

        var newTimestamp = DateTimeOffset.UtcNow;
        await _facade.TouchLastProgressAsync(id.ToString(), newTimestamp, CancellationToken.None);

        // Should NOT update — within the 5-minute throttle window
        await using var verifyDb = _dbFactory.CreateDbContext();
        var result = await verifyDb.WorkItems.FindAsync(id);
        result!.LastProgressAt.Should().BeCloseTo(recentTimestamp, TimeSpan.FromSeconds(1));
    }

    // ── GetWorkItemIssueMetadataAsync ─────────────────────────────────────

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_NullDbFactory_ReturnsNull()
    {
        var mockLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockLogger.Object);
        var runService = new OrchestratorRunService(mockLogger.Object);

        var facadeWithout = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry, runService,
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance));

        var result = await facadeWithout.GetWorkItemIssueMetadataAsync(
            new JobId(Guid.NewGuid().ToString()), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_InvalidGuid_ReturnsNull()
    {
        var result = await _facade.GetWorkItemIssueMetadataAsync("not-a-guid", CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_ItemNotFound_ReturnsNull()
    {
        var result = await _facade.GetWorkItemIssueMetadataAsync(
            Guid.NewGuid().ToString(), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_ValidItem_ReturnsMetadata()
    {
        var id = await SeedWorkItem(issueIdentifier: "org/repo#77", issueProviderConfigId: "ip-77");

        var result = await _facade.GetWorkItemIssueMetadataAsync(id.ToString(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.Value.IssueIdentifier.Should().Be("org/repo#77");
        result.Value.IssueProviderConfigId.Should().Be("ip-77");
    }

    // ── GetConsolidationRunTypeAsync ──────────────────────────────────────

    [Fact]
    public async Task GetConsolidationRunTypeAsync_ReadsTheTypeFromTheWorkItemPayload()
    {
        var id1 = await SeedWorkItem(payload: """{"consolidationRunType":"RefactoringDetection"}""");
        var result1 = await _facade.GetConsolidationRunTypeAsync(id1.ToString(), CancellationToken.None);
        result1.Should().Be(ConsolidationRunType.RefactoringDetection);

        var id2 = await SeedWorkItem(payload: """{"consolidationRunType":"BrainConsolidation"}""");
        var result2 = await _facade.GetConsolidationRunTypeAsync(id2.ToString(), CancellationToken.None);
        result2.Should().Be(ConsolidationRunType.BrainConsolidation);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"consolidationRunType":"Bogus"}""")]
    [InlineData("""{"consolidationRunType":1}""")]
    [InlineData("[]")]
    public async Task GetConsolidationRunTypeAsync_OtherOrMalformedPayloads_ReturnNull(string payload)
    {
        var id = await SeedWorkItem(payload: payload);
        var result = await _facade.GetConsolidationRunTypeAsync(id.ToString(), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetConsolidationRunTypeAsync_UnknownJob_ReturnsNull()
    {
        // Random GUID not seeded
        var result1 = await _facade.GetConsolidationRunTypeAsync(Guid.NewGuid().ToString(), CancellationToken.None);
        result1.Should().BeNull();

        // Not a valid GUID — facade short-circuits
        var result2 = await _facade.GetConsolidationRunTypeAsync("not-a-guid", CancellationToken.None);
        result2.Should().BeNull();
    }

    [Fact]
    public async Task GetConsolidationRunTypeAsync_UsesTheInMemoryRunFirst()
    {
        var runId = Guid.NewGuid();
        var run = new PipelineRun
        {
            RunId = runId.ToString(),
            IssueIdentifier = "org/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
        };
        _facade.AddRun(run);
        // No seeded work item — DB would return null

        var result = await _facade.GetConsolidationRunTypeAsync(runId.ToString(), CancellationToken.None);

        result.Should().Be(ConsolidationRunType.RefactoringDetection);
    }

    [Fact]
    public async Task GetConsolidationRunTypeAsync_InMemoryRunWithoutAType_ReadsTheWorkItem()
    {
        var runId = Guid.NewGuid();
        var run = new PipelineRun
        {
            RunId = runId.ToString(),
            IssueIdentifier = "org/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            ConsolidationType = null,
        };
        _facade.AddRun(run);

        // Seed a work item with the SAME ID as the run, so the facade finds it in the DB after
        // the in-memory run's null ConsolidationType causes it to fall through to the DB.
        await using (var db = _dbFactory.CreateDbContext())
        {
            db.WorkItems.Add(new WorkItemEntity
            {
                Id = runId,
                IssueIdentifier = "org/repo#1",
                IssueProviderConfigId = "ip-1",
                Status = WorkItemStatus.Pending,
                AgentSelector = "dotnet",
                TaskType = WorkItemTaskType.Implementation,
                CreatedAt = DateTimeOffset.UtcNow,
                TimeoutSeconds = 3600,
                Payload = """{"consolidationRunType":"RefactoringDetection"}"""
            });
            await db.SaveChangesAsync();
        }

        var result = await _facade.GetConsolidationRunTypeAsync(runId.ToString(), CancellationToken.None);

        result.Should().Be(ConsolidationRunType.RefactoringDetection);
    }

    [Fact]
    public async Task GetConsolidationRunTypeAsync_StoreFails_Throws()
    {
        // A failed read must not look like "no such work item" — it must propagate.
        var store = new Mock<IWorkItemTransitionStore>();
        store.Setup(s => s.GetWorkItemRunRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection refused"));
        var mockLogger = new Mock<Serilog.ILogger>();
        var facade = new AgentHubFacade(new AgentHubFacadeDependencies(
            new AgentRegistryService(mockLogger.Object), new OrchestratorRunService(mockLogger.Object),
            Mock.Of<IPipelineRunHistoryService>(), Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(), NullLogger<AgentHubFacadeDependencies>.Instance,
            TransitionStore: store.Object));

        var act = () => facade.GetConsolidationRunTypeAsync(Guid.NewGuid().ToString(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // ── Helper ────────────────────────────────────────────────────────────

    private sealed class InMemoryDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;
        public InMemoryDbContextFactory(DbContextOptions<PipelineDbContext> options) => _options = options;
        public PipelineDbContext CreateDbContext() => new(_options);
    }
}
