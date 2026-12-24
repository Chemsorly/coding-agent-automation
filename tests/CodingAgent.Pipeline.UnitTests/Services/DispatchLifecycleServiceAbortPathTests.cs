using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Moq;
using Serilog;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for the abort paths of
/// <see cref="DispatchLifecycleService.ExecuteDispatchLifecycleAsync"/>:
/// <list type="bullet">
/// <item><description>Kiro agent with an empty PVC pool returns before loading the WorkItem.</description></item>
/// <item><description>WorkItem not in expected status: releases PVC and creates no Job.</description></item>
/// <item><description>Project-secret loading throws: rethrows and releases PVC.</description></item>
/// <item><description>Concurrency conflict on the <c>K8sJobName</c> pre-write: releases PVC and creates no Job.</description></item>
/// <item><description>Other <c>DbUpdateException</c> on the pre-write: rethrows and releases PVC.</description></item>
/// <item><description>Concurrency conflict on the <c>Dispatched</c> write: swallows and skips success callback.</description></item>
/// <item><description>Request cancelled after the Job was created: still saves Dispatched and keeps the Job.</description></item>
/// <item><description>Request cancelled while the agent key Secret is created: deletes the Job and propagates the cancellation.</description></item>
/// <item><description>WorkItem changed while the Job is created: releases PVC, deletes the Job and keeps the other status.</description></item>
/// </list>
/// </summary>
public sealed class DispatchLifecycleServiceAbortPathTests
{
    private readonly DbContextOptions<PipelineDbContext> _options =
        new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase($"abort-path-test-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private readonly Mock<IKubernetesJobClient> _k8s = new();

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private DispatchLifecycleService CreateService(Serilog.ILogger? logger = null)
    {
        var transitionSvc = new WorkItemTransitionService(
            new FaultInjectingDbContextFactory(_options),
            Mock.Of<ILogger<WorkItemTransitionService>>());
        var opts = new DispatchServiceOptions
        {
            Namespace = "test-ns",
            OrchestratorUrl = "http://test",
            AgentApiKeySecretName = "agent-key",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "sa",
            KiroPvcPool = ["pvc-0"]
        };
        return new DispatchLifecycleService(_k8s.Object, transitionSvc, opts, logger);
    }

    private void SetupJobUid()
        => _k8s.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "job-uid" } });

    private async Task<WorkItemEntity> SeedWorkItemAsync(WorkItemStatus status, Guid? projectId = null)
    {
        var entity = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            IssueIdentifier = $"issue-{Guid.NewGuid():N}",
            IssueProviderConfigId = "prov-1",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "kiro,dotnet",
            Status = status,
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow,
            Payload = "{}",
            ProjectId = projectId
        };
        // TODO [WARNING]: Each seeding context is a fresh instance isolated from the 'db' passed to
        // BuildContext, so the overridden SaveChangesAsync call-counter here is independent.
        // If a future change shares one context instance for both seeding and the lifecycle run,
        // the counter may fire on the wrong call. Keep seeding on a separate context instance.
        await using var db = new FaultInjectingPipelineDbContext(_options);
        db.WorkItems.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private DispatchLifecycleContext BuildContext(
        PipelineDbContext db,
        WorkItemEntity entity,
        List<string> availablePvcs)
    {
        var projection = new PendingWorkItemProjection
        {
            Id = entity.Id,
            AgentSelector = entity.AgentSelector ?? "kiro,dotnet",
            CreatedAt = entity.CreatedAt,
            TimeoutSeconds = entity.TimeoutSeconds,
            TaskType = entity.TaskType
        };
        var template = new JobTemplate
        {
            Labels = "kiro,dotnet",
            Image = "test-image:latest",
            ProviderType = "kiro",
            MaxConcurrent = 5
        };
        return new DispatchLifecycleContext(
            db,
            projection,
            template,
            IsKiro: true,
            AvailablePvcs: availablePvcs,
            LogPrefix: "test ");
    }

    private async Task<WorkItemEntity> ReloadAsync(Guid id)
    {
        await using var db = new FaultInjectingPipelineDbContext(_options);
        return await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
    }

    private void VerifyNoJobCreated()
        => _k8s.Verify(
            k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

    // ── Test 1: empty PVC pool ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// When the kiro PVC pool is empty, the lifecycle returns before touching the database and
    /// before loading project secrets. The seeded project has malformed Settings JSON, so reaching
    /// the secret load would throw — the test fails if the PVC gate stops returning early.
    /// Pins: <c>if (isKiroAgent &amp;&amp; claimedPvc is null) return;</c>.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_KiroAgentAndEmptyPvcPool_ReturnsBeforeLoadingWorkItem()
    {
        // Arrange: a ProjectId that would make the secret load throw if it were reached.
        var projectId = await ProjectTestData.SeedProjectAsync(new FaultInjectingDbContextFactory(_options), "{ not valid json");
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending, projectId);
        var pvcs = new List<string>();

        await using var db = new FaultInjectingPipelineDbContext(_options);
        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: null,
            CancellationToken.None);

        // Act
        await act();

        // Assert
        VerifyNoJobCreated();
        pvcs.Should().BeEmpty("an empty pool stays empty — no PVC to return");
        var reloaded = await ReloadAsync(entity.Id);
        reloaded.K8sJobName.Should().BeNull();
        reloaded.Status.Should().Be(WorkItemStatus.Pending);
    }

    // ── Test 2: WorkItem not in expected status ──────────────────────────────────────────────────

    /// <summary>
    /// When the loaded WorkItem is not Pending (e.g. already Dispatched by another process), the
    /// lifecycle releases the claimed PVC and returns without loading project secrets or creating a
    /// Job. The malformed Settings JSON proves the load is never reached.
    /// Pins: the <c>workItem.Status != WorkItemStatus.Pending</c> guard and its
    /// <c>ReleaseClaimedPvc</c> call.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_WorkItemNotInExpectedStatus_ReleasesPvcAndCreatesNoJob()
    {
        // Arrange: seed a Dispatched item linked to a project whose secrets cannot be parsed.
        var projectId = await ProjectTestData.SeedProjectAsync(new FaultInjectingDbContextFactory(_options), "{ not valid json");
        var entity = await SeedWorkItemAsync(WorkItemStatus.Dispatched, projectId);
        var pvcs = new List<string> { "pvc-0" };

        await using var db = new FaultInjectingPipelineDbContext(_options);
        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: null,
            CancellationToken.None);

        // Act
        await act();

        // Assert
        VerifyNoJobCreated();
        pvcs.Should().Equal(new[] { "pvc-0" }, "the claimed PVC must be returned to the pool");
        var reloaded = await ReloadAsync(entity.Id);
        reloaded.K8sJobName.Should().BeNull();
    }

    // ── Test 3: project-secret loading throws ───────────────────────────────────────────────────

    /// <summary>
    /// When loading the WorkItem's project secrets throws (here: malformed Settings JSON),
    /// the exception propagates to the caller and the claimed PVC is returned to the available pool.
    /// Pins: <c>catch { ReleaseClaimedPvc(...); throw; }</c> around the WorkItem load and secret load.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_ProjectSecretsLoadThrows_RethrowsAndReleasesPvc()
    {
        // Arrange
        var projectId = await ProjectTestData.SeedProjectAsync(new FaultInjectingDbContextFactory(_options), "{ not valid json");
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending, projectId);
        var pvcs = new List<string> { "pvc-0" };

        await using var db = new FaultInjectingPipelineDbContext(_options);
        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: null,
            CancellationToken.None);

        // Act & Assert: JsonReaderException derives from JsonException — do not pin the exact type.
        await act.Should().ThrowAsync<JsonException>(
            "the project-secret load exception must propagate to the caller");
        VerifyNoJobCreated();
        pvcs.Should().Equal(new[] { "pvc-0" }, "the claimed PVC must be returned to the pool on exception");
        var reloaded = await ReloadAsync(entity.Id);
        reloaded.K8sJobName.Should().BeNull();
    }

    // ── Test 5: concurrency conflict on K8sJobName pre-write ────────────────────────────────────

    /// <summary>
    /// When <c>SaveChangesAsync</c> throws <see cref="DbUpdateConcurrencyException"/> on the
    /// <c>K8sJobName</c> pre-write, the lifecycle swallows the exception, releases the PVC and
    /// returns without creating a Job.
    /// Pins: <c>catch (DbUpdateConcurrencyException) { ReleaseClaimedPvc(...); return; }</c>
    /// (lines 156-160).
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_ConcurrencyConflictOnJobNamePreWrite_ReleasesPvcAndCreatesNoJob()
    {
        // Arrange
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending);
        var pvcs = new List<string> { "pvc-0" };

        await using var db = new FaultInjectingPipelineDbContext(_options)
        {
            SaveException = new DbUpdateConcurrencyException("simulated concurrency conflict"),
            FailOnSaveCall = 1
        };
        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: null,
            CancellationToken.None);

        // Act & Assert
        await act.Should().NotThrowAsync();
        VerifyNoJobCreated();
        pvcs.Should().Equal(new[] { "pvc-0" }, "the claimed PVC must be returned to the pool on concurrency conflict");
        var reloaded = await ReloadAsync(entity.Id);
        reloaded.K8sJobName.Should().BeNull();
    }

    // ── Test 6: other DbUpdateException on K8sJobName pre-write ─────────────────────────────────

    /// <summary>
    /// When <c>SaveChangesAsync</c> throws a non-concurrency <see cref="DbUpdateException"/> on the
    /// <c>K8sJobName</c> pre-write, the exception propagates and the PVC is returned to the pool.
    /// Pins: outer <c>catch { ReleaseClaimedPvc(...); throw; }</c> for the pre-write (lines 162-165).
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_OtherFailureOnJobNamePreWrite_RethrowsAndReleasesPvc()
    {
        // Arrange
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending);
        var pvcs = new List<string> { "pvc-0" };

        await using var db = new FaultInjectingPipelineDbContext(_options)
        {
            SaveException = new DbUpdateException("simulated database failure"),
            FailOnSaveCall = 1
        };
        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: null,
            CancellationToken.None);

        // Act & Assert
        await act.Should().ThrowExactlyAsync<DbUpdateException>()
            .WithMessage("simulated database failure");
        VerifyNoJobCreated();
        pvcs.Should().Equal(new[] { "pvc-0" }, "the claimed PVC must be returned to the pool on database failure");
    }

    // ── Test 7: concurrency conflict on Dispatched write ────────────────────────────────────────

    /// <summary>
    /// When <c>FinalizeDispatchAsync</c> catches a <see cref="DbUpdateConcurrencyException"/> on
    /// the <c>Dispatched</c> write, it swallows the exception and skips the success callback.
    /// The K8s Job was already created — the Job exists in K8s; ReconciliationService reconciles.
    /// Pins: <c>catch (DbUpdateConcurrencyException)</c> in <c>FinalizeDispatchAsync</c> (lines 265-269).
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_ConcurrencyConflictOnDispatchedWrite_SwallowsConflictAndSkipsSuccessCallback()
    {
        // Arrange
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending);
        var pvcs = new List<string> { "pvc-0" };
        var successCalls = 0;

        // call 1 = K8sJobName pre-write (must succeed); call 2 = Dispatched write (must fail)
        await using var db = new FaultInjectingPipelineDbContext(_options)
        {
            SaveException = new DbUpdateConcurrencyException("simulated concurrency conflict"),
            FailOnSaveCall = 2
        };

        _k8s.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        SetupJobUid();
        _k8s.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: _ => { successCalls++; return Task.CompletedTask; },
            CancellationToken.None);

        // Act & Assert: no exception escapes
        await act.Should().NotThrowAsync();

        // CreateJobAsync called once; DeleteJobAsync never called
        _k8s.Verify(
            k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the K8s Job must have been created before the concurrency conflict");
        _k8s.Verify(
            k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a concurrency conflict on the Dispatched write must not delete the Job");

        // Success callback was not invoked
        successCalls.Should().Be(0, "onDispatchSuccess must not be invoked when the Dispatched write fails");


        // The database row is still Pending with no ClaimedPvcName
        // (the concurrency conflict means our Dispatched write did not land)
        var reloaded = await ReloadAsync(entity.Id);
        reloaded.Status.Should().Be(WorkItemStatus.Pending,
            "the database row must still be Pending because the Dispatched write was lost");
        reloaded.ClaimedPvcName.Should().BeNull(
            "ClaimedPvcName must not be persisted when the Dispatched write failed");

        // K8sJobName was pre-written successfully (call 1 succeeded)
        reloaded.K8sJobName.Should().Be(
            DispatchLifecycleService.GenerateJobName(entity.Id),
            "K8sJobName must be set from the successful pre-write");

        // TODO [WARNING]: pvcs was ["pvc-0"] before the run; SelectPvcAsync removes it on claim
        // and FinalizeDispatchAsync does NOT return it on a Dispatched-write concurrency conflict
        // (the Job already exists in K8s at that point). An assertion
        // pvcs.Should().BeEmpty("PVC is consumed by the successful pre-write path and not returned")
        // would pin this intentional behaviour and guard against an accidental ReleaseClaimedPvc
        // being added to the FinalizeDispatchAsync catch block in the future.
    }

    // ── Test 8: request cancelled after the Job was created ─────────────────────────────────────

    /// <summary>
    /// When the request's token is cancelled after the K8s Job (and its agent key Secret) exist, the
    /// remaining dispatch steps must finish without the caller's token: the WorkItem must be saved as
    /// <c>Dispatched</c> and the Job kept. Otherwise the item stays Pending while its Job runs, and the
    /// agent's <c>Pending → Running</c> transition is rejected.
    /// Pins: <c>var afterJobCt = CancellationToken.None;</c> and the three post-Job calls that use it.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_CancelledAfterJobCreated_StillMarksDispatched()
    {
        // Arrange
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending);
        var pvcs = new List<string> { "pvc-0" };
        var successCalls = 0;

        await using var db = new FaultInjectingPipelineDbContext(_options);
        using var cts = new CancellationTokenSource();

        _k8s.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        SetupJobUid();
        // The WorkItem has no ProjectId, so the lifecycle loads no project secrets and this is the
        // agent key Secret — the last K8s call of CreateK8sJobAsync. The token is cancelled once the
        // Job and its key Secret exist, which is the moment of the widow failure. Cancelling without
        // throwing lets the caller's remaining steps observe the cancelled token.
        _k8s.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .Returns(Task.CompletedTask);

        using var service = CreateService();

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: _ => { successCalls++; return Task.CompletedTask; },
            cts.Token);

        // Act & Assert: the dispatch must finish even though the caller stopped waiting
        await act.Should().NotThrowAsync();

        // Positive control: the token must actually have been cancelled after the Job existed,
        // otherwise this test silently degrades to an ordinary happy-path dispatch and stops
        // guarding the fix.
        cts.IsCancellationRequested.Should().BeTrue(
            "the agent key Secret creation must have cancelled the caller's token after the Job was created");

        successCalls.Should().Be(1, "the dispatch must still complete and run the success callback");

        _k8s.Verify(
            k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the Job must be kept — it runs whether or not the caller still waits");

        var reloaded = await ReloadAsync(entity.Id);
        reloaded.Status.Should().Be(WorkItemStatus.Dispatched,
            "a cancelled request must not leave the WorkItem Pending behind a running Job");
        reloaded.DispatchedAt.Should().NotBeNull();
        reloaded.K8sJobName.Should().Be(
            DispatchLifecycleService.GenerateJobName(entity.Id),
            "K8sJobName must stay set from the pre-write");
    }

    // ── Test 9: request cancelled while the agent key Secret is created ─────────────────────────

    /// <summary>
    /// When the request is cancelled while the agent key Secret is created, the Job's pod could never
    /// authenticate: the Job is deleted once, not with the cancelled token, and the cancellation
    /// propagates. It is not reported or recorded as a failed dispatch.
    /// Pins: <c>catch when (ct.IsCancellationRequested)</c> in <c>CreateK8sJobAsync</c>.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_CancelledWhileCreatingKeySecret_DeletesJobOnceAndPropagates()
    {
        // Arrange
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending);
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();

        await using var db = new FaultInjectingPipelineDbContext(_options);
        using var cts = new CancellationTokenSource();

        SetupJobUid();
        _k8s.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            });

        using var service = CreateService(logger);

        Func<Task> act = () => service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, ["pvc-0"]),
            onDispatchSuccess: null,
            cts.Token);

        // Act & Assert
        await act.Should().ThrowAsync<OperationCanceledException>();

        _k8s.Verify(
            k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _k8s.Verify(
            k => k.DeleteJobAsync(DispatchLifecycleService.GenerateJobName(entity.Id), "test-ns", CancellationToken.None),
            Times.Once,
            "the rollback must not use the cancelled token");
        sink.Events.Should().NotContain(e => e.Level >= LogEventLevel.Error,
            "a cancelled request is not a Secret creation failure");
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Pending);
    }

    // ── Test 10: WorkItem changed while the Job is created ──────────────────────────────────────

    /// <summary>
    /// When another process changes the WorkItem while its Job is created, the claimed PVC goes back to
    /// the pool, the Job is deleted and the other process's status stays.
    /// Pins: the race branch of <c>HandleOrphanedJobIfRaceDetectedAsync</c>.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_StatusChangesWhileCreatingJob_ReleasesPvcAndDeletesJob()
    {
        // Arrange
        var entity = await SeedWorkItemAsync(WorkItemStatus.Pending);
        var pvcs = new List<string> { "pvc-0" };
        var successCalls = 0;

        await using var db = new FaultInjectingPipelineDbContext(_options);

        SetupJobUid();
        _k8s.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var other = new FaultInjectingPipelineDbContext(_options);
                (await other.WorkItems.SingleAsync(w => w.Id == entity.Id)).Status = WorkItemStatus.Cancelled;
                await other.SaveChangesAsync();
            });

        using var service = CreateService();

        // Act
        await service.ExecuteDispatchLifecycleAsync(
            BuildContext(db, entity, pvcs),
            onDispatchSuccess: _ => { successCalls++; return Task.CompletedTask; },
            CancellationToken.None);

        // Assert
        pvcs.Should().Equal(new[] { "pvc-0" }, "the claimed PVC must be returned to the pool");
        _k8s.Verify(
            k => k.DeleteJobAsync(DispatchLifecycleService.GenerateJobName(entity.Id), "test-ns", It.IsAny<CancellationToken>()),
            Times.Once,
            "the orphaned Job must be deleted");
        successCalls.Should().Be(0);
        var reloaded = await ReloadAsync(entity.Id);
        reloaded.Status.Should().Be(WorkItemStatus.Cancelled, "the other process's status must not be overwritten");
        reloaded.ClaimedPvcName.Should().BeNull();
    }

    // ── Test infrastructure ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// InMemory <see cref="PipelineDbContext"/> that can fail one <c>SaveChangesAsync</c> call.
    /// The same context type is used for seeding, running and re-reading so all three operations
    /// see the same InMemory tables.
    /// </summary>
    private sealed class FaultInjectingPipelineDbContext : PipelineDbContext
    {
        private int _saveCalls;

        public FaultInjectingPipelineDbContext(DbContextOptions<PipelineDbContext> opts) : base(opts) { }

        /// <summary>Exception returned by call number <see cref="FailOnSaveCall"/>; null never fails.</summary>
        public Exception? SaveException { get; init; }

        /// <summary>1-based number of the <c>SaveChangesAsync</c> call that fails.</summary>
        public int FailOnSaveCall { get; init; } = 1;

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            // TODO [WARNING]: _saveCalls is a plain int incremented with ++. EF Core executes saves
            // sequentially within a single DbContext instance so there is no concurrent-increment risk
            // in current tests. If a future test shares one context instance across concurrent saves
            // (e.g. via Task.WhenAll), replace with Interlocked.Increment(ref _saveCalls) to avoid
            // delivering the fault to the wrong call.
            _saveCalls++;
            return SaveException is not null && _saveCalls == FailOnSaveCall
                ? Task.FromException<int>(SaveException)
                : base.SaveChangesAsync(cancellationToken);
        }

        protected override void OnModelCreating(ModelBuilder mb)
        {
            base.OnModelCreating(mb);
            // Disable concurrency tokens and filtered indexes — not supported by the in-memory provider.
            foreach (var et in mb.Model.GetEntityTypes())
            {
                var rv = et.FindProperty("RowVersion");
                if (rv != null)
                {
                    rv.IsConcurrencyToken = false;
                    rv.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }
            foreach (var et in mb.Model.GetEntityTypes())
                foreach (var idx in et.GetIndexes().Where(i => i.GetFilter() != null).ToList())
                    et.RemoveIndex(idx);
        }
    }

    private sealed class FaultInjectingDbContextFactory(DbContextOptions<PipelineDbContext> opts)
        : IDbContextFactory<PipelineDbContext>
    {
        public PipelineDbContext CreateDbContext() => new FaultInjectingPipelineDbContext(opts);

        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult<PipelineDbContext>(new FaultInjectingPipelineDbContext(opts));
    }
}
