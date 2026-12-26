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
/// 6. A Job that already exists (409) is taken over only when its work item label names this item: the
///    volume it mounts is recorded, and it is never deleted when its key Secret cannot be created.
///    A Job of no or another item fails the WorkItem, one that cannot be read leaves it Pending.
///    Any other answer than 409 fails the WorkItem and releases its volume.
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
    /// A retry gets 409 Conflict when the first attempt created the Job and stopped before the save. The Job is
    /// this item's, so the dispatch goes on and records the volume the Job mounts, not the one the retry selected,
    /// which is free again.
    /// </summary>
    [Fact]
    public async Task WhenTheJobAlreadyExists_TheWorkItemIsDispatchedWithTheVolumeTheJobMounts()
    {
        var (k8sMock, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.Conflict);

        var expectedJobName = DispatchLifecycleService.GenerateJobName(stored.Id);
        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.ClaimedPvcName.Should().Be("pvc-1", "the Job mounts pvc-1, whatever the retry selected");
        availablePvcs.Should().Equal(["pvc-1", "pvc-0"], "the selected volume pvc-0 must be available again");
        k8sMock.Verify(
            k => k.CreateSecretAsync(
                It.Is<V1Secret>(s => s.Metadata.Name == $"caa-key-{expectedJobName}"
                    && s.Metadata.OwnerReferences.Single().Uid == "test-uid"),
                It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        k8sMock.Verify(k => k.ReadJobAsync(expectedJobName, "test-ns", It.IsAny<CancellationToken>()), Times.Once,
            "one read gives the label, the volume and the UID");
        VerifyNoJobDeleted(k8sMock);
    }

    /// <summary>The Job of the first attempt may mount the very volume the retry selects: it stays claimed.</summary>
    [Fact]
    public async Task WhenTheExistingJobMountsTheSelectedVolume_ItStaysClaimed()
    {
        var (_, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.Conflict, mountedPvc: "pvc-0");

        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.ClaimedPvcName.Should().Be("pvc-0");
        availablePvcs.Should().Equal(["pvc-1"], "the claimed volume must not go back to the pool");
    }

    [Fact]
    public async Task WhenTheExistingJobMountsNoVolume_NoneIsRecordedAndTheSelectedOneIsReleased()
    {
        var (_, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.Conflict, mountedPvc: null);

        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.ClaimedPvcName.Should().BeNull();
        availablePvcs.Should().Equal(["pvc-1", "pvc-0"]);
    }

    /// <summary>
    /// The route can change between two attempts, so a retry without a volume can find a Job that mounts one.
    /// The claim comes from the Job, not from the retry.
    /// </summary>
    [Fact]
    public async Task WhenARetryWithoutAVolumeFindsAJobThatMountsOne_ThatVolumeIsRecorded()
    {
        var (_, availablePvcs, stored) = await DispatchWithJobResponseAsync(HttpStatusCode.Conflict, isKiro: false);

        stored.Status.Should().Be(WorkItemStatus.Dispatched);
        stored.ClaimedPvcName.Should().Be("pvc-1");
        availablePvcs.Should().Equal(["pvc-0", "pvc-1"], "the retry took no volume, so it gives none back");
    }

    /// <summary>
    /// The Job of an earlier attempt must survive a failing key Secret step. The WorkItem stays Pending, so that
    /// the next attempt can finish the Job.
    /// </summary>
    [Theory]
    [InlineData("pvc-1", false)]
    [InlineData("pvc-1", true)]
    [InlineData("pvc-0", false)]
    public async Task WhenTheKeySecretForAnExistingJobCannotBeCreated_TheJobIsKeptAndTheItemStaysPending(
        string mountedPvc, bool clientTimeout)
    {
        Exception failure = clientTimeout
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")
            : HttpFailure(HttpStatusCode.Forbidden);
        var (entity, k8sMock) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict, mountedPvc);
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var sink = new CaptureSink();
        using var logger = CaptureLogger(sink);
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master", logger);
        var availablePvcs = TwoVolumes();

        await RunDispatchAsync(entity, service, availablePvcs);

        VerifyNoJobDeleted(k8sMock);
        var stored = await ReloadAsync(entity.Id);
        stored.Status.Should().Be(WorkItemStatus.Pending);
        stored.ClaimedPvcName.Should().BeNull();
        stored.FailureReason.Should().BeNull();
        availablePvcs.Should().Equal(["pvc-1", "pvc-0"], "nothing was dispatched, so no volume stays taken");
        var log = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Should().ContainSingle().Which;
        log.MessageTemplate.Text.Should().Contain("keeping the Job");
        log.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task WhenCancelledWhileCreatingTheKeySecretForAnExistingJob_TheJobIsKeptAndTheCancellationPropagates()
    {
        var (entity, k8sMock) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        using var cts = new CancellationTokenSource();
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        var act = () => RunDispatchAsync(entity, service, TwoVolumes(), ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyNoJobDeleted(k8sMock);
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Pending);
    }

    /// <summary>
    /// A Job name taken by another work item's Job, or by a Job without the label, is not this item's: the item
    /// fails and the Job is left alone.
    /// </summary>
    [Theory]
    [InlineData("other item")]
    [InlineData("other labels only")]
    [InlineData("no labels")]
    [InlineData("no metadata")]
    public async Task WhenTheExistingJobDoesNotBelongToTheItem_TheItemFailsAndTheJobIsLeftAlone(string owner)
    {
        var (entity, k8sMock) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        var existing = ExistingJob(entity.Id, "pvc-1");
        existing.Metadata.Labels = owner switch
        {
            "other item" => new Dictionary<string, string> { [AgentJobSnapshot.WorkItemIdLabel] = Guid.NewGuid().ToString() },
            "other labels only" => new Dictionary<string, string> { [AgentJobSnapshot.AgentSelectorLabel] = "kiro.dotnet" },
            _ => null
        };
        if (owner == "no metadata")
            existing.Metadata = null;
        SetupExistingJob(k8sMock, existing);
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");
        var availablePvcs = TwoVolumes();

        await RunDispatchAsync(entity, service, availablePvcs);

        var stored = await ReloadAsync(entity.Id);
        stored.Status.Should().Be(WorkItemStatus.Failed);
        stored.FailureReason.Should().Be(FailureReason.InfrastructureFailure);
        stored.ErrorMessage.Should().Be(
            $"K8s Job {DispatchLifecycleService.GenerateJobName(entity.Id)} already exists and does not belong to this work item");
        stored.ClaimedPvcName.Should().BeNull();
        availablePvcs.Should().Equal(["pvc-1", "pvc-0"], "the selected volume must go back to the pool");
        VerifyNoSecretCreated(k8sMock);
        VerifyNoJobDeleted(k8sMock);
    }

    /// <summary>
    /// Without reading the Job nobody can say whose it is: the WorkItem stays Pending and the Job is left alone.
    /// A Kubernetes client timeout is a <see cref="TaskCanceledException"/> although the dispatch was not cancelled.
    /// </summary>
    [Theory]
    [InlineData("not found")]
    [InlineData("server error")]
    [InlineData("client timeout")]
    [InlineData("no job")]
    public async Task WhenTheExistingJobCannotBeRead_TheItemStaysPendingAndTheJobIsLeftAlone(string answer)
    {
        Exception? failure = answer switch
        {
            "not found" => HttpFailure(HttpStatusCode.NotFound),
            "server error" => HttpFailure(HttpStatusCode.InternalServerError),
            "client timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
            _ => null
        };
        var (entity, k8sMock) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        var read = k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
        if (failure is null)
            read.ReturnsAsync((V1Job)null!);
        else
            read.ThrowsAsync(failure);
        var sink = new CaptureSink();
        using var logger = CaptureLogger(sink);
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master", logger);
        var availablePvcs = TwoVolumes();

        await RunDispatchAsync(entity, service, availablePvcs);

        var stored = await ReloadAsync(entity.Id);
        stored.Status.Should().Be(WorkItemStatus.Pending);
        stored.ClaimedPvcName.Should().BeNull();
        availablePvcs.Should().Equal(["pvc-1", "pvc-0"], "the selected volume must go back to the pool");
        k8sMock.Verify(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSecretCreated(k8sMock);
        VerifyNoJobDeleted(k8sMock);
        var log = sink.Events.Where(e => e.Level >= LogEventLevel.Warning).Should().ContainSingle().Which;
        log.MessageTemplate.Text.Should().Contain("cannot be read");
        log.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task WhenCancelledWhileReadingTheExistingJob_TheCancellationPropagates()
    {
        var (entity, k8sMock) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict);
        using var cts = new CancellationTokenSource();
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromCanceled<V1Job>(cts.Token);
            });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");

        var act = () => RunDispatchAsync(entity, service, TwoVolumes(), ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyNoSecretCreated(k8sMock);
        VerifyNoJobDeleted(k8sMock);
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Pending);
    }

    /// <summary>
    /// An item that left Pending meanwhile still has its Job deleted, and each selected volume is given back
    /// exactly once, whether the Job mounts it or another one.
    /// </summary>
    [Theory]
    [InlineData("pvc-0")]
    [InlineData("pvc-1")]
    public async Task WhenTheItemLeftPendingAndTheJobExisted_TheSelectedVolumeIsReleasedOnce(string mountedPvc)
    {
        var (entity, k8sMock) = await ArrangeJobResponseAsync(HttpStatusCode.Conflict, mountedPvc);
        k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await using var other = await _dbFactory.CreateDbContextAsync();
                (await other.WorkItems.SingleAsync(w => w.Id == entity.Id)).Status = WorkItemStatus.Cancelled;
                await other.SaveChangesAsync();
                return ExistingJob(entity.Id, mountedPvc);
            });
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");
        var availablePvcs = TwoVolumes();

        await RunDispatchAsync(entity, service, availablePvcs);

        availablePvcs.Should().Equal(["pvc-1", "pvc-0"]);
        k8sMock.Verify(
            k => k.DeleteJobAsync(DispatchLifecycleService.GenerateJobName(entity.Id), "test-ns", It.IsAny<CancellationToken>()),
            Times.Once);
        (await ReloadAsync(entity.Id)).Status.Should().Be(WorkItemStatus.Cancelled);
    }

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
        availablePvcs.Should().Equal(["pvc-1", "pvc-0"], "the claimed volume must go back to the pool");
        k8sMock.Verify(
            k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        k8sMock.Verify(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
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

    private async Task<WorkItemEntity> SeedPendingWorkItemAsync()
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
            Payload = "{}"
        };
        await using var db = await _dbFactory.CreateDbContextAsync();
        db.WorkItems.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static Serilog.Core.Logger CaptureLogger(CaptureSink sink)
        => new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();

    private static HttpOperationException HttpFailure(HttpStatusCode status) => new("request failed")
    {
        Response = new HttpResponseMessageWrapper(new HttpResponseMessage(status), "")
    };

    private static List<string> TwoVolumes() => ["pvc-0", "pvc-1"];

    /// <summary>
    /// A Job of <paramref name="workItemId"/> as the cluster returns it. A volume that is no PVC comes first, so
    /// the claim is not simply what the first volume says.
    /// </summary>
    private static V1Job ExistingJob(Guid workItemId, string? mountedPvc)
    {
        var volumes = new List<V1Volume> { new() { Name = "config", Secret = new V1SecretVolumeSource() } };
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
            Metadata = new V1ObjectMeta
            {
                Name = DispatchLifecycleService.GenerateJobName(workItemId),
                Uid = "test-uid",
                Labels = new Dictionary<string, string> { [AgentJobSnapshot.WorkItemIdLabel] = workItemId.ToString() }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = volumes } } }
        };
    }

    private static void SetupExistingJob(Mock<IKubernetesJobClient> k8sMock, V1Job existing)
        => k8sMock.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

    private static void VerifyNoJobDeleted(Mock<IKubernetesJobClient> k8sMock)
        => k8sMock.Verify(
            k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

    private static void VerifyNoSecretCreated(Mock<IKubernetesJobClient> k8sMock)
        => k8sMock.Verify(
            k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

    /// <summary>
    /// A new Pending item whose Job creation answers <paramref name="jobResponse"/>. A Job of this item exists under
    /// its name and mounts <paramref name="mountedPvc"/>. Every later Kubernetes call succeeds.
    /// </summary>
    private async Task<(WorkItemEntity Entity, Mock<IKubernetesJobClient> K8s)> ArrangeJobResponseAsync(
        HttpStatusCode jobResponse, string? mountedPvc = "pvc-1")
    {
        var entity = await SeedPendingWorkItemAsync();
        var k8sMock = new Mock<IKubernetesJobClient>(MockBehavior.Strict);
        k8sMock.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(HttpFailure(jobResponse));
        SetupExistingJob(k8sMock, ExistingJob(entity.Id, mountedPvc));
        k8sMock.Setup(k => k.CreateSecretAsync(It.IsAny<V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        k8sMock.Setup(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return (entity, k8sMock);
    }

    /// <summary>
    /// Dispatches such an item with two free volumes, of which a Kiro dispatch selects "pvc-0".
    /// </summary>
    private async Task<(Mock<IKubernetesJobClient> K8s, List<string> AvailablePvcs, WorkItemEntity Stored)>
        DispatchWithJobResponseAsync(HttpStatusCode jobResponse, string? mountedPvc = "pvc-1", bool isKiro = true)
    {
        var (entity, k8sMock) = await ArrangeJobResponseAsync(jobResponse, mountedPvc);
        using var service = CreateServiceWithApiKey(k8sMock.Object, "super-secret-master");
        var availablePvcs = TwoVolumes();

        await RunDispatchAsync(entity, service, availablePvcs, isKiro);

        return (k8sMock, availablePvcs, await ReloadAsync(entity.Id));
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
            ProviderType = isKiro ? "kiro" : "opencode",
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
