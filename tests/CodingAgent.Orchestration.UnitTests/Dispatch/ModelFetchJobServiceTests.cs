using AwesomeAssertions;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Health;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;
using k8s.Models;
using Serilog;
using System.Diagnostics;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Orchestration.UnitTests.Dispatch;

/// <summary>
/// Unit tests for <see cref="ModelFetchJobService.FetchModelsAsync"/>.
/// Verifies the 5 distinct exit paths using the PollTimeoutSecondsOverride
/// and PollIntervalMs injection hooks.
/// </summary>
public sealed class ModelFetchJobServiceTests
{
    private readonly Mock<IKubernetesJobClient> _kubeClient = new();
    private readonly Mock<IPipelineConfigStore> _configStore = new();
    private readonly Mock<IModelFetchReceiver> _modelFetchReceiver = new();

    private static readonly JobTemplate SampleTemplate = new()
    {
        Labels = "dotnet,dotnet10",
        Image = "agent:latest",
        ProviderType = "opencode"
    };

    private static readonly JobTemplate KiroTemplate = new()
    {
        Labels = "kiro",
        Image = "agent:kiro",
        ProviderType = "kiro"
    };

    private readonly FakeJobClient _fakeClient;
    private readonly Mock<IModelFetchReceiver> _mockReceiver;
    private readonly Mock<ILogger> _mockLogger;
    private readonly DispatchServiceOptions _options;
    private readonly JobTemplateStore _templateStore;

    private static readonly IReadOnlyList<AgentModelInfo> TwoModels =
    [
        new AgentModelInfo { ModelId = "claude-sonnet-4", Description = "Balanced", RateMultiplier = 1.0 },
        new AgentModelInfo { ModelId = "claude-opus-4",   Description = "Most capable", RateMultiplier = 5.0 }
    ];

    public ModelFetchJobServiceTests()
    {
        _mockLogger = new Mock<ILogger>();
        _mockLogger.Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<bool>()))
                   .Returns(_mockLogger.Object);

        _fakeClient = new FakeJobClient();
        _mockReceiver = new Mock<IModelFetchReceiver>();

        _options = new DispatchServiceOptions
        {
            Namespace = "coding-agent",
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "agent-api-key",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            KiroPvcPool = ["caa-kiro-data-0", "caa-kiro-data-1"]
        };

        _templateStore = BuildTemplateStore();
    }

    private ModelFetchJobService CreateService(
        DispatchServiceOptions? options = null,
        JobTemplateStore? templateStore = null)
    {
        // Use PollTimeoutSecondsOverride=1 so any real waiting paths resolve quickly.
        // PollIntervalMs=1 removes wait time in poll loops.
        var deps = new ModelFetchJobDependencies(
            KubeClient: _kubeClient.Object,
            TemplateStore: templateStore ?? JobTemplateStore.CreateEmpty(),
            Options: options ?? new DispatchServiceOptions { Namespace = "test-ns", AgentApiKeyValue = "test-master-key" },
            ConfigStore: _configStore.Object,
            ModelFetchReceiver: _modelFetchReceiver.Object,
            Gate: AgentStartGateFakes.AllowAll(_kubeClient.Object, "test-ns"),
            PollTimeoutSecondsOverride: 1,
            PollIntervalMs: 1,
            Logger: Serilog.Log.Logger);

        return new ModelFetchJobService(deps);
    }

    private void SetupConfigStore(int modelFetchTimeoutSeconds = 30)
    {
        _configStore
            .Setup(c => c.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { ModelFetchTimeoutSeconds = modelFetchTimeoutSeconds });
    }

    // ── 1. No matching template for providerType ──────────────────────────

    [Fact]
    public async Task FetchModelsAsync_NoMatchingTemplate_ReturnsErrorWithoutCallingKube()
    {
        SetupConfigStore();
        var service = CreateService(templateStore: JobTemplateStore.CreateEmpty());

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        models.Should().BeEmpty();
        error.Should().Contain("No job template found", "error message must name the missing template");

        // No k8s job should be created when template lookup fails
        _kubeClient.Verify(k => k.CreateJobAsync(
            It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FetchModelsAsync_NoMatchingTemplate_ErrorContainsProviderType()
    {
        SetupConfigStore();
        var service = CreateService(templateStore: JobTemplateStore.CreateEmpty());

        var (_, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().Contain("kiro");
    }

    // ── 2. Kiro provider with empty PVC pool ─────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_KiroProviderWithEmptyPvcPool_ReturnsErrorWithoutCallingKube()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(KiroTemplate);
        var options = new DispatchServiceOptions
        {
            Namespace = "test-ns",
            AgentApiKeyValue = "test-master-key",
            KiroPvcPool = [] // empty — no PVCs configured
        };
        var service = CreateService(options: options, templateStore: templateStore);

        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        models.Should().BeEmpty();
        error.Should().Contain("PVC", "error must explain PVC is required for kiro");

        _kubeClient.Verify(k => k.CreateJobAsync(
            It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── 3. Job creation failure ───────────────────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_JobCreationThrows_ReturnsErrorMessage()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);
        _kubeClient
            .Setup(k => k.CreateJobAsync(
                It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("k8s API unavailable"));

        var service = CreateService(templateStore: templateStore);

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        models.Should().BeEmpty();
        error.Should().Contain("Failed to create fetch-models job");
        error.Should().Contain("k8s API unavailable");
    }

    [Fact]
    public async Task FetchModelsAsync_JobCreationThrows_DoesNotPropagateException()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);
        _kubeClient
            .Setup(k => k.CreateJobAsync(
                It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("cluster unreachable"));

        var service = CreateService(templateStore: templateStore);

        var act = async () => await service.FetchModelsAsync("opencode", CancellationToken.None);

        await act.Should().NotThrowAsync("job creation failure must be returned, not thrown");
    }

    // ── 4. Cancellation before job creation ──────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_CancelledBeforeJobCreate_ReturnsErrorMessage()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);

        // The request is cancelled while CreateJobAsync runs (a cancellation with a live token is a client timeout:
        // see FetchModelsAsync_CreateJobTimesOut_IsJobFailed_NotCancelled_Spec058S2).
        using var cts = new CancellationTokenSource();
        _kubeClient
            .Setup(k => k.CreateJobAsync(
                It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .ThrowsAsync(new OperationCanceledException());

        var service = CreateService(templateStore: templateStore);

        var (models, error, reason, _) = await service.FetchModelsAsync("opencode", cts.Token);

        models.Should().BeEmpty();
        error.Should().Contain("cancelled", "cancellation during job create must be surfaced as an error message");
        reason.Should().Be(ModelFetchReasons.Cancelled);
    }

    // ── 5. Happy path — job created, agent reports results ────────────────

    [Fact]
    public async Task FetchModelsAsync_HappyPath_ReturnsModelsAndNullError()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);

        var expectedModels = new List<AgentModelInfo>
        {
            new() { ModelId = "gpt-4o", Description = "GPT-4o" },
            new() { ModelId = "claude-3-5-sonnet", Description = "Claude" }
        };

        _kubeClient
            .Setup(k => k.CreateJobAsync(
                It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _kubeClient
            .Setup(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _modelFetchReceiver
            .Setup(r => r.WaitAndFetchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Success(expectedModels));

        var service = CreateService(templateStore: templateStore);

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        models.Should().HaveCount(2);
        models[0].ModelId.Should().Be("gpt-4o");
        error.Should().BeNull("happy path must return null error");
    }

    // ── Agent key (Spec 043 Req 8a) ────────────────────────────────────────

    /// <summary>
    /// The fetch-models pod receives only its own key: the Secret caa-key-{jobName} holding
    /// HMAC-SHA256(master key, job name). It never gets the master key.
    /// </summary>
    [Fact]
    public async Task FetchModelsAsync_CreatesTheJobsAgentKeySecret()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);
        string? jobName = null;
        _kubeClient
            .Setup(k => k.CreateJobAsync(It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<k8s.Models.V1Job, string, CancellationToken>((j, _, _) => jobName = j.Metadata.Name)
            .Returns(Task.CompletedTask);
        k8s.Models.V1Secret? keySecret = null;
        _kubeClient
            .Setup(k => k.CreateSecretAsync(It.IsAny<k8s.Models.V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<k8s.Models.V1Secret, string, CancellationToken>((s, _, _) => keySecret = s)
            .Returns(Task.CompletedTask);
        _modelFetchReceiver
            .Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Success([]));

        var service = CreateService(templateStore: templateStore);

        await service.FetchModelsAsync("opencode", CancellationToken.None);

        keySecret.Should().NotBeNull("the fetch-models Job must get its own agent key Secret");
        keySecret!.Metadata.Name.Should().Be($"caa-key-{jobName}");
        keySecret.StringData["agent-api-key"].Should().Be(AgentKeyDerivation.DeriveAgentKey("test-master-key", jobName!));
    }

    /// <summary>
    /// Without its key Secret the pod could never authenticate, so the Job is deleted instead of
    /// waiting until its deadline, and the caller gets an error.
    /// </summary>
    [Fact]
    public async Task FetchModelsAsync_KeySecretCannotBeCreated_DeletesJobAndReturnsError()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);
        string? jobName = null;
        _kubeClient
            .Setup(k => k.CreateJobAsync(It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<k8s.Models.V1Job, string, CancellationToken>((j, _, _) => jobName = j.Metadata.Name)
            .Returns(Task.CompletedTask);
        _kubeClient
            .Setup(k => k.CreateSecretAsync(It.IsAny<k8s.Models.V1Secret>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secrets are forbidden"));
        _kubeClient
            .Setup(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateService(templateStore: templateStore);

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        models.Should().BeEmpty();
        error.Should().Contain("agent key");
        _kubeClient.Verify(k => k.DeleteJobAsync(jobName!, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _modelFetchReceiver.Verify(
            r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FetchModelsAsync_NoMasterKey_ReturnsErrorWithoutCallingKube()
    {
        SetupConfigStore();
        var service = CreateService(
            options: new DispatchServiceOptions { Namespace = "test-ns" },
            templateStore: BuildStoreWith(SampleTemplate));

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        models.Should().BeEmpty();
        error.Should().Contain("AGENT_API_KEY");
        _kubeClient.Verify(
            k => k.CreateJobAsync(It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── 6. Job created, agent returns error from WaitAndFetch ─────────────

    [Fact]
    public async Task FetchModelsAsync_AgentReturnsError_ReturnsErrorAndEmptyModels()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);

        _kubeClient
            .Setup(k => k.CreateJobAsync(
                It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _kubeClient
            .Setup(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _modelFetchReceiver
            .Setup(r => r.WaitAndFetchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Failed(ModelFetchFailure.NoAnswer, "Timed out waiting for agent"));

        var service = CreateService(templateStore: templateStore);

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        models.Should().BeEmpty();
        error.Should().Be("Timed out waiting for agent");
    }

    // ── 7. Cleanup failure does not mask successful result ────────────────

    [Fact]
    public async Task FetchModelsAsync_CleanupFails_DoesNotPropagateAndReturnResult()
    {
        SetupConfigStore();
        var templateStore = BuildStoreWith(SampleTemplate);
        var expectedModels = new List<AgentModelInfo> { new() { ModelId = "model-1", Description = "" } };

        _kubeClient
            .Setup(k => k.CreateJobAsync(
                It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Cleanup throws — must not mask the result
        _kubeClient
            .Setup(k => k.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("job already deleted"));

        _modelFetchReceiver
            .Setup(r => r.WaitAndFetchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Success(expectedModels));

        var service = CreateService(templateStore: templateStore);

        var act = async () => await service.FetchModelsAsync("opencode", CancellationToken.None);

        await act.Should().NotThrowAsync("cleanup failure must not propagate");

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);
        error.Should().BeNull("successful fetch result must survive cleanup failure");
    }

    // ── 8. IsPvcPoolConfigured reflects pool size ─────────────────────────

    [Fact]
    public void IsPvcPoolConfigured_EmptyPool_ReturnsFalse()
    {
        var service = CreateService(options: new DispatchServiceOptions { KiroPvcPool = [] });
        service.IsPvcPoolConfigured.Should().BeFalse();
    }

    [Fact]
    public void IsPvcPoolConfigured_NonEmptyPool_ReturnsTrue()
    {
        var service = CreateService(options: new DispatchServiceOptions
        {
            KiroPvcPool = ["pvc-kiro-1"]
        });
        service.IsPvcPoolConfigured.Should().BeTrue();
    }

    // ── Happy path ──────────────────────────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_Success_CreatesJobAndReturnsParsedModels()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().BeNull();
        models.Should().HaveCount(2);
        models[0].ModelId.Should().Be("claude-sonnet-4");
        models[1].ModelId.Should().Be("claude-opus-4");
        _fakeClient.CreatedJobCount.Should().Be(1);
    }

    [Fact]
    public async Task FetchModelsAsync_KiroProvider_MountsPvc()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        var job = _fakeClient.LastCreatedJob!;
        job.Spec.Template.Spec.Volumes
            .Should().Contain(v => v.PersistentVolumeClaim != null,
                "kiro provider requires a credential PVC");
        job.Spec.Template.Spec.Containers[0].VolumeMounts
            .Should().Contain(vm => vm.MountPath.Contains("kiro-cli"),
                "kiro-cli data directory must be mounted");
    }

    [Fact]
    public async Task FetchModelsAsync_JobSpec_RunsNormalAgentBinary()
    {
        // No command override: the agent binary connects to the hub and handles RequestFetchModels.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        var container = _fakeClient.LastCreatedJob!.Spec.Template.Spec.Containers[0];
        container.Command.Should().BeNullOrEmpty("no command override — agent binary uses its default entrypoint");
        if (container.Args is not null)
            container.Args.Should().NotContain(a => a.Contains("--list-models"),
                "args must not include kiro-cli --list-models; that's handled internally");
    }

    [Fact]
    public async Task FetchModelsAsync_Success_DeletesJobAfterCompletion()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        _fakeClient.DeletedJobCount.Should().Be(1, "job must be deleted after successful fetch");
    }

    [Fact]
    public async Task FetchModelsAsync_JobName_UsesDistinctPrefix()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        _fakeClient.LastCreatedJobName!.Should().StartWith("caa-models-",
            "model-fetch jobs must use the caa-models- prefix to distinguish from work item jobs");
    }

    [Fact]
    public async Task FetchModelsAsync_JobLabels_IncludeJobTypeLabel()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        var labels = _fakeClient.LastCreatedJob!.Metadata.Labels;
        labels.Should().ContainKey("caa/job-type");
        labels["caa/job-type"].Should().Be("model-fetch");
    }

    [Fact]
    public async Task FetchModelsAsync_JobLabels_ComponentIsModelFetch_NotAgentJob()
    {
        // ReconciliationService excludes model-fetch jobs by component label.
        // If this is "agent-job" instead, the reconciler would try to manage them.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        var labels = _fakeClient.LastCreatedJob!.Metadata.Labels;
        labels["app.kubernetes.io/component"].Should().Be("model-fetch");
    }

    [Fact]
    public async Task FetchModelsAsync_ReceiverCalledWithJobNamePrefix()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        _mockReceiver.Verify(r => r.WaitAndFetchAsync(
            _fakeClient.LastCreatedJobName!, It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Job spec validation (BackoffLimit, TTL, deadline) ───────────

    [Fact]
    public async Task FetchModelsAsync_JobSpec_BackoffLimitIsZero()
    {
        // BackoffLimit=0 means no retries — model-fetch failures surface immediately.
        // If BackoffLimit were 2 (the work-item default), k8s would restart the pod
        // three times before the fetch times out, wasting credentials.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        _fakeClient.LastCreatedJob!.Spec.BackoffLimit.Should().Be(0,
            "model-fetch must not retry on failure — surface errors immediately");
    }

    [Fact]
    public async Task FetchModelsAsync_JobSpec_TtlSecondsAfterFinishedIs300()
    {
        // 5-minute safety TTL — if cleanup fails, the job doesn't persist forever.
        // Work-item jobs use 3600s (1h); fetch-jobs use 300s (5m).
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(pollTimeoutSecondsOverride: 60);
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        _fakeClient.LastCreatedJob!.Spec.TtlSecondsAfterFinished.Should().Be(300,
            "model-fetch jobs must expire within 5 minutes of completion");
    }

    [Fact]
    public async Task FetchModelsAsync_JobSpec_ActiveDeadlineSeconds_IsTimeoutPlusThirty()
    {
        // ActiveDeadlineSeconds bounds the total pod lifetime. If it equals the poll
        // timeout, the pod can be killed before WaitAndFetchAsync finishes reading the
        // result. The +30s buffer absorbs k8s scheduling and connection setup latency.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(pollTimeoutSecondsOverride: 60);
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        _fakeClient.LastCreatedJob!.Spec.ActiveDeadlineSeconds.Should().Be(90,
            "ActiveDeadlineSeconds must be pollTimeoutSeconds + 30");
    }

    [Fact]
    public async Task FetchModelsAsync_JobSpec_ContainerDropsAllCapabilities()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        var container = _fakeClient.LastCreatedJob!.Spec.Template.Spec.Containers[0];
        container.SecurityContext.Should().NotBeNull();
        container.SecurityContext!.Capabilities.Should().NotBeNull();
        container.SecurityContext.Capabilities!.Drop.Should().Contain("ALL",
            "least-privilege containers must drop all Linux capabilities");
    }

    // ── Error handling ──────────────────────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_NoPvcPool_ReturnsError_NeverCreatesJob()
    {
        var options = new DispatchServiceOptions
        {
            Namespace = "coding-agent",
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "agent-api-key",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            KiroPvcPool = []
        };
        var service = CreateServiceWithFakeClient(options: options);
        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().Contain("credential");
        models.Should().BeEmpty();
        _fakeClient.CreatedJobCount.Should().Be(0);
    }

    [Fact]
    public async Task FetchModelsAsync_CreateJobThrows_ReturnsError_NeverCallsReceiver()
    {
        // If job creation fails (e.g. k8s API unreachable), the receiver must not be called
        // and no delete must be attempted (there's no job to delete).
        _fakeClient.FailNextCreate = new InvalidOperationException("k8s API unavailable");
        var service = CreateServiceWithFakeClient();
        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().Contain("Failed to create fetch-models job");
        models.Should().BeEmpty();
        _mockReceiver.Verify(r => r.WaitAndFetchAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never, "receiver must not be called when job creation fails");
        _fakeClient.DeletedJobCount.Should().Be(0, "no job exists to clean up");
    }

    [Fact]
    public async Task FetchModelsAsync_CreateJobCancelled_ReturnsSpecificMessage()
    {
        // The request is cancelled while the Job is being created: a dedicated message and reason Cancelled.
        using var cts = new CancellationTokenSource();
        _fakeClient.OnCreateJob = _ => cts.Cancel();
        _fakeClient.FailNextCreateCancelled = true;
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var (models, error, reason, _) = await service.FetchModelsAsync("claude", cts.Token);

        error.Should().Contain("cancelled before the job could be created");
        reason.Should().Be(ModelFetchReasons.Cancelled);
        models.Should().BeEmpty();
        _fakeClient.DeletedJobCount.Should().Be(0);
    }

    // PR review: a client timeout surfaces as a cancellation while the request's token is live; it is a failed Job
    // (502 with the reason), not the user's cancel (which stores nothing and ends the request).
    [Fact]
    public async Task FetchModelsAsync_CreateJobTimesOut_IsJobFailed_NotCancelled_Spec058S2()
    {
        _fakeClient.FailNextCreateCancelled = true;
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("claude", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.JobFailed);
        outcome.Error.Should().StartWith("Failed to create fetch-models job: ");
    }

    [Fact]
    public async Task FetchModelsAsync_KiroGateTimesOut_IsStartLock_NotCancelled_Spec058S2()
    {
        var gate = AgentStartGateFakes.AllowAll(onEnter: _ => throw new TaskCanceledException("Simulated client timeout"));
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), gate: gate);

        var outcome = await service.FetchModelsAsync("kiro", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.StartLock);
        outcome.Error.Should().Be("The agent start lock is busy. Try again.");
        _fakeClient.CreatedJobCount.Should().Be(0);
    }

    [Fact]
    public async Task FetchModelsAsync_ReceiverReturnsError_PropagatesError_AndCleansUpJob()
    {
        SetupReceiverReturns([], "Agent timed out connecting");
        var service = CreateServiceWithFakeClient();
        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().Be("Agent timed out connecting");
        models.Should().BeEmpty();
        _fakeClient.DeletedJobCount.Should().Be(1, "job must be deleted even when fetch fails");
    }

    [Fact]
    public async Task FetchModelsAsync_ReceiverThrows_ReturnsWrappedError_AndCleansUpJob()
    {
        // Unexpected exception from WaitAndFetchAsync is caught, wrapped, and cleanup still runs.
        _mockReceiver
            .Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("hub transport error"));
        var service = CreateServiceWithFakeClient();

        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().Contain("Unexpected error");
        error.Should().Contain("hub transport error");
        models.Should().BeEmpty();
        _fakeClient.DeletedJobCount.Should().Be(1, "cleanup must run even when receiver throws");
    }

    [Fact]
    public async Task FetchModelsAsync_CleanupFails_StillReturnsModels()
    {
        SetupReceiverReturns(TwoModels, null);
        _fakeClient.FailNextDelete = true;
        var service = CreateServiceWithFakeClient();
        var (models, error, _, _) = await service.FetchModelsAsync("kiro", CancellationToken.None);

        error.Should().BeNull("cleanup failure must not propagate as a fetch error");
        models.Should().HaveCount(2);
    }

    [Fact]
    public async Task FetchModelsAsync_Cancellation_ReturnsError_NotThrows()
    {
        // A cancelled Kiro fetch stops at the start lock: reason Cancelled (review-1 S2 stores nothing on it), no Job.
        var service = CreateServiceWithFakeClient();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (models, error, reason, _) = await service.FetchModelsAsync("kiro", cts.Token);

        reason.Should().Be(ModelFetchReasons.Cancelled);
        error.Should().Be(ModelFetchJobService.CancelledText);
        models.Should().BeEmpty();
        _fakeClient.CreatedJobCount.Should().Be(0);
        _mockReceiver.Verify(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Non-kiro provider (no PVC required) ─────────────────────────

    [Fact]
    public async Task FetchModelsAsync_NonKiroProvider_DoesNotMountPvc()
    {
        // opencode provider does not require a credential PVC.
        var store = JobTemplateStore.LoadFromJson("""
            [{ "labels": "opencode", "image": "img", "imagePullPolicy": "Always",
               "providerType": "opencode", "maxConcurrent": 1 }]
            """);
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: store);

        await service.FetchModelsAsync("opencode", CancellationToken.None);

        var job = _fakeClient.LastCreatedJob!;
        var pvcVolumes = job.Spec.Template.Spec.Volumes
            .Where(v => v.PersistentVolumeClaim != null && v.PersistentVolumeClaim.ClaimName != null && v.PersistentVolumeClaim.ClaimName.Contains("kiro"))
            .ToList();
        pvcVolumes.Should().BeEmpty("non-kiro providers must not mount kiro credential PVCs");
    }

    [Fact]
    public async Task FetchModelsAsync_NonKiroProvider_EmptyPvcPool_DoesNotBlockJob()
    {
        // KiroPvcPool=[] should only block kiro fetches, not opencode fetches.
        var store = JobTemplateStore.LoadFromJson("""
            [{ "labels": "opencode", "image": "img", "imagePullPolicy": "Always",
               "providerType": "opencode", "maxConcurrent": 1 }]
            """);
        var options = new DispatchServiceOptions
        {
            Namespace = "coding-agent",
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "agent-api-key",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            KiroPvcPool = []   // empty
        };
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: store, options: options);

        var (models, error, _, _) = await service.FetchModelsAsync("opencode", CancellationToken.None);

        error.Should().BeNull("empty PVC pool must not block non-kiro providers");
        models.Should().HaveCount(2);
    }

    // ── Concurrency ─────────────────────────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_ConcurrentCalls_ProduceDistinctJobNames()
    {
        // Each call must create a distinct job so concurrent fetches don't collide.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();

        var t1 = service.FetchModelsAsync("kiro", CancellationToken.None);
        var t2 = service.FetchModelsAsync("kiro", CancellationToken.None);
        await Task.WhenAll(t1, t2);

        _fakeClient.AllCreatedJobNames.Should().HaveCount(2);
        _fakeClient.AllCreatedJobNames.Distinct().Should().HaveCount(2,
            "each concurrent fetch must produce a unique job name");
    }

    // ── CancellationToken propagation ───────────────────────────────

    [Fact]
    public async Task FetchModelsAsync_CancellationToken_PassedToReceiver()
    {
        // The ct passed to FetchModelsAsync must flow through to WaitAndFetchAsync.
        // If it were swapped for CancellationToken.None, UI cancel wouldn't work.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        using var cts = new CancellationTokenSource();

        await service.FetchModelsAsync("kiro", cts.Token);

        // The ct used in WaitAndFetchAsync must NOT be CancellationToken.None
        // (it will be a linked token wrapping cts.Token, so we can't compare directly,
        // but we can verify the receiver was called with a non-default token)
        _mockReceiver.Verify(r => r.WaitAndFetchAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.Is<CancellationToken>(t => t != CancellationToken.None)),
            Times.Once, "the outer CancellationToken must be forwarded to the receiver");
    }

    // ── Agent pod label (issue #4080) ────────────────────────────────────────

    [Fact]
    public async Task WhenModelFetchJobIsCreated_PodCarriesTheAgentPodLabel()
    {
        // Guards against ModelFetchJobService.cs replacing pod-template labels. It replaces
        // the Job's own Metadata.Labels (to add caa/job-type=model-fetch), not the pod template's.
        // This test pins that the pod-level label survives unchanged.
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient();
        await service.FetchModelsAsync("kiro", CancellationToken.None);

        var job = _fakeClient.LastCreatedJob!;
        job.Spec.Template.Metadata.Labels["caa/agent-pod"].Should().Be("true");
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a <see cref="JobTemplateStore"/> from a JSON representation of a single template.
    /// Uses LoadFromJson to bypass YAML loading while creating a real (non-empty) store.
    /// </summary>
    private static JobTemplateStore BuildStoreWith(JobTemplate template)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new
            {
                labels = template.Labels,
                image = template.Image,
                imagePullPolicy = template.ImagePullPolicy,
                providerType = template.ProviderType
            }
        });
        return JobTemplateStore.LoadFromJson(json);
    }

    private void SetupReceiverReturns(IReadOnlyList<AgentModelInfo> models, string? error)
    {
        _mockReceiver
            .Setup(r => r.WaitAndFetchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(error is null ? ModelFetchReceiveResult.Success(models) : ModelFetchReceiveResult.Failed(ModelFetchFailure.ToolError, error));
    }

    private ModelFetchJobService CreateServiceWithFakeClient(
        DispatchServiceOptions? options = null,
        JobTemplateStore? templateStore = null,
        int? pollTimeoutSecondsOverride = 10,
        int pollIntervalMs = 50,
        IAgentStartGate? gate = null,
        int storedTimeoutSeconds = 120)
    {
        var mockConfigStore = new Mock<IPipelineConfigStore>();
        mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new PipelineConfiguration { ModelFetchTimeoutSeconds = storedTimeoutSeconds });

        return new ModelFetchJobService(
            new ModelFetchJobDependencies(
                _fakeClient,
                templateStore ?? _templateStore,
                options ?? _options,
                mockConfigStore.Object,
                _mockReceiver.Object,
                gate ?? AgentStartGateFakes.AllowAll(_fakeClient, (options ?? _options).Namespace),
                PollTimeoutSecondsOverride: pollTimeoutSecondsOverride,
                PollIntervalMs: pollIntervalMs,
                Logger: _mockLogger.Object));
    }

    private static JobTemplateStore BuildTemplateStore()
    {
        return JobTemplateStore.LoadFromJson("""
            [{
              "labels": "dotnet,kiro",
              "image": "chemsorly/coding-agent:kiro-dotnet10",
              "imagePullPolicy": "Always",
              "providerType": "kiro",
              "maxConcurrent": 2
            }]
            """);
    }

    // ── Spec 058: Job spec per tool (F1, req 2.3, DD4) ───────────────

    private static JobTemplateStore AllToolsStore(string? resourcesJson = null) => JobTemplateStore.LoadFromJson($$"""
        [
          { "labels": "dotnet,kiro", "image": "agent:kiro", "providerType": "kiro"{{(resourcesJson is null ? "" : ", \"resources\": " + resourcesJson)}} },
          { "labels": "claude", "image": "agent:claude", "providerType": "claude"{{(resourcesJson is null ? "" : ", \"resources\": " + resourcesJson)}} },
          { "labels": "opencode", "image": "agent:opencode", "providerType": "opencode"{{(resourcesJson is null ? "" : ", \"resources\": " + resourcesJson)}} }
        ]
        """);

    private DispatchServiceOptions OptionsWithSecrets() => new()
    {
        Namespace = _options.Namespace,
        OrchestratorUrl = _options.OrchestratorUrl,
        AgentApiKeySecretName = _options.AgentApiKeySecretName,
        AgentApiKeyValue = _options.AgentApiKeyValue,
        AgentServiceAccountName = _options.AgentServiceAccountName,
        KiroPvcPool = _options.KiroPvcPool,
        OpencodeConfigSecretName = "opencode-config",
        ClaudeAuthSecretName = "claude-auth",
    };

    private static V1Container Container(V1Job job) => job.Spec.Template.Spec.Containers[0];

    private static IEnumerable<string> SecretRefs(V1Job job) =>
        Container(job).Env.Where(e => e.ValueFrom?.SecretKeyRef is not null).Select(e => e.Name);

    // F1 regression: without --mode the agent refuses to start.
    [Theory]
    [InlineData("kiro")]
    [InlineData("claude")]
    [InlineData("opencode")]
    public async Task FetchModelsAsync_JobStartsTheAgentInChatMode_WithItsTool_Spec058F1(string tool)
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(options: OptionsWithSecrets(), templateStore: AllToolsStore());

        await service.FetchModelsAsync(tool, CancellationToken.None);

        var container = Container(_fakeClient.LastCreatedJob!);
        container.Args.Should().Contain(AgentDefaults.CliModeChat);
        container.Args.Should().NotContain(a => a.StartsWith("--work-item-id", StringComparison.Ordinal));
        container.Env.Should().ContainSingle(e => e.Name == AgentDefaults.EnvAgentProviderType).Which.Value.Should().Be(tool);
        container.Env.Should().NotContain(e => e.Name == AgentDefaults.EnvChatMode);
        // Spec 058 req 2.4: the request names the same tool.
        _mockReceiver.Verify(r => r.WaitAndFetchAsync(
            _fakeClient.LastCreatedJobName!, tool, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("claude-subscription", "claude", "subscription")]
    [InlineData("claude-api-key", "claude", "apiKey")]
    [InlineData("opencode:commandcode", "opencode", null)]
    [InlineData("opencode", "opencode", null)]
    [InlineData("kiro", "kiro", null)]
    [InlineData("claude", "claude", null)]
    public void FetchTargetOf_MapsEachCredential_Spec061Req6_2(string credential, string tool, string? authMode)
    {
        var (mappedTool, mappedAuthMode) = ModelFetchJobService.FetchTargetOf(credential);

        mappedTool.Should().Be(tool);
        mappedAuthMode.Should().Be(authMode);
    }

    [Fact]
    public async Task FetchModelsAsync_NullCredential_ThrowsArgumentNullException()
    {
        var service = CreateServiceWithFakeClient();

        var act = async () => await service.FetchModelsAsync(null!, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task FetchModelsAsync_ClaudeApiKey_StartsTheClaudeJob_AndAsksForTheApiKeysList_Spec061Req6_2()
    {
        _mockReceiver
            .Setup(r => r.WaitAndFetchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Success(TwoModels));
        var service = CreateServiceWithFakeClient(options: OptionsWithSecrets(), templateStore: AllToolsStore());

        await service.FetchModelsAsync("claude-api-key", CancellationToken.None);

        var container = Container(_fakeClient.LastCreatedJob!);
        container.Env.Should().ContainSingle(e => e.Name == AgentDefaults.EnvAgentProviderType).Which.Value.Should().Be("claude");
        _mockReceiver.Verify(r => r.WaitAndFetchAsync(
            _fakeClient.LastCreatedJobName!, "claude", "apiKey", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // Req 2.3 (b): each tool's credentials, as its runs get them.
    [Fact]
    public async Task FetchModelsAsync_EachToolGetsItsOwnCredentials_Spec058Req2_3()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(options: OptionsWithSecrets(), templateStore: AllToolsStore());

        await service.FetchModelsAsync("opencode", CancellationToken.None);
        var opencode = _fakeClient.LastCreatedJob!;
        await service.FetchModelsAsync("claude", CancellationToken.None);
        var claude = _fakeClient.LastCreatedJob!;
        await service.FetchModelsAsync("kiro", CancellationToken.None);
        var kiro = _fakeClient.LastCreatedJob!;

        SecretRefs(opencode).Should().Contain("OPENCODE_CONFIG_CONTENT")
            .And.NotContain([AgentDefaults.EnvClaudeApiKey, AgentDefaults.EnvClaudeOAuthToken]);
        SecretRefs(claude).Should().Contain([AgentDefaults.EnvClaudeApiKey, AgentDefaults.EnvClaudeOAuthToken])
            .And.NotContain("OPENCODE_CONFIG_CONTENT");
        SecretRefs(kiro).Should().NotContain(
            ["OPENCODE_CONFIG_CONTENT", AgentDefaults.EnvClaudeApiKey, AgentDefaults.EnvClaudeOAuthToken]);
    }

    // Req 8.2, DD4: the fetch pod joins the caller's trace.
    [Fact]
    public async Task FetchModelsAsync_PassesTheCurrentW3CTraceParent_Spec058Req8_2()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        using (var activity = new Activity("ModelList.Update").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            await service.FetchModelsAsync("claude", CancellationToken.None);
            Container(_fakeClient.LastCreatedJob!).Env.Should()
                .ContainSingle(e => e.Name == "TRACEPARENT").Which.Value.Should().Be(activity.Id);
        }

        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            await service.FetchModelsAsync("claude", CancellationToken.None);
        }
        finally
        {
            Activity.Current = previous;
        }

        Container(_fakeClient.LastCreatedJob!).Env.Should().NotContain(e => e.Name == "TRACEPARENT");
    }

    // T6: every fetch Job gets its own derived key, whatever its tool.
    [Theory]
    [InlineData("kiro")]
    [InlineData("claude")]
    [InlineData("opencode")]
    public async Task FetchModelsAsync_CreatesThePerJobKeySecret_ForEveryTool_Spec058T6(string tool)
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        await service.FetchModelsAsync(tool, CancellationToken.None);

        var jobName = _fakeClient.LastCreatedJobName!;
        _fakeClient.CreatedSecrets.Should().ContainSingle(s => s.Metadata.Name == $"caa-key-{jobName}")
            .Which.StringData["agent-api-key"].Should().Be(AgentKeyDerivation.DeriveAgentKey("test-master-key", jobName));
    }

    // ── Spec 058: Kiro PVC under the start lock (req 2.12, DD14) ─────

    [Fact]
    public async Task FetchModelsAsync_KiroWithAnEmptyPool_FailsAtOnce_WithoutEnteringTheGate_Spec058Req2_12()
    {
        var gate = AgentStartGateFakes.NoLimitChecks(_fakeClient, _options.Namespace);
        var options = OptionsWithSecrets();
        options.KiroPvcPool = [];
        var service = CreateServiceWithFakeClient(options: options, templateStore: AllToolsStore(), gate: gate);

        var outcome = await service.FetchModelsAsync("kiro", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.NoCredentialPvc);
        outcome.Error.Should().Be(
            "No credential PVC is configured for Kiro. Add one to credentialPools.kiro (WorkDistribution:CredentialPools:Kiro).");
        gate.Entered.Should().Be(0);
        _fakeClient.CreatedJobCount.Should().Be(0);
    }

    [Fact]
    public async Task FetchModelsAsync_KiroWithEveryPvcHeld_FailsWithoutAJob_Spec058Req2_12()
    {
        _fakeClient.ConfigureRunningJobsWithPvcs(["caa-kiro-data-0", "caa-kiro-data-1"]);
        var gate = AgentStartGateFakes.NoLimitChecks(_fakeClient, _options.Namespace);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), gate: gate);

        var outcome = await service.FetchModelsAsync("kiro", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.NoCredentialPvc);
        outcome.Error.Should().Be("All Kiro credentials are in use by runs or chats. Try again when one is free.");
        _fakeClient.CreatedJobCount.Should().Be(0);
        gate.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task FetchModelsAsync_Kiro_TakesAFreePvcFromTheLease_CreatesJobAndKeyInsideIt_WaitsAfter_Spec058DD14()
    {
        var snapshot = new AgentJobSnapshot(AgentStartGateFakes.EmptySnapshot.Counts,
            new HashSet<string>(StringComparer.Ordinal) { "caa-kiro-data-0" });
        var gate = AgentStartGateFakes.NoLimitChecks(snapshot: snapshot);
        var order = new List<string>();
        _fakeClient.OnCreateJob = _ => order.Add($"job (released {gate.Disposed})");
        _fakeClient.OnCreateSecret = _ => order.Add($"key (released {gate.Disposed})");
        _mockReceiver
            .Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add($"wait (released {gate.Disposed})"))
            .ReturnsAsync(ModelFetchReceiveResult.Success(TwoModels));
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), gate: gate);

        var outcome = await service.FetchModelsAsync("kiro", CancellationToken.None);

        outcome.Error.Should().BeNull();
        _fakeClient.LastCreatedJob!.Spec.Template.Spec.Volumes
            .Should().Contain(v => v.PersistentVolumeClaim != null && v.PersistentVolumeClaim.ClaimName == "caa-kiro-data-1");
        order.Should().Equal("job (released 0)", "key (released 0)", "wait (released 1)");
        gate.Entered.Should().Be(1);
    }

    [Fact]
    public async Task FetchModelsAsync_KiroLockTimeout_IsStartLock_WithoutAJob_Spec058DD14()
    {
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), gate: AgentStartGateFakes.LockTimeout());

        var outcome = await service.FetchModelsAsync("kiro", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.StartLock);
        outcome.Error.Should().Be("The agent start lock is busy. Try again.");
        _fakeClient.CreatedJobCount.Should().Be(0);
    }

    [Fact]
    public async Task FetchModelsAsync_KiroJobsUnlistable_IsStartLock_WithoutAJob_Spec058DD14()
    {
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), gate: AgentStartGateFakes.Unavailable());

        var outcome = await service.FetchModelsAsync("kiro", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.StartLock);
        outcome.Error.Should().Be("Could not list the agent Jobs, so no model-fetch Job was started.");
        _fakeClient.CreatedJobCount.Should().Be(0);
    }

    // Req 2.10, review-1 S3: Claude and OpenCode fetches take neither the lock nor a PVC.
    [Theory]
    [InlineData("claude")]
    [InlineData("opencode")]
    public async Task FetchModelsAsync_ClaudeOrOpenCode_NeverEntersTheGate_AndMountsNoPvc_Spec058Req2_10(string tool)
    {
        SetupReceiverReturns(TwoModels, null);
        var gate = AgentStartGateFakes.NoLimitChecks(_fakeClient, _options.Namespace);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), gate: gate);

        var outcome = await service.FetchModelsAsync(tool, CancellationToken.None);

        outcome.Error.Should().BeNull();
        gate.Entered.Should().Be(0);
        (_fakeClient.LastCreatedJob!.Spec.Template.Spec.Volumes ?? [])
            .Should().NotContain(v => v.PersistentVolumeClaim != null);
    }

    // ── Spec 058: small fetch pods (req 2.13, DD14) ──────────────────

    [Fact]
    public async Task FetchModelsAsync_RequestsSmallResources_AndKeepsTheTemplateLimits_Spec058Req2_13()
    {
        SetupReceiverReturns(TwoModels, null);
        var store = AllToolsStore("""{ "requests": { "cpu": "2", "memory": "4Gi" }, "limits": { "cpu": "4", "memory": "8Gi" } }""");
        var service = CreateServiceWithFakeClient(templateStore: store);

        await service.FetchModelsAsync("claude", CancellationToken.None);

        var resources = Container(_fakeClient.LastCreatedJob!).Resources;
        resources.Requests["cpu"].ToString().Should().Be("250m");
        resources.Requests["memory"].ToString().Should().Be("512Mi");
        resources.Limits["cpu"].ToString().Should().Be("4");
        resources.Limits["memory"].ToString().Should().Be("8Gi");
    }

    [Fact]
    public async Task FetchModelsAsync_ALimitBelowTheRequest_CapsTheRequest_Spec058DD14()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore("""{ "limits": { "memory": "256Mi" } }"""));

        await service.FetchModelsAsync("opencode", CancellationToken.None);

        var resources = Container(_fakeClient.LastCreatedJob!).Resources;
        resources.Requests["memory"].ToString().Should().Be("256Mi");
        resources.Requests["cpu"].ToString().Should().Be("250m");
    }

    [Fact]
    public async Task FetchModelsAsync_TemplateWithoutResources_SetsRequestsOnly_Spec058DD14()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        await service.FetchModelsAsync("opencode", CancellationToken.None);

        var resources = Container(_fakeClient.LastCreatedJob!).Resources;
        resources.Requests.Keys.Should().BeEquivalentTo(["cpu", "memory"]);
        resources.Limits.Should().BeNull();
    }

    // ── Spec 058: wait cap (req 2.11, DV3) ───────────────────────────

    [Fact]
    public async Task FetchModelsAsync_StoredTimeoutAbove200_WaitsAtMost200_DeadlinePlus30_Spec058Req2_11()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(
            templateStore: AllToolsStore(), pollTimeoutSecondsOverride: null, storedTimeoutSeconds: 600);

        await service.FetchModelsAsync("claude", CancellationToken.None);

        _mockReceiver.Verify(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), 200, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        _fakeClient.LastCreatedJob!.Spec.ActiveDeadlineSeconds.Should().Be(230);
    }

    [Fact]
    public async Task FetchModelsAsync_TestOverride_IsUsedBelowTheCap_Spec058Req2_11()
    {
        SetupReceiverReturns(TwoModels, null);
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore(), pollTimeoutSecondsOverride: 1);

        await service.FetchModelsAsync("claude", CancellationToken.None);

        _mockReceiver.Verify(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), 1, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Spec 058: failure → reason, pod status (DD6, DD14, req 2.13) ─

    [Theory]
    [InlineData(ModelFetchFailure.NoAnswer, ModelFetchReasons.NoAnswer)]
    [InlineData(ModelFetchFailure.ToolError, ModelFetchReasons.ToolError)]
    [InlineData(ModelFetchFailure.Cancelled, ModelFetchReasons.Cancelled)]
    [InlineData(ModelFetchFailure.NotConnected, ModelFetchReasons.NotConnected)]
    public async Task FetchModelsAsync_MapsEachReceiverFailureToItsReason_AndDeletesTheJob_Spec058DD6(
        ModelFetchFailure failure, string reason)
    {
        _mockReceiver
            .Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Failed(failure, "the receiver's text"));
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("opencode", CancellationToken.None);

        outcome.Reason.Should().Be(reason);
        outcome.Error.Should().Be("the receiver's text");
        outcome.JobName.Should().Be(_fakeClient.LastCreatedJobName);
        _fakeClient.DeletedJobCount.Should().Be(1);
    }

    private void SetupNotConnected() =>
        _mockReceiver
            .Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ModelFetchReceiveResult.Failed(ModelFetchFailure.NotConnected, "did not connect"));

    private static V1Pod PodWaiting(string reason) => new()
    {
        Status = new V1PodStatus
        {
            Phase = "Pending",
            ContainerStatuses = [new V1ContainerStatus { Name = "agent", State = new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = reason } } }],
        },
    };

    [Fact]
    public async Task FetchModelsAsync_PodNotScheduled_IsNotScheduledWithTheSchedulerMessage_Spec058Req2_13()
    {
        SetupNotConnected();
        _fakeClient.Pods.Add(new V1Pod
        {
            Status = new V1PodStatus
            {
                Phase = "Pending",
                Conditions = [new V1PodCondition { Type = "PodScheduled", Status = "False", Message = "0/3 nodes are available: 3 Insufficient memory." }],
            },
        });
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("claude", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.NotScheduled);
        outcome.Error.Should().Be("The model-fetch pod could not be scheduled: 0/3 nodes are available: 3 Insufficient memory.");
        _fakeClient.LastPodSelector.Should().Be("job-name=" + _fakeClient.LastCreatedJobName);
        _fakeClient.DeletedJobCount.Should().Be(1);
    }

    [Fact]
    public async Task FetchModelsAsync_PodCannotPullItsImage_SaysSo_Spec058Req2_13()
    {
        SetupNotConnected();
        _fakeClient.Pods.Add(PodWaiting("ImagePullBackOff"));
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("claude", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.NotConnected);
        outcome.Error.Should().Be("The model-fetch pod cannot pull its image (ImagePullBackOff)");
        _fakeClient.DeletedJobCount.Should().Be(1);
    }

    [Fact]
    public async Task FetchModelsAsync_PodStillCreatingItsContainer_SaysStillStarting_Spec058N6()
    {
        SetupNotConnected();
        _fakeClient.Pods.Add(PodWaiting("ContainerCreating"));
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("claude", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.NotConnected);
        outcome.Error.Should().Be("The model-fetch pod is still starting (ContainerCreating)");
    }

    [Fact]
    public async Task FetchModelsAsync_PodListFails_KeepsTheDefaultText_Spec058DD14()
    {
        SetupNotConnected();
        _fakeClient.FailListPods = true;
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("claude", CancellationToken.None);

        outcome.Reason.Should().Be(ModelFetchReasons.NotConnected);
        outcome.Error.Should().Be("did not connect");
        _fakeClient.DeletedJobCount.Should().Be(1);
    }

    // PR review: a cancel while the pod is read ends the fetch as cancelled instead of waiting for the client timeout.
    [Fact]
    public async Task FetchModelsAsync_CancelledWhileReadingThePod_IsCancelled_Spec058S2()
    {
        SetupNotConnected();
        using var cts = new CancellationTokenSource();
        _fakeClient.OnListPods = cts.Cancel;
        var service = CreateServiceWithFakeClient(templateStore: AllToolsStore());

        var outcome = await service.FetchModelsAsync("claude", cts.Token);

        outcome.Reason.Should().Be(ModelFetchReasons.Cancelled);
        outcome.Error.Should().Be(ModelFetchJobService.CancelledText);
        _fakeClient.DeletedJobCount.Should().Be(1);
    }

    // ── Test doubles ───

    // ── Fake k8s client ─────────────────────────────────────────────

    private sealed class FakeJobClient : IKubernetesJobClient
    {
        private readonly List<V1Job> _createdJobs = [];
        private int _deletedCount;

        // Test configuration knobs
        public bool FailNextDelete { get; set; }
        public bool FailListJobs { get; set; }
        public bool FailListJobsCancelled { get; set; }
        public Exception? FailNextCreate { get; set; }
        public bool FailNextCreateCancelled { get; set; }

        // Running jobs that claim PVCs (Active >= 1)
        private List<string> _runningJobPvcs = [];
        // Completed jobs (Active = 0, Complete=True condition) — terminal, do NOT block selection
        private List<string> _inactiveJobPvcs = [];
        // Pending jobs (Active = 0, no terminal condition) — non-terminal, DO block selection
        private List<string> _pendingJobPvcs = [];

        public void ConfigureRunningJobsWithPvcs(IEnumerable<string> pvcs) =>
            _runningJobPvcs = pvcs.ToList();

        public void ConfigureInactiveJobsWithPvcs(IEnumerable<string> pvcs) =>
            _inactiveJobPvcs = pvcs.ToList();

        public void ConfigurePendingJobsWithPvcs(IEnumerable<string> pvcs) =>
            _pendingJobPvcs = pvcs.ToList();

        public int CreatedJobCount => _createdJobs.Count;
        public int DeletedJobCount => _deletedCount;
        public V1Job? LastCreatedJob => _createdJobs.LastOrDefault();
        public string? LastCreatedJobName => _createdJobs.LastOrDefault()?.Metadata?.Name;
        public IReadOnlyList<string> AllCreatedJobNames =>
            _createdJobs.Select(j => j.Metadata.Name).ToList();

        // Spec 058: call-order hooks, created Secrets and the pods ListPodsAsync answers.
        public Action<V1Job>? OnCreateJob { get; set; }
        public Action<V1Secret>? OnCreateSecret { get; set; }
        public List<V1Secret> CreatedSecrets { get; } = [];
        public List<V1Pod> Pods { get; } = [];
        public bool FailListPods { get; set; }
        public Action? OnListPods { get; set; }
        public string? LastPodSelector { get; private set; }

        public Task CreateJobAsync(V1Job job, string ns, CancellationToken ct = default)
        {
            OnCreateJob?.Invoke(job);
            if (FailNextCreateCancelled)
                throw new OperationCanceledException("Simulated cancellation during create");
            if (FailNextCreate is not null)
            {
                var ex = FailNextCreate;
                FailNextCreate = null;
                throw ex;
            }
            _createdJobs.Add(job);
            return Task.CompletedTask;
        }

        public Task DeleteJobAsync(string name, string ns, CancellationToken ct = default)
        {
            if (FailNextDelete) { FailNextDelete = false; throw new InvalidOperationException("Simulated delete failure"); }
            _deletedCount++;
            return Task.CompletedTask;
        }

        public Task<V1Job> ReadJobAsync(string name, string ns, CancellationToken ct = default)
            => Task.FromResult(new V1Job { Metadata = new V1ObjectMeta { Name = name } });

        public Task<V1JobList> ListJobsAsync(string ns, string labelSelector, CancellationToken ct = default)
        {
            if (FailListJobsCancelled) ct.ThrowIfCancellationRequested();
            if (FailListJobs) throw new InvalidOperationException("Simulated ListJobs failure");

            var jobs = new List<V1Job>();
            foreach (var pvc in _runningJobPvcs)
            {
                jobs.Add(new V1Job
                {
                    Status = new V1JobStatus { Active = 1 },
                    Spec = new V1JobSpec
                    {
                        Template = new V1PodTemplateSpec
                        {
                            Spec = new V1PodSpec
                            {
                                Volumes = [new V1Volume { Name = "kiro-cli-data",
                                    PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvc } }]
                            }
                        }
                    }
                });
            }
            foreach (var pvc in _inactiveJobPvcs)
            {
                jobs.Add(new V1Job
                {
                    Status = new V1JobStatus
                    {
                        Active = 0,
                        Succeeded = 1,
                        Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }]
                    },
                    Spec = new V1JobSpec
                    {
                        Template = new V1PodTemplateSpec
                        {
                            Spec = new V1PodSpec
                            {
                                Volumes = [new V1Volume { Name = "kiro-cli-data",
                                    PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvc } }]
                            }
                        }
                    }
                });
            }
            foreach (var pvc in _pendingJobPvcs)
            {
                jobs.Add(new V1Job
                {
                    Status = new V1JobStatus { Active = 0 }, // no Conditions — IsTerminal returns false
                    Spec = new V1JobSpec
                    {
                        Template = new V1PodTemplateSpec
                        {
                            Spec = new V1PodSpec
                            {
                                Volumes = [new V1Volume { Name = "kiro-cli-data",
                                    PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvc } }]
                            }
                        }
                    }
                });
            }
            return Task.FromResult(new V1JobList { Items = jobs });
        }

        public Task CreateSecretAsync(V1Secret secret, string ns, CancellationToken ct = default)
        {
            OnCreateSecret?.Invoke(secret);
            CreatedSecrets.Add(secret);
            return Task.CompletedTask;
        }

        public Task DeleteSecretAsync(string name, string ns, CancellationToken ct = default) => Task.CompletedTask;
        public Task<V1PodList> ListPodsAsync(string ns, string labelSelector, CancellationToken ct = default)
        {
            LastPodSelector = labelSelector;
            OnListPods?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (FailListPods) throw new InvalidOperationException("Simulated ListPods failure");
            return Task.FromResult(new V1PodList { Items = Pods.ToList() });
        }
        public Task<string> ReadPodLogTailAsync(string podName, string ns, string container, int tailLines, CancellationToken ct = default)
            => Task.FromResult(string.Empty);
    }
}
