using System.Net;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using k8s.Autorest;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Moq;
using Serilog;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="DispatchLifecycleService.CreateJobSecretAsync"/> and
/// <see cref="DispatchLifecycleService.GetJobUidAsync"/> via
/// <see cref="DispatchLifecycleService.ExecuteDispatchLifecycleAsync"/>, and for the
/// project-secret loading the lifecycle performs when the WorkItem has a ProjectId.
///
/// <para>
/// Issue #2666: <c>GetJobUidAsync</c> silently returned <see langword="null"/> on any exception,
/// and <c>CreateJobSecretAsync</c> used <c>?? ""</c>, producing an invalid Kubernetes
/// <see cref="V1OwnerReference"/> with an empty UID. Kubernetes ignores such references,
/// causing the Secret to leak permanently when the Job is deleted.
/// </para>
///
/// <para>
/// Fix: <c>GetJobUidAsync</c> now retries up to 3 times with bounded backoff and logs a warning
/// on exhaustion. <c>CreateJobSecretAsync</c> omits <c>OwnerReferences</c> entirely when the UID
/// is unavailable, rather than writing an empty string.
/// </para>
/// </summary>
public sealed class DispatchLifecycleServiceSecretTests : IDisposable
{
    private readonly string _dbName = $"secret-test-{Guid.NewGuid():N}";
    private readonly IDbContextFactory<PipelineDbContext> _dbFactory;

    // Project secrets seeded into Projects.Settings and read by LoadProjectSecretsAsync.
    private static readonly Dictionary<string, string> TestSecrets = new()
    {
        ["API_KEY"] = "test-api-key",
        ["DB_PASS"] = "test-db-pass"
    };

    public DispatchLifecycleServiceSecretTests()
    {
        // Zero out retry delays for all tests in this class to prevent real wall-clock waits.
        // Mirrors the pattern established by ResiliencePipelineFactory.TestRetryDelayOverride.
        DispatchLifecycleService.TestRetryDelayOverride = TimeSpan.Zero;

        var opts = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(_dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _dbFactory = new TestDbContextFactory(opts);
    }

    public void Dispose()
    {
        // Reset the override so other test classes are not affected.
        DispatchLifecycleService.TestRetryDelayOverride = null;
        GC.SuppressFinalize(this);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private DispatchLifecycleService CreateService(IKubernetesJobClient k8sClient, Serilog.ILogger? logger = null)
    {
        var transitionSvc = new WorkItemTransitionService(
            _dbFactory,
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
        return new DispatchLifecycleService(k8sClient, transitionSvc, opts, logger);
    }

    /// <summary>
    /// Seeds a <see cref="WorkItemEntity"/> with <c>Status = Pending</c>. The ProjectId is part of
    /// the initial insert because the lifecycle reloads the WorkItem on a new context; a value set
    /// on the returned entity afterwards would not be persisted.
    /// </summary>
    private async Task<WorkItemEntity> SeedPendingWorkItemAsync(Guid? projectId = null)
    {
        var entity = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            IssueIdentifier = $"issue-{Guid.NewGuid():N}",
            IssueProviderConfigId = "prov-1",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "kiro,dotnet",
            Status = WorkItemStatus.Pending,
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow,
            Payload = "{}",
            ProjectId = projectId
        };
        await using var db = await _dbFactory.CreateDbContextAsync();
        db.WorkItems.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static JobTemplate BuildTemplate() =>
        new JobTemplate
        {
            Labels = "kiro,dotnet",
            Image = "test-image:latest",
            ProviderType = "kiro",
            MaxConcurrent = 5
        };

    private static PendingWorkItemProjection BuildProjection(WorkItemEntity entity) =>
        new PendingWorkItemProjection
        {
            Id = entity.Id,
            AgentSelector = entity.AgentSelector ?? "kiro,dotnet",
            CreatedAt = entity.CreatedAt,
            TimeoutSeconds = entity.TimeoutSeconds,
            TaskType = entity.TaskType
        };

    /// <summary>
    /// Runs the dispatch lifecycle for <paramref name="entity"/>. The project secrets (when any)
    /// are loaded by the lifecycle from the Projects table — callers seed them with
    /// <see cref="ProjectTestData.SeedProjectWithSecretsAsync"/> and pass the project id to
    /// <see cref="SeedPendingWorkItemAsync"/>.
    /// </summary>
    private async Task RunDispatchAsync(
        WorkItemEntity entity, IKubernetesJobClient k8sClient, Serilog.ILogger? logger = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var service = CreateService(k8sClient, logger);
        using var _ = service; // ensure Dispose is called

        var ctx = new DispatchLifecycleContext(
            db,
            BuildProjection(entity),
            BuildTemplate(),
            IsKiro: true,
            AvailablePvcs: ["pvc-0"],
            LogPrefix: "test ");

        await service.ExecuteDispatchLifecycleAsync(
            ctx,
            onDispatchSuccess: null,
            CancellationToken.None);
    }

    private async Task<WorkItemEntity> ReloadAsync(Guid id)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
    }

    /// <summary>
    /// Builds a strict <see cref="IKubernetesJobClient"/> mock whose Job/secret calls all succeed on
    /// the first attempt, capturing every created <see cref="V1Secret"/> into
    /// <paramref name="createdSecrets"/> so tests can assert on the secret contents.
    /// </summary>
    private static Mock<IKubernetesJobClient> BuildSucceedingK8sMock(List<V1Secret> createdSecrets)
    {
        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock
            .Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock
            .Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "job-uid" } });
        k8sMock
            .Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => createdSecrets.Add(s))
            .Returns(Task.CompletedTask);
        return k8sMock;
    }

    private static V1Secret GetProjectSecret(List<V1Secret> createdSecrets)
    {
        createdSecrets.Should().ContainSingle(
            s => s.Metadata.Name.StartsWith("caa-secrets-", StringComparison.Ordinal),
            "exactly one project-secrets Secret must be created");
        return createdSecrets.Single(s => s.Metadata.Name.StartsWith("caa-secrets-", StringComparison.Ordinal));
    }

    // ── The review of a brain (spec 062 DD8) ────────────────────────────────────────────────────

    /// <summary>
    /// The Job of a review, from its queueing on: the first template that uses the brain is in a project with secrets. They
    /// reach the pod only when that project owns the brain, because every project admin can select a global one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheJobOfABrainReview_MountsProjectSecrets_OnlyWhenTheProjectOwnsTheBrain(bool isTheProjectsBrain)
    {
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var template = new PipelineJobTemplate { Id = "t1", Name = "Api", RepoProviderId = "repo", IssueProviderId = "issues", BrainProviderId = "brain" };
        var projects = new Mock<CodingAgent.Pipeline.Interfaces.IProjectStore>();
        projects.Setup(p => p.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PipelineProject { Id = projectId.ToString(), Name = "Shop", TemplateIds = ["t1"] }]);
        projects.Setup(p => p.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([template]);
        var connections = new Mock<CodingAgent.Pipeline.Interfaces.IProviderConfigStore>();
        connections.Setup(c => c.GetProviderConfigByIdAsync("brain", ProviderKind.Repository, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderConfig
        {
            Id = "brain", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "Brain",
            OwnerProjectId = isTheProjectsBrain ? projectId.ToString() : null
        });
        WorkItemEntity? queued = null;
        var distributor = new Mock<CodingAgent.Pipeline.Interfaces.IWorkDistributor>();
        distributor.Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .Callback((JobDistributionRequest request, CancellationToken _) =>
                queued = CodingAgent.Api.Dispatch.WorkItemEntityBuilder.BuildWorkItemEntity(request, Guid.NewGuid()))
            .ReturnsAsync(new DistributionResult(true, "queued", null, Queued: true));
        await new CodingAgent.Pipeline.Services.ConsolidationService(new ConsolidationServiceDependencies(
                Serilog.Core.Logger.None, new PipelineConfiguration(), projects.Object, distributor.Object, ProviderConfigStore: connections.Object))
            .TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId("t1"), CancellationToken.None);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            queued!.AgentSelector = "kiro,dotnet";
            db.WorkItems.Add(queued);
            await db.SaveChangesAsync();
        }
        var secrets = new List<V1Secret>();
        V1Job? job = null;
        var k8s = BuildSucceedingK8sMock(secrets);
        k8s.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((V1Job created, string _, CancellationToken _) => job = created).Returns(Task.CompletedTask);

        await RunDispatchAsync(queued, k8s.Object);

        job!.Spec.Template.Spec.Volumes.Any(v => v.Name == "project-secrets").Should().Be(isTheProjectsBrain);
        secrets.Any(s => s.Metadata.Name.StartsWith("caa-secrets-", StringComparison.Ordinal)).Should().Be(isTheProjectsBrain);
    }

    // ── Test 1: retry succeeds on second attempt ────────────────────────────────────────────────

    /// <summary>
    /// When <c>ReadJobAsync</c> throws on the first attempt but succeeds on the second,
    /// <c>GetJobUidAsync</c> retries and the secret is created with the correct <c>OwnerReference.Uid</c>.
    /// </summary>
    [Fact]
    public async Task GetJobUidAsync_RetriesOnException_AndReturnsUidOnSecondAttempt()
    {
        // Arrange
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock
            .Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var callCount = 0;
        k8sMock
            .Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                if (callCount == 1)
                    throw new HttpOperationException("not yet available")
                    {
                        Response = new HttpResponseMessageWrapper(
                            new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound), "")
                    };
                return Task.FromResult(new V1Job
                {
                    Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "retry-uid-value" }
                });
            });

        var createdSecrets = new List<V1Secret>();
        k8sMock
            .Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => createdSecrets.Add(s))
            .Returns(Task.CompletedTask);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: ReadJobAsync called exactly twice (one failure, one success)
        k8sMock.Verify(
            k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2),
            "ReadJobAsync must be called twice: once throwing, once returning the UID");

        // Assert: secret created with the correct OwnerReference UID
        var capturedSecret = GetProjectSecret(createdSecrets);
        capturedSecret.Metadata.OwnerReferences.Should().HaveCount(1,
            "exactly one OwnerReference must be set when the UID is successfully obtained");
        capturedSecret.Metadata.OwnerReferences![0].Uid.Should().Be("retry-uid-value",
            "the UID from the successful retry attempt must be used");
    }

    // ── Test 2: retry exhaustion → no OwnerReference, no empty UID ─────────────────────────────

    /// <summary>
    /// Primary AC test (issue #2666): when <c>ReadJobAsync</c> throws on all 3 attempts,
    /// the secret is created <em>without</em> an <c>OwnerReference</c> — never with an empty UID.
    /// </summary>
    [Fact]
    public async Task GetJobUidAsync_ExhaustsRetries_SecretCreatedWithoutOwnerReference_NeverWithEmptyUid()
    {
        // Arrange
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock
            .Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        k8sMock
            .Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpOperationException("Job not found")
            {
                Response = new HttpResponseMessageWrapper(
                    new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound), "")
            });

        var createdSecrets = new List<V1Secret>();
        k8sMock
            .Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => createdSecrets.Add(s))
            .Returns(Task.CompletedTask);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: all 3 attempts were made
        // TODO [WARNING]: Times.Exactly(3) is a hard-coded constant not tied to the retry
        // configuration. If the retryDelays array in GetJobUidAsync grows (e.g. 3 delays → 4
        // attempts), this test will fail with a confusing mismatch rather than an obvious
        // config-mismatch error. Consider extracting the expected attempt count to a named
        // constant or computing it from a shared source. See: TestQualityReviewer [WARNING].
        k8sMock.Verify(
            k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3),
            "ReadJobAsync must be called 3 times — one initial attempt plus two retries");

        // Assert: the project-secrets Secret was still created (degraded mode — job can run without
        // OwnerReference). The Job's agent key Secret is created too, from the same UID read.
        k8sMock.Verify(
            k => k.CreateSecretAsync(
                It.Is<V1Secret>(s => s.Metadata.Name.StartsWith("caa-secrets-")), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "CreateSecretAsync must still be called even when UID is unavailable");

        var capturedSecret = GetProjectSecret(createdSecrets);

        // The core fix: OwnerReferences must be null (or empty), never containing an empty UID.
        var ownerRefs = capturedSecret.Metadata.OwnerReferences;
        var hasEmptyUid = ownerRefs?.Any(r => string.IsNullOrEmpty(r.Uid)) ?? false;
        hasEmptyUid.Should().BeFalse("OwnerReference.Uid must never be set to an empty string");

        var isEmpty = ownerRefs is null || ownerRefs.Count == 0;
        isEmpty.Should().BeTrue(
            "when the UID is unavailable, OwnerReferences must be null/empty (not contain an invalid entry)");
    }

    // ── Test 3: successful ReadJobAsync returns null Uid → no OwnerReference ────────────────────

    /// <summary>
    /// When <c>ReadJobAsync</c> succeeds but returns a job without a <c>Metadata.Uid</c>
    /// (e.g. a malformed response or the E2E fake), the secret is created without an
    /// <c>OwnerReference</c>. No retry occurs — a successful response is not retried.
    /// </summary>
    [Fact]
    public async Task GetJobUidAsync_ReturnsNullUid_SecretCreatedWithoutOwnerReference_ReadJobCalledOnce()
    {
        // Arrange
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock
            .Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // ReadJobAsync succeeds but returns a job with no Uid set (Metadata.Uid is null).
        k8sMock
            .Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = "caa-test" } });

        var createdSecrets = new List<V1Secret>();
        k8sMock
            .Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => createdSecrets.Add(s))
            .Returns(Task.CompletedTask);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: ReadJobAsync called exactly once — null response is not retried
        k8sMock.Verify(
            k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "a null-UID success response must not trigger a retry");

        // Assert: secret created without OwnerReference
        var capturedSecret = GetProjectSecret(createdSecrets);
        var ownerRefs = capturedSecret.Metadata.OwnerReferences;
        var hasEmptyUid = ownerRefs?.Any(r => string.IsNullOrEmpty(r.Uid)) ?? false;
        hasEmptyUid.Should().BeFalse("OwnerReference.Uid must never be set to an empty string");
        (ownerRefs is null || ownerRefs.Count == 0).Should().BeTrue(
            "a null Metadata.Uid must result in no OwnerReference");
    }

    // ── Test 4: happy path — valid UID → OwnerReference set, ReadJobAsync called once ──────────

    /// <summary>
    /// Happy path: <c>ReadJobAsync</c> returns a valid <c>Uid</c> on the first attempt.
    /// The secret is created with the correct <c>OwnerReference</c>, and <c>ReadJobAsync</c>
    /// is called exactly once (no spurious retries).
    /// </summary>
    [Fact]
    public async Task GetJobUidAsync_ReturnsValidUid_SecretCreatedWithCorrectOwnerReference_ReadJobCalledOnce()
    {
        // Arrange
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);
        const string expectedUid = "a1b2c3d4-e5f6-7890-abcd-ef1234567890";

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock
            .Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        k8sMock
            .Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job
            {
                Metadata = new V1ObjectMeta { Name = "caa-test", Uid = expectedUid }
            });

        var createdSecrets = new List<V1Secret>();
        k8sMock
            .Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => createdSecrets.Add(s))
            .Returns(Task.CompletedTask);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: ReadJobAsync called exactly once — no spurious retries on clean success
        k8sMock.Verify(
            k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "ReadJobAsync must be called exactly once when it succeeds on the first attempt");

        // Assert: secret created with correct OwnerReference
        var capturedSecret = GetProjectSecret(createdSecrets);
        capturedSecret.Metadata.OwnerReferences.Should().HaveCount(1,
            "exactly one OwnerReference must be present when the UID is available");
        var ownerRef = capturedSecret.Metadata.OwnerReferences![0];
        ownerRef.Uid.Should().Be(expectedUid, "the UID from ReadJobAsync must be set on the OwnerReference");
        ownerRef.Kind.Should().Be("Job");
        ownerRef.ApiVersion.Should().Be("batch/v1");
    }

    // ── Test 5: WorkItem with ProjectId that has secrets ────────────────────────────────────────

    /// <summary>
    /// The lifecycle loads the WorkItem's project secrets from the Projects table and passes exactly
    /// those secrets to the project-secrets <see cref="V1Secret"/>. Pins the inline
    /// <c>LoadProjectSecretsAsync(db, workItem.ProjectId.Value.ToString(), ct)</c> call that replaced
    /// the former caller-supplied preparation delegate.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_WorkItemWithProjectSecrets_CreatesProjectSecretWithExactSecrets()
    {
        // Arrange: a project row with a Secrets object in its Settings JSON.
        var expectedSecrets = new Dictionary<string, string>
        {
            ["MY_KEY"] = "my_value",
            ["DB_PASS"] = "s3cr3t"
        };
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, expectedSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);

        var createdSecrets = new List<V1Secret>();
        var k8sMock = BuildSucceedingK8sMock(createdSecrets);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: exactly the project's secrets land on the project-secrets Secret.
        var projectSecret = GetProjectSecret(createdSecrets);
        projectSecret.Metadata.Name.Should().Be(
            $"caa-secrets-{entity.Id.ToString("N")[..8]}",
            "the project-secrets Secret must be scoped to the WorkItem");
        projectSecret.StringData.Should().NotBeNull();
        projectSecret.StringData.Should().HaveCount(expectedSecrets.Count,
            "no extra or missing keys may be written to the project-secrets Secret");
        foreach (var (key, value) in expectedSecrets)
            projectSecret.StringData[key].Should().Be(value, $"the project's {key} value must be passed through verbatim");

        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    // ── Test 6: null ProjectId → no project-secrets Secret ──────────────────────────────────────

    /// <summary>
    /// When the WorkItem has no ProjectId, the lifecycle never loads project secrets and creates no
    /// project-secrets Secret. A project with secrets exists in the database as a positive control:
    /// the loader must not fall back to any project when the WorkItem is not linked to one.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_WorkItemWithNullProjectId_CreatesNoProjectSecret()
    {
        // Arrange: a project with secrets exists, but the WorkItem is not linked to it.
        await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId: null);

        var createdSecrets = new List<V1Secret>();
        var k8sMock = BuildSucceedingK8sMock(createdSecrets);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: only the Job's agent key Secret was created, and no project-secret value leaked in.
        createdSecrets.Should().ContainSingle()
            .Which.Metadata.Name.Should().StartWith("caa-key-", "the only Secret must be the Job's agent key");
        createdSecrets
            .SelectMany(s => s.StringData.Values)
            .Should().NotContain(TestSecrets["API_KEY"],
                "a WorkItem without a ProjectId must not receive any project's secrets");

        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    // ── Test 7: ProjectId with no project row → no project-secrets Secret ───────────────────────

    /// <summary>
    /// When the WorkItem's ProjectId points at a project that does not exist, the load returns null
    /// (the <c>FirstOrDefaultAsync</c> → <c>settingsJson is null</c> exit path) and no
    /// project-secrets Secret is created. Dispatch still succeeds.
    /// </summary>
    [Fact]
    public async Task ExecuteDispatchLifecycleAsync_WorkItemWithProjectIdAndNoProjectRow_CreatesNoProjectSecret()
    {
        // Arrange: ProjectId points at a GUID with no Projects row.
        var entity = await SeedPendingWorkItemAsync(Guid.NewGuid());

        var createdSecrets = new List<V1Secret>();
        var k8sMock = BuildSucceedingK8sMock(createdSecrets);

        // Act
        await RunDispatchAsync(entity, k8sMock.Object);

        // Assert: a missing project row is not a failure — only the agent key Secret is created.
        createdSecrets.Should().ContainSingle()
            .Which.Metadata.Name.Should().StartWith("caa-key-", "a missing project row must not create a project-secrets Secret");

        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    // ── Test 8: the project-secrets Secret cannot be created ────────────────────────────────────

    /// <summary>
    /// A project-secrets Secret that cannot be created does not stop the dispatch. One that already
    /// exists (409) is expected and logs no warning; any other answer logs one.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Conflict, 0)]
    [InlineData(HttpStatusCode.InternalServerError, 1)]
    public async Task ExecuteDispatchLifecycleAsync_ProjectSecretCreationFails_StillDispatchesAndWarnsUnlessItExists(
        HttpStatusCode response, int expectedWarnings)
    {
        // Arrange: the agent key Secret succeeds, only the project-secrets Secret fails.
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, TestSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);

        var k8sMock = BuildSucceedingK8sMock([]);
        k8sMock
            .Setup(k => k.CreateSecretAsync(
                It.Is<V1Secret>(s => s.Metadata.Name.StartsWith("caa-secrets-", StringComparison.Ordinal)),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpOperationException("create failed")
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(response), "")
            });

        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();

        // Act
        await RunDispatchAsync(entity, k8sMock.Object, logger);

        // Assert
        k8sMock.Verify(
            k => k.CreateSecretAsync(
                It.Is<V1Secret>(s => s.Metadata.Name.StartsWith("caa-secrets-", StringComparison.Ordinal)),
                It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        k8sMock.Verify(
            k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Dispatched);

        var warnings = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).ToList();
        warnings.Should().HaveCount(expectedWarnings);
        warnings.Count(e => e.MessageTemplate.Text.Contains(
                "failed to create project-secrets K8s Secret", StringComparison.Ordinal))
            .Should().Be(expectedWarnings);
    }

    // ── Test infrastructure ──────────────────────────────────────────────────────────────────────

    private sealed class TestDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _opts;

        public TestDbContextFactory(DbContextOptions<PipelineDbContext> opts) => _opts = opts;

        public PipelineDbContext CreateDbContext() => new TestPipelineDbContext(_opts);

        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult<PipelineDbContext>(new TestPipelineDbContext(_opts));
    }

    private sealed class TestPipelineDbContext : PipelineDbContext
    {
        public TestPipelineDbContext(DbContextOptions<PipelineDbContext> opts) : base(opts) { }

        protected override void OnModelCreating(ModelBuilder mb)
        {
            base.OnModelCreating(mb);
            // Disable concurrency tokens and filtered indexes — not supported by in-memory provider.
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
}
