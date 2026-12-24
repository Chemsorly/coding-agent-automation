using System.Net;
using System.Security.Cryptography;
using System.Text;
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
/// Tests for the per-job API key (issue #3034, Spec 043 Req 8a).
///
/// Verifies that:
/// 1. <see cref="AgentKeyDerivation.DeriveAgentKey"/> produces the value <c>AgentApiKeyAuthHandler</c>
///    accepts (known-answer test).
/// 2. The per-job K8s Secret <c>caa-key-{jobName}</c> is created with the derived key under the
///    <c>agent-api-key</c> data key, owned by the Job.
/// 3. Without a master key the dispatch fails and no Job is created — there is no fallback that
///    would mount the master key into the pod.
/// 4. When the key Secret of a Job this dispatch created cannot be created, the Job is deleted and the
///    WorkItem fails.
/// 5. A key Secret left over from an earlier Job with the same name is replaced.
/// 6. A Job that already exists (409) is reused only when it carries the WorkItem's label. The WorkItem
///    then records the volume that Job mounts, and no failure deletes it. A Job of another WorkItem, or
///    of none, fails the WorkItem; a Job that cannot be read leaves it Pending. Any other answer than 409
///    fails the WorkItem and releases its volume.
/// </summary>
public sealed class DispatchLifecycleServicePerJobKeyTests : IDisposable
{
    private readonly string _dbName = $"per-job-key-test-{Guid.NewGuid():N}";
    private readonly IDbContextFactory<PipelineDbContext> _dbFactory;

    public DispatchLifecycleServicePerJobKeyTests()
    {
        DispatchLifecycleService.TestRetryDelayOverride = TimeSpan.Zero;

        var opts = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(_dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _dbFactory = new TestDbContextFactory(opts);
    }

    public void Dispose()
    {
        DispatchLifecycleService.TestRetryDelayOverride = null;
        GC.SuppressFinalize(this);
    }

    // ── DeriveAgentKey ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// DeriveAgentKey is shared by the key Secret (issuer) and AgentApiKeyAuthHandler (verifier).
    /// This test encodes the cross-component invariant that
    /// token issued by dispatch == token accepted by auth handler.
    ///
    /// The assertion uses a pre-computed known-answer value (KAT) to guard against silent
    /// algorithm substitution (e.g. SHA1 instead of SHA256, base64 instead of hex, UTF-16
    /// instead of UTF-8, or case normalisation changing). A tautological self-consistency
    /// check using the same inline algorithm would pass even if the algorithm changed.
    /// KAT computed offline: HMAC-SHA256(key="test-master-key", data="caa-aabbccdd")
    /// → 5a7c1feeee81604f96233c9805c785659b894769b27a19e59fcfb8bcd906f743
    /// </summary>
    [Fact]
    public void DeriveAgentKey_ProducesExpectedHmacSha256()
    {
        const string masterKey = "test-master-key";
        const string jobName = "caa-aabbccdd";

        // Known-answer test (KAT): pre-computed offline to catch algorithm or encoding changes.
        // HMAC-SHA256(UTF8("test-master-key"), UTF8("caa-aabbccdd")) = the value below.
        // If this assertion fails, the algorithm, encoding, or case normalisation changed —
        // which would break compatibility with AgentApiKeyAuthHandler server-side validation.
        const string knownAnswer = "5a7c1feeee81604f96233c9805c785659b894769b27a19e59fcfb8bcd906f743";

        var result = AgentKeyDerivation.DeriveAgentKey(masterKey, jobName);

        result.Should().Be(knownAnswer,
            "DeriveAgentKey must produce the exact pre-computed HMAC-SHA256 hex value; " +
            "a mismatch indicates an algorithm, encoding, or case-normalisation change " +
            "that would break AgentApiKeyAuthHandler server-side validation");
    }

    [Fact]
    public void DeriveAgentKey_DifferentJobs_ProduceDifferentKeys()
    {
        const string masterKey = "test-master-key";
        var key1 = AgentKeyDerivation.DeriveAgentKey(masterKey, "caa-aabbccdd");
        var key2 = AgentKeyDerivation.DeriveAgentKey(masterKey, "caa-eeffgghh");
        key1.Should().NotBe(key2);
    }

    [Fact]
    public void DeriveAgentKey_Deterministic_SameInputSameOutput()
    {
        var key1 = AgentKeyDerivation.DeriveAgentKey("master", "caa-aabbccdd");
        var key2 = AgentKeyDerivation.DeriveAgentKey("master", "caa-aabbccdd");
        key1.Should().Be(key2);
    }

    // ── Job creation answers ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Only 409 means the Job exists. Any other answer fails the WorkItem and releases the volume.
    /// </summary>
    [Fact]
    public async Task WhenCreatingTheJobAnswers500_TheWorkItemFailsAndItsVolumeIsReleased()
    {
        var (k8sMock, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.InternalServerError);

        stored.Status.Should().Be(WorkItemStatus.Failed);
        stored.FailureReason.Should().Be(FailureReason.InfrastructureFailure);
        stored.ErrorMessage.Should().StartWith("K8s Job creation failed: ");
        stored.ClaimedPvcName.Should().BeNull();
        availablePvcs.Should().Equal(new[] { "pvc-1", "pvc-0" }, "the claimed volume must go back to the pool");
        k8sMock.Verify(
            k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyNoJobDeleted(k8sMock);
    }

    // ── A Job that already exists (409) ─────────────────────────────────────────────────────────

    /// <summary>
    /// A repeated dispatch gets 409 Conflict for the Job of the earlier attempt. The WorkItem is dispatched with the
    /// volume that Job mounts, and a volume this attempt selected in its place goes back to the pool.
    /// </summary>
    [Theory]
    [InlineData("pvc-1", new[] { "pvc-1", "pvc-0" })] // the Job mounts another volume than the selected one
    [InlineData("pvc-0", new[] { "pvc-1" })]          // it mounts the selected one
    [InlineData(null, new[] { "pvc-1", "pvc-0" })]    // it mounts none
    public async Task WhenTheJobAlreadyExists_TheWorkItemIsDispatchedWithTheVolumeThatJobMounts(
        string? mountedPvc, string[] expectedPool)
    {
        var (k8sMock, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.Conflict, mountedPvc);

        var expectedJobName = DispatchLifecycleService.GenerateJobName(stored.Id);
        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.ClaimedPvcName.Should().Be(mountedPvc);
        availablePvcs.Should().Equal(expectedPool);
        k8sMock.Verify(
            k => k.CreateSecretAsync(
                It.Is<V1Secret>(s => s.Metadata.Name == $"caa-key-{expectedJobName}"
                    && s.Metadata.OwnerReferences.Single().Uid == "existing-uid"),
                It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        k8sMock.Verify(k => k.ReadJobAsync(expectedJobName, "test-ns", It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoJobDeleted(k8sMock);
    }

    /// <summary>
    /// The route can change between two attempts. A retry on a job template that takes no volume still records the
    /// volume that the Job of the earlier attempt mounts.
    /// </summary>
    [Fact]
    public async Task WhenARetryWithoutAVolumeFindsAJobWithOne_TheWorkItemRecordsIt()
    {
        var (_, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.Conflict, isKiro: false);

        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.ClaimedPvcName.Should().Be("pvc-1");
        availablePvcs.Should().Equal("pvc-0", "pvc-1");
    }

    /// <summary>
    /// A retry did not create the Job it finds, so a key Secret it cannot create does not delete that Job. The
    /// WorkItem stays Pending for the next attempt, and the selected volume goes back to the pool.
    /// </summary>
    [Theory]
    [InlineData("pvc-1", false)]
    [InlineData("pvc-1", true)]
    [InlineData("pvc-0", false)] // the selected volume is the mounted one, so only this failure returns it
    public async Task WhenTheKeySecretOfAnExistingJobCannotBeCreated_TheJobIsKeptAndTheWorkItemStaysPending(
        string mountedPvc, bool clientTimeout)
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict, mountedPvc);
        Exception failure = clientTimeout
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")
            : ApiError(HttpStatusCode.Forbidden);
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master", logger);

        await RunDispatchAsync(entity, service, availablePvcs);

        VerifyKeySecretCreations(k8sMock, Times.Once());
        VerifyNoJobDeleted(k8sMock);
        await AssertStillPendingAsync(entity.Id);
        availablePvcs.Should().Equal("pvc-1", "pvc-0");
        var error = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Should().ContainSingle().Which;
        error.MessageTemplate.Text.Should().Contain("keeping the Job");
        error.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task WhenTheRequestIsCancelledWhileCreatingTheKeySecretOfAnExistingJob_TheJobIsKept()
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        using var cts = new CancellationTokenSource();
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        var act = () => RunDispatchAsync(entity, service, availablePvcs, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyKeySecretCreations(k8sMock, Times.Once());
        VerifyNoJobDeleted(k8sMock);
        await AssertStillPendingAsync(entity.Id);
    }

    /// <summary>
    /// A Job name that is taken by the Job of another WorkItem, or by a Job without a WorkItem label, cannot be used:
    /// the WorkItem fails, and the Job is neither deleted nor given a key Secret.
    /// </summary>
    [Theory]
    [InlineData(AgentJobSnapshot.WorkItemIdLabel, "0f8fad5b-d9cb-469f-a165-70867728950e", true)] // another WorkItem's Job
    [InlineData("app.kubernetes.io/component", "agent-job", true)] // no WorkItem label
    [InlineData(null, null, true)] // no labels
    [InlineData(null, null, false)] // no metadata
    public async Task WhenTheJobNameIsTakenByAnotherJob_TheWorkItemFailsAndThatJobIsLeftAlone(
        string? labelKey, string? labelValue, bool hasMetadata)
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        var labels = labelKey is null ? null : new Dictionary<string, string> { [labelKey] = labelValue! };
        var otherJob = ExistingJob(labels, "pvc-1");
        if (!hasMetadata)
            otherJob.Metadata = null;
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(otherJob);
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        await RunDispatchAsync(entity, service, availablePvcs);

        var stored = await ReloadAsync(entity.Id);
        stored.Status.Should().Be(WorkItemStatus.Failed);
        stored.FailureReason.Should().Be(FailureReason.InfrastructureFailure);
        stored.ErrorMessage.Should().Be(
            $"K8s Job {DispatchLifecycleService.GenerateJobName(entity.Id)} already exists and does not belong to this work item");
        stored.ClaimedPvcName.Should().BeNull();
        availablePvcs.Should().Equal("pvc-1", "pvc-0");
        VerifyKeySecretCreations(k8sMock, Times.Never());
        VerifyNoJobDeleted(k8sMock);
    }

    /// <summary>
    /// Without reading the existing Job it is unknown whose it is, so nothing is done to it: the WorkItem stays
    /// Pending for the next attempt, and the selected volume goes back to the pool.
    /// </summary>
    [Theory]
    [InlineData("not found")]
    [InlineData("server error")]
    [InlineData("client timeout")]
    [InlineData("empty answer")]
    public async Task WhenTheExistingJobCannotBeRead_TheWorkItemStaysPendingAndTheJobIsLeftAlone(string readAnswer)
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => readAnswer switch
            {
                "not found" => Task.FromException<V1Job>(ApiError(HttpStatusCode.NotFound)),
                "server error" => Task.FromException<V1Job>(ApiError(HttpStatusCode.InternalServerError)),
                "client timeout" => Task.FromException<V1Job>(new TaskCanceledException("HttpClient.Timeout")),
                _ => Task.FromResult<V1Job>(null!)
            });
        var sink = new CaptureSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master", logger);

        await RunDispatchAsync(entity, service, availablePvcs);

        await AssertStillPendingAsync(entity.Id);
        availablePvcs.Should().Equal("pvc-1", "pvc-0");
        k8sMock.Verify(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyKeySecretCreations(k8sMock, Times.Never());
        VerifyNoJobDeleted(k8sMock);
        sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Should().ContainSingle()
            .Which.MessageTemplate.Text.Should().Contain("could not be read");
    }

    [Fact]
    public async Task WhenTheRequestIsCancelledWhileReadingTheExistingJob_TheCancellationPropagates()
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        using var cts = new CancellationTokenSource();
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromCanceled<V1Job>(cts.Token);
            });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        var act = () => RunDispatchAsync(entity, service, availablePvcs, ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyKeySecretCreations(k8sMock, Times.Never());
        VerifyNoJobDeleted(k8sMock);
        await AssertStillPendingAsync(entity.Id);
    }

    /// <summary>
    /// The Job of an item that is no longer Pending is deleted also when an earlier attempt created it. The volume
    /// that Job mounts was not taken from this attempt's pool, so only the selected one is returned, and once.
    /// </summary>
    [Fact]
    public async Task WhenTheWorkItemChangesWhileAnExistingJobIsReused_TheJobIsDeletedAndTheSelectedVolumeReturnedOnce()
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                (await db.WorkItems.SingleAsync(w => w.Id == entity.Id)).Status = WorkItemStatus.Cancelled;
                await db.SaveChangesAsync();
            });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        await RunDispatchAsync(entity, service, availablePvcs);

        k8sMock.Verify(
            k => k.DeleteJobAsync(DispatchLifecycleService.GenerateJobName(entity.Id), "test-ns", It.IsAny<CancellationToken>()),
            Times.Once);
        availablePvcs.Should().Equal("pvc-1", "pvc-0");
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Cancelled);
    }

    // ── Per-job key Secret creation ─────────────────────────────────────────────────────────────

    /// <summary>
    /// When AgentApiKeyValue is set, a per-job Secret named caa-key-{jobName} must be created
    /// containing the HMAC-derived key under the "agent-api-key" data key.
    /// </summary>
    [Fact]
    public async Task WhenAgentApiKeyValueIsSet_PerJobKeySecretIsCreated()
    {
        const string masterKey = "super-secret-master";
        var entity = await SeedPendingWorkItemAsync();

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "test-uid" } });

        V1Secret? capturedSecret = null;
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => capturedSecret = s)
            .Returns(Task.CompletedTask);

        var service = CreateServiceWithApiKey(k8sMock.Object, masterKey);
        using var _ = service;

        await RunDispatchAsync(entity, service);

        // Assert: a Secret was created
        capturedSecret.Should().NotBeNull("per-job key Secret must be created when AgentApiKeyValue is set");

        // Assert: name follows caa-key-{jobName} convention
        var expectedJobName = DispatchLifecycleService.GenerateJobName(entity.Id);
        capturedSecret!.Metadata.Name.Should().Be($"caa-key-{expectedJobName}",
            "per-job key Secret name must follow caa-key-{jobName} convention");

        // Assert: key stored under "agent-api-key"
        capturedSecret.StringData.Should().ContainKey("agent-api-key",
            "the derived key must be stored under the 'agent-api-key' data key");

        // Assert: stored value equals HMAC-SHA256(masterKey, jobName), computed independently of
        // the production helper so a broken helper cannot make the assertion agree with itself.
        var expectedKey = Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(masterKey), Encoding.UTF8.GetBytes(expectedJobName)))
            .ToLowerInvariant();
        capturedSecret.StringData["agent-api-key"].Should().Be(expectedKey,
            "stored value must equal HMAC-SHA256(masterKey, jobName)");

        // Assert: the Job owns the Secret, so Kubernetes deletes the key together with the Job.
        capturedSecret.Metadata.OwnerReferences.Should().ContainSingle(o =>
            o.ApiVersion == "batch/v1" && o.Kind == "Job" && o.Name == expectedJobName && o.Uid == "test-uid");
    }

    /// <summary>
    /// Without a master key no per-job key can be issued. The dispatch must fail before any Job is
    /// created — there is no fallback that would mount the master key into the pod.
    /// </summary>
    [Fact]
    public async Task WhenAgentApiKeyValueIsAbsent_DispatchFailsWithoutCreatingAJob()
    {
        var entity = await SeedPendingWorkItemAsync();

        // No setups: MockBehavior.Strict fails the test on any Kubernetes call.
        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);

        var service = CreateServiceWithApiKey(k8sMock.Object, agentApiKeyValue: ""); // no master key
        using var _ = service;

        await RunDispatchAsync(entity, service);

        k8sMock.Verify(
            k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "no Job may be created when no agent key can be issued");
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Failed);
    }

    /// <summary>
    /// A Job whose key Secret cannot be created could never authenticate. It is deleted and the
    /// WorkItem fails, instead of the pod waiting in CreateContainerConfigError until its deadline.
    /// </summary>
    [Fact]
    public async Task WhenKeySecretCannotBeCreated_JobIsDeletedAndWorkItemFails()
    {
        var entity = await SeedPendingWorkItemAsync();
        var expectedJobName = DispatchLifecycleService.GenerateJobName(entity.Id);

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = expectedJobName, Uid = "test-uid" } });
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpOperationException("forbidden")
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.Forbidden), "")
            });
        k8sMock.Setup(k => k.DeleteJobAsync(expectedJobName, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");
        using var _ = service;

        await RunDispatchAsync(entity, service);

        k8sMock.Verify(k => k.DeleteJobAsync(expectedJobName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once,
            "a Job whose agent key could not be issued must be deleted");
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Failed);
    }

    /// <summary>
    /// A Kubernetes client timeout surfaces as an OperationCanceledException although the dispatch
    /// itself was not cancelled. It is a failure like any other: the keyless Job is deleted and the
    /// work item fails, rather than the Job waiting until the dispatch timeout.
    /// </summary>
    [Fact]
    public async Task WhenKeySecretCreationTimesOut_JobIsDeletedAndWorkItemFails()
    {
        var entity = await SeedPendingWorkItemAsync();
        var expectedJobName = DispatchLifecycleService.GenerateJobName(entity.Id);

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = expectedJobName, Uid = "test-uid" } });
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));
        k8sMock.Setup(k => k.DeleteJobAsync(expectedJobName, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");
        using var _ = service;

        await RunDispatchAsync(entity, service);

        k8sMock.Verify(k => k.DeleteJobAsync(expectedJobName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once,
            "a Job whose agent key could not be issued must be deleted");
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Failed);
    }

    /// <summary>
    /// A key Secret with the same name can only be left over from an earlier Job with the same name
    /// (re-dispatched work item). It is replaced so the new Job owns it; otherwise garbage collection
    /// of the old Job would delete the key under the new pod.
    /// </summary>
    [Fact]
    public async Task WhenKeySecretAlreadyExists_ItIsReplacedAndOwnedByTheNewJob()
    {
        var entity = await SeedPendingWorkItemAsync();
        var expectedJobName = DispatchLifecycleService.GenerateJobName(entity.Id);
        var secretName = $"caa-key-{expectedJobName}";

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = expectedJobName, Uid = "new-job-uid" } });
        k8sMock.SetupSequence(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpOperationException("exists")
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.Conflict), "")
            })
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.DeleteSecretAsync(secretName, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");
        using var _ = service;

        await RunDispatchAsync(entity, service);

        k8sMock.Verify(k => k.DeleteSecretAsync(secretName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        var secretCreates = k8sMock.Invocations
            .Where(i => i.Method.Name == nameof(IKubernetesJobClient.CreateSecretAsync))
            .Select(i => (V1Secret)i.Arguments[0])
            .ToList();
        secretCreates.Should().HaveCount(2);
        secretCreates[^1].Metadata.OwnerReferences.Should().ContainSingle(o => o.Uid == "new-job-uid");
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    /// <summary>
    /// When both per-job key Secret and project secrets are needed, both are created independently.
    /// The per-job key Secret name follows caa-key-{jobName}; the project-secrets Secret follows caa-secrets-{shortId}.
    /// </summary>
    [Fact]
    public async Task WhenBothKeyAndProjectSecretNeeded_BothSecretsAreCreated()
    {
        const string masterKey = "super-secret-master";
        var projectSecrets = new Dictionary<string, string> { ["DB_PASS"] = "secret-value" };
        var projectId = await ProjectTestData.SeedProjectWithSecretsAsync(_dbFactory, projectSecrets);
        var entity = await SeedPendingWorkItemAsync(projectId);

        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "test-uid-2" } });

        var capturedSecrets = new List<V1Secret>();
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => capturedSecrets.Add(s))
            .Returns(Task.CompletedTask);

        var service = CreateServiceWithApiKey(k8sMock.Object, masterKey);
        using var _ = service;

        await RunDispatchAsync(entity, service);

        capturedSecrets.Should().HaveCount(2, "both per-job key and project-secrets Secrets must be created");

        var expectedJobName = DispatchLifecycleService.GenerateJobName(entity.Id);
        capturedSecrets.Should().Contain(s => s.Metadata.Name == $"caa-key-{expectedJobName}",
            "per-job key Secret must be one of the created Secrets");

        var projectSecret = capturedSecrets.Single(
            s => s.Metadata.Name.StartsWith("caa-secrets-", StringComparison.Ordinal));
        projectSecret.Metadata.Name.Should().Be(
            $"caa-secrets-{entity.Id.ToString("N")[..8]}",
            "the project-secrets Secret must follow the caa-secrets-{{shortId}} convention");
        projectSecret.StringData["DB_PASS"].Should().Be("secret-value",
            "the project's secrets must be written to the project-secrets Secret");
    }

    /// <summary>
    /// A pause, its end or a saved routing table can empty the stored job template between the routing and the dispatch.
    /// The dispatched item must name the job template it runs on.
    /// </summary>
    [Fact]
    public async Task WhenTheStoredJobTemplateWasEmptiedAfterTheRouting_TheDispatchStoresItAgain()
    {
        var entity = await SeedPendingWorkItemAsync();
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            (await db.WorkItems.SingleAsync(w => w.Id == entity.Id)).AgentSelector = "";
            await db.SaveChangesAsync();
        }
        var k8sMock = new Mock<IKubernetesJobClient>();
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "test-uid" } });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        await RunDispatchAsync(entity, service);

        var stored = await ReloadAsync(entity.Id);
        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.AgentSelector.Should().Be("kiro,dotnet");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private DispatchLifecycleService CreateServiceWithApiKey(
        IKubernetesJobClient k8sClient, string agentApiKeyValue, Serilog.ILogger? logger = null)
    {
        var transitionSvc = new WorkItemTransitionService(
            _dbFactory,
            Mock.Of<ILogger<WorkItemTransitionService>>());
        var opts = new DispatchServiceOptions
        {
            Namespace = "test-ns",
            OrchestratorUrl = "http://test",
            AgentApiKeySecretName = "agent-key",
            AgentApiKeyValue = agentApiKeyValue,
            AgentServiceAccountName = "sa",
            KiroPvcPool = ["pvc-0"]
        };
        return new DispatchLifecycleService(k8sClient, transitionSvc, opts, logger);
    }

    private async Task<WorkItemEntity> ReloadAsync(Guid id)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
    }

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

    /// <summary>
    /// Dispatches a new item while creating its Job answers <paramref name="jobResponse"/>. Every other
    /// Kubernetes call succeeds, so only the answer for the Job and the Job that exists decide the outcome
    /// (<see cref="ArrangeJobResponseAsync"/>).
    /// </summary>
    private async Task<(Mock<IKubernetesJobClient> K8s, List<string> AvailablePvcs, WorkItemEntity Stored)>
        DispatchWithJobResponseAsync(HttpStatusCode jobResponse, string? mountedPvc = "pvc-1", bool isKiro = true)
    {
        var (entity, k8sMock, availablePvcs) = await ArrangeJobResponseAsync(jobResponse, mountedPvc);
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        await RunDispatchAsync(entity, service, availablePvcs, isKiro);

        return (k8sMock, availablePvcs, await ReloadAsync(entity.Id));
    }

    /// <summary>
    /// A new item whose Job creation answers <paramref name="jobResponse"/>. Reading the Job returns one with the
    /// item's label that mounts <paramref name="mountedPvc"/>, as an earlier attempt left it. The pool holds two
    /// volumes, of which a dispatch selects <c>pvc-0</c>.
    /// </summary>
    private async Task<(WorkItemEntity Entity, Mock<IKubernetesJobClient> K8s, List<string> AvailablePvcs)>
        ArrangeJobResponseAsync(HttpStatusCode jobResponse, string? mountedPvc = "pvc-1")
    {
        var entity = await SeedPendingWorkItemAsync();
        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ApiError(jobResponse));
        var labels = new Dictionary<string, string> { [AgentJobSnapshot.WorkItemIdLabel] = entity.Id.ToString() };
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ExistingJob(labels, mountedPvc));
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return (entity, k8sMock, ["pvc-0", "pvc-1"]);
    }

    /// <summary>A Job that already exists. Its credential volume stands behind another volume.</summary>
    private static V1Job ExistingJob(Dictionary<string, string>? labels, string? mountedPvc)
    {
        var volumes = new List<V1Volume>
        {
            new() { Name = "project-secrets", Secret = new V1SecretVolumeSource { SecretName = "caa-secrets-test" } }
        };
        if (mountedPvc is not null)
        {
            volumes.Add(new V1Volume
            {
                Name = "kiro-cli-data",
                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = mountedPvc }
            });
        }

        return new V1Job
        {
            Metadata = new V1ObjectMeta { Name = "caa-test", Uid = "existing-uid", Labels = labels },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = volumes } } }
        };
    }

    private static HttpOperationException ApiError(HttpStatusCode status) => new("Kubernetes API error")
    {
        Response = new HttpResponseMessageWrapper(new HttpResponseMessage(status), "")
    };

    private static void VerifyNoJobDeleted(Mock<IKubernetesJobClient> k8sMock)
        => k8sMock.Verify(
            k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

    private static void VerifyKeySecretCreations(Mock<IKubernetesJobClient> k8sMock, Times times)
        => k8sMock.Verify(
            k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

    private async Task AssertStillPendingAsync(Guid id)
    {
        var stored = await ReloadAsync(id);
        stored.Status.Should().Be(WorkItemStatus.Pending);
        stored.ClaimedPvcName.Should().BeNull();
        stored.FailureReason.Should().BeNull();
    }

    private async Task RunDispatchAsync(
        WorkItemEntity entity,
        DispatchLifecycleService service,
        List<string>? availablePvcs = null,
        bool isKiro = true,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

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
            ProviderType = isKiro ? "kiro" : "claude",
            MaxConcurrent = 5
        };

        var ctx = new DispatchLifecycleContext(
            db,
            projection,
            template,
            IsKiro: isKiro,
            AvailablePvcs: availablePvcs ?? ["pvc-0"],
            LogPrefix: "test ");

        await service.ExecuteDispatchLifecycleAsync(
            ctx,
            onDispatchSuccess: null,
            ct);
    }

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
