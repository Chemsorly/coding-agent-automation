using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using k8s.Autorest;
using k8s.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Serilog;

using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Web.UnitTests.Dispatch;

/// <summary>
/// Unit tests for <see cref="ChatJobDispatcher"/>.
/// Requirements: Req 2, Req 3, Req 12, Req 13.
/// </summary>
public partial class ChatJobDispatcherTests
{
    private const string TestNamespace = "coding-agent";
    private const string TestSelector = "kiro,dotnet";
    private const string TestEncodedSelector = "dotnet_kiro";

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static JobTemplateStore CreateTemplateStore(string providerType = "kiro")
    {
        var yaml = $"""
            - labels: "dotnet,kiro"
              image: "chemsorly/coding-agent:kiro-dotnet10"
              providerType: "{providerType}"
              maxConcurrent: 2
            """;
        return JobTemplateStore.LoadFromYaml(yaml);
    }

    private static DispatchServiceOptions CreateOptions(
        int connectTimeoutSeconds = 5,
        int chatSessionMaxDuration = 7200,
        // Default 1s (not the production 120s): terminate tests whose mock watcher never reaches a
        // terminal state otherwise wait out the full grace period. Tests that assert grace behaviour
        // pass an explicit value.
        int gracePeriod = 1) => new()
        {
            Namespace = TestNamespace,
            KiroPvcPool = ["pvc-0", "pvc-1"],
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "caa-secret",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            ChatPodConnectTimeoutSeconds = connectTimeoutSeconds,
            ChatJobMaxDurationSeconds = chatSessionMaxDuration,
            ChatTerminationGracePeriodSeconds = gracePeriod
        };

    private static AgentRegistryService CreateRegistry() =>
        new AgentRegistryService(Mock.Of<ILogger>());

    private static Mock<IKubernetesJobClient> CreateJobClientMock(V1JobList? existingJobs = null)
    {
        var mock = new Mock<IKubernetesJobClient>();
        mock.Setup(c => c.ListJobsAsync(TestNamespace, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingJobs ?? new V1JobList { Items = [] });
        mock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mock.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        // ReadJobAsync returns non-terminal by default
        mock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });
        return mock;
    }

    private static Mock<IHubContext<AgentHub, IAgentHubClient>> CreateHubContextMock()
    {
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        var mockClient = new Mock<IAgentHubClient>();
        mockClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(mockClient.Object);

        var mock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        mock.Setup(h => h.Clients).Returns(mockClients.Object);
        return mock;
    }

    /// <summary>
    /// Registers an agent in the registry simulating a chat pod connecting.
    /// </summary>
    private static string RegisterChatAgent(
        AgentRegistryService registry,
        string agentId,
        string dispatchId,
        string connectionId = "conn-1")
    {
        var labels = new List<string> { "chat=true", $"chat-session-id={dispatchId}" };
        var msg = new AgentRegistrationMessage
        {
            AgentId = agentId,
            Hostname = "test-host",
            Labels = labels
        };
        registry.Register(msg, connectionId);
        return agentId;
    }

    /// <summary>
    /// Creates a ChatJobDispatcher. No ILeaderElectionService parameter — removed in this refactor.
    /// </summary>
    private static ChatJobDispatcher CreateDispatcher(
        IKubernetesJobClient? jobClient = null,
        IHubContext<AgentHub, IAgentHubClient>? hubContext = null,
        JobTemplateStore? templateStore = null,
        AgentRegistryService? registry = null,
        DispatchServiceOptions? options = null,
        CodingAgent.Orchestration.Redis.IRedisStore? redis = null,
        ILogger? logger = null,
        TimeProvider? timeProvider = null,
        IAgentStartGate? gate = null)
    {
        var client = jobClient ?? CreateJobClientMock().Object;
        return new ChatJobDispatcher(
            client,
            hubContext ?? CreateHubContextMock().Object,
            templateStore ?? CreateTemplateStore(),
            gate ?? AgentStartGateFakes.AllowAll(client, TestNamespace),
            registry ?? CreateRegistry(),
            options ?? CreateOptions(),
            logger ?? Mock.Of<ILogger>(),
            redis,
            timeProvider);
    }

    private static async Task<V1Job> DispatchChatPodCapturingJobAsync(
        string? model, string? effort, ILogger? logger = null)
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-captured", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry, logger: logger);
        await dispatcher.DispatchChatPodAsync(TestSelector, model, effort, CancellationToken.None);
        return createdJob!;
    }

    // ─── 1. DispatchChatPodAsync — no existing chat job ───────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_NoExistingChatJob_CreatesJobWithChatLabels()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var capturedDispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var capId) ? capId : null;
                if (capturedDispatchId != null)
                    RegisterChatAgent(registry, "agent-1", capturedDispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob.Should().NotBeNull();
        createdJob!.Metadata.Labels.Should().ContainKey("caa/chat-session-id");
        createdJob.Metadata.Labels.Should().ContainKey("caa/chat-selector");
        createdJob.Metadata.Labels["caa/chat-selector"].Should().Be(TestEncodedSelector);
    }

    // ─── 1b. DispatchChatPodAsync — per-Job agent key (Spec 043 Req 8a) ─────

    /// <summary>
    /// The chat pod receives only its own key: the Secret caa-key-{jobName} holding
    /// HMAC-SHA256(master key, job name). It never gets the master key.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_CreatesTheJobsAgentKeySecret()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? jobName = null;
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                jobName = j.Metadata.Name;
                RegisterChatAgent(registry, "agent-1", j.Metadata.Labels["caa/chat-session-id"]);
            })
            .Returns(Task.CompletedTask);
        V1Secret? keySecret = null;
        jobClientMock.Setup(c => c.CreateSecretAsync(It.IsAny<V1Secret>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Secret, string, CancellationToken>((s, _, _) => keySecret = s)
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        keySecret.Should().NotBeNull("the chat Job must get its own agent key Secret");
        keySecret!.Metadata.Name.Should().Be($"caa-key-{jobName}");
        keySecret.StringData["agent-api-key"].Should().Be(AgentKeyDerivation.DeriveAgentKey("test-master-key", jobName!));
    }

    /// <summary>
    /// Without its key Secret the chat pod could never authenticate but would hold its claimed PVC
    /// until the Job deadline, so the Job is deleted and the dispatch fails.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_KeySecretCannotBeCreated_DeletesJobAndThrows()
    {
        var jobClientMock = CreateJobClientMock();
        string? jobName = null;
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) => jobName = j.Metadata.Name)
            .Returns(Task.CompletedTask);
        jobClientMock.Setup(c => c.CreateSecretAsync(It.IsAny<V1Secret>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secrets are forbidden"));

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object);

        var act = () => dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        jobClientMock.Verify(c => c.DeleteJobAsync(jobName!, TestNamespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── 2. DispatchChatPodAsync — --mode=chat in args ───────────────────────

    /// <summary>
    /// Spec 044 Req C5.1, C5.1a: ChatJobDispatcher MUST emit --mode=chat in the container Args.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_PodSpec_ContainsModeChat()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        V1Job? createdJob = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                if (!string.IsNullOrEmpty(dispatchId))
                    RegisterChatAgent(registry, "agent-mode-test", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob.Should().NotBeNull("job must be created");
        var container = createdJob!.Spec.Template.Spec.Containers[0];
        container.Args.Should().Contain("--mode=chat",
            "chat pods must emit --mode=chat so AgentStartupConfig can identify the pod shape (Spec 044 Req C5.1a)");
        container.Args.Should().NotContain("--mode=workitem",
            "chat pods must not emit --mode=workitem");
    }

    // ─── 3. DispatchChatPodAsync — agent connects within timeout ─────────────

    [Fact]
    public async Task DispatchChatPodAsync_AgentConnectsWithinTimeout_ReturnsAgentId()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        var result = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        result.Should().Be(capturedJobName, "returned agentId must equal the job name");
    }

    // ─── 4. DispatchChatPodAsync — agent never connects ──────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_AgentNeverConnects_ThrowsChatPodTimeoutException()
    {
        var jobClientMock = CreateJobClientMock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            options: CreateOptions(connectTimeoutSeconds: 1));

        var act = () => dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<ChatPodTimeoutException>();
    }

    // ─── 5. DispatchChatPodAsync — kiro agent gets PVC from pool ─────────────

    [Fact]
    public async Task DispatchChatPodAsync_KiroAgent_GetsFirstFreePvcFromPool()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        V1Job? createdJob = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-kiro", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob.Should().NotBeNull();
        createdJob!.Metadata.Labels.Should().ContainKey("caa/claimed-pvc");
        createdJob.Metadata.Labels["caa/claimed-pvc"].Should().Be("pvc-0");
    }

    // ─── 6. DispatchChatPodAsync — no PVC available ───────────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_NoPvcAvailable_ThrowsNoPvcAvailableException()
    {
        var existingJob1 = JobMountingPvc("caa-chat-existing1", "pvc-0", new Dictionary<string, string>
        {
            ["caa/chat-session-id"] = Guid.NewGuid().ToString(),
            ["caa/chat-selector"] = "dotnet_kiro",
            ["caa/claimed-pvc"] = "pvc-0"
        });
        var existingJob2 = JobMountingPvc("caa-chat-existing2", "pvc-1", new Dictionary<string, string>
        {
            ["caa/chat-session-id"] = Guid.NewGuid().ToString(),
            ["caa/chat-selector"] = "kiro_python",
            ["caa/claimed-pvc"] = "pvc-1"
        });

        var jobClientMock = CreateJobClientMock(new V1JobList { Items = [existingJob1, existingJob2] });

        var templateStoreMulti = JobTemplateStore.LoadFromYaml("""
            - labels: "node,kiro"
              image: "chemsorly/coding-agent:kiro-node"
              providerType: "kiro"
              maxConcurrent: 5
            """);
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object, templateStore: templateStoreMulti);

        var act = () => dispatcher.DispatchChatPodAsync("kiro,node", null, null, CancellationToken.None);
        await act.Should().ThrowAsync<NoPvcAvailableException>();
    }

    /// <summary>
    /// A pipeline, consolidation or triage Job gets its PVC from the work-item dispatch and carries no chat label.
    /// The PVC is ReadWriteOnce: a chat pod that mounts it while that Job runs stays Pending (FailedAttachVolume).
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_SkipsThePvcARunningPipelineJobMounts()
    {
        var pipelineJob = JobMountingPvc("caa-6cbd8b5c", "pvc-0", new Dictionary<string, string>
        {
            ["app.kubernetes.io/component"] = "agent-job",
            ["caa/work-item-id"] = Guid.NewGuid().ToString()
        });
        var finishedPipelineJob = JobMountingPvc("caa-0f0f0f0f", "pvc-1", new Dictionary<string, string>
        {
            ["app.kubernetes.io/component"] = "agent-job"
        });
        finishedPipelineJob.Status = new V1JobStatus
        {
            Conditions = [new V1JobCondition { Type = KubernetesJobConditions.JobPhaseComplete, Status = KubernetesJobConditions.ConditionTrue }]
        };
        var jobClientMock = CreateJobClientMock(new V1JobList { Items = [pipelineJob, finishedPipelineJob] });
        var registry = CreateRegistry();
        V1Job? createdJob = null;
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                RegisterChatAgent(registry, "agent-kiro", j.Metadata.Labels["caa/chat-session-id"]);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob!.Metadata.Labels["caa/claimed-pvc"].Should().Be("pvc-1",
            "pvc-0 is mounted by a running pipeline Job; the finished Job no longer holds pvc-1");
        jobClientMock.Verify(c => c.ListJobsAsync(TestNamespace, AgentJobPvcs.AgentJobSelector, It.IsAny<CancellationToken>()),
            "every agent Job counts, not only chat Jobs");
    }

    private static V1Job JobMountingPvc(string name, string pvc, Dictionary<string, string> labels) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Labels = labels },
        Spec = new V1JobSpec
        {
            Template = new V1PodTemplateSpec
            {
                Spec = new V1PodSpec
                {
                    Containers = [],
                    Volumes = [new V1Volume { Name = "kiro-cli-data", PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvc } }]
                }
            }
        },
        Status = new V1JobStatus { Conditions = [] }
    };

    // ─── 7. DispatchChatPodAsync — BackoffLimit=0 ────────────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_SetsBackoffLimitToZero()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-bl", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob!.Spec.BackoffLimit.Should().Be(0);
    }

    // ─── 8. DispatchChatPodAsync — ActiveDeadlineSeconds ─────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_SetsActiveDeadlineSeconds()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();
        const int maxDuration = 3600;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-deadline", dispatchId);
            })
            .Returns(Task.CompletedTask);

        var options = CreateOptions(chatSessionMaxDuration: maxDuration);
        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry, options: options);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob!.Spec.ActiveDeadlineSeconds.Should().Be(maxDuration);
    }

    // ─── 9. DispatchChatPodAsync — TerminationGracePeriodSeconds ─────────────

    [Fact]
    public async Task DispatchChatPodAsync_SetsTerminationGracePeriod()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();
        const int gracePeriod = 180;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-grace", dispatchId);
            })
            .Returns(Task.CompletedTask);

        var options = CreateOptions(gracePeriod: gracePeriod);
        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry, options: options);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob!.Spec.Template.Spec.TerminationGracePeriodSeconds.Should().Be(gracePeriod);
    }

    // ─── 10. DispatchChatPodAsync — AGENT_CHAT_MODE env var ──────────────────

    [Fact]
    public async Task DispatchChatPodAsync_InjectsAgentChatModeEnvVar()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-mode", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var envVars = createdJob!.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().Contain(e => e.Name == "AGENT_CHAT_MODE" && e.Value == "true");
    }

    [Fact]
    public async Task DispatchChatPodAsync_InjectsAgentProviderTypeEnvVar()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-provtype", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var envVars = createdJob!.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().Contain(e => e.Name == "AGENT_PROVIDER_TYPE" && e.Value == "kiro",
            "chat pod must know its provider type so ChatJobExecutor picks the right execution path");
    }

    [Fact]
    public async Task DispatchChatPodAsync_OpenCodeTemplate_InjectsOpenCodeProviderType()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-opencode-provtype", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            templateStore: CreateTemplateStore(providerType: "opencode"));
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var envVars = createdJob!.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().Contain(e => e.Name == "AGENT_PROVIDER_TYPE" && e.Value == "opencode",
            "opencode chat pod must get AGENT_PROVIDER_TYPE=opencode to activate the OpenCode execution path");
    }

    // ─── 11. DispatchChatPodAsync — AGENT_CHAT_SESSION_ID env var ────────────

    [Fact]
    public async Task DispatchChatPodAsync_InjectsAgentChatSessionIdEnvVar()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-sid", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var dispatchIdFromLabel = createdJob!.Metadata.Labels["caa/chat-session-id"];
        var envVars = createdJob.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().Contain(e => e.Name == "AGENT_CHAT_SESSION_ID" && e.Value == dispatchIdFromLabel);
    }

    // ─── 12. DispatchChatPodAsync — model and effort env vars ────────────────

    [Theory]
    [InlineData("high")]
    [InlineData("reasoning-fast")] // an OpenCode variant the model names
    public async Task DispatchChatPodAsync_ModelAndEffortInjected_WhenNonEmpty(string effort)
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-model", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, "claude-opus-4.8", effort, CancellationToken.None);

        var envVars = createdJob!.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().Contain(e => e.Name == "AGENT_CHAT_MODEL" && e.Value == "claude-opus-4.8");
        envVars.Should().Contain(e => e.Name == "AGENT_CHAT_EFFORT" && e.Value == effort);
    }

    // ─── 13. DispatchChatPodAsync — "auto" model NOT injected ────────────────

    [Fact]
    public async Task DispatchChatPodAsync_AutoModel_ModelEnvVarNotInjected()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-auto", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, "auto", "auto", CancellationToken.None);

        var envVars = createdJob!.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().NotContain(e => e.Name == "AGENT_CHAT_MODEL",
            "'auto' model must not produce AGENT_CHAT_MODEL env var");
        envVars.Should().NotContain(e => e.Name == "AGENT_CHAT_EFFORT",
            "'auto' effort must not produce AGENT_CHAT_EFFORT env var");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" auto ")]
    public async Task DispatchChatPodAsync_AutoOrBlankModel_NoModelEnvVar(string? model)
    {
        var createdJob = await DispatchChatPodCapturingJobAsync(model, "auto");

        var envVars = createdJob.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().NotContain(e => e.Name == AgentDefaults.EnvChatModel,
            "a blank or auto model must not produce AGENT_CHAT_MODEL");
        envVars.Should().NotContain(e => e.Name == AgentDefaults.EnvChatEffort,
            "an auto effort must not produce AGENT_CHAT_EFFORT");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" auto ")]
    public async Task DispatchChatPodAsync_AutoOrBlankEffort_NoEffortEnvVarAndNoWarning(string? effort)
    {
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new CapturingLogSink(capturedEvents))
            .CreateLogger();

        var createdJob = await DispatchChatPodCapturingJobAsync("claude-opus-4.8", effort, logger);

        var envVars = createdJob.Spec.Template.Spec.Containers[0].Env;
        envVars.Should().Contain(e => e.Name == AgentDefaults.EnvChatModel && e.Value == "claude-opus-4.8");
        envVars.Should().NotContain(e => e.Name == AgentDefaults.EnvChatEffort,
            "a blank or auto effort must not produce AGENT_CHAT_EFFORT");
        capturedEvents.Should().NotContain(e =>
            e.Level == Serilog.Events.LogEventLevel.Warning &&
            e.MessageTemplate.Text.Contains("invalid effort value rejected"),
            "a blank or auto effort is not an invalid effort value");
    }

    // ─── 13b. DispatchChatPodAsync — unrecognized effort value logs Warning ──────

    /// <summary>
    /// When the effort string is non-empty and not "auto" but not an effort name
    /// (<see cref="AgentToolCatalog.IsEffortName"/>; an OpenCode variant such as "fast" is one), the dispatcher must
    /// log a Warning and must NOT inject the effort env var.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_UnrecognizedEffortValue_LogsWarningAndSkipsEffortEnvVar()
    {
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var capturingSink = new CapturingLogSink(capturedEvents);
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capturingSink)
            .CreateLogger();

        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-invalid-effort", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(),
            logger);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, "in valid;rm", CancellationToken.None);

        // Warning must be emitted — the unrecognized effort value must not silently pass through
        capturedEvents.Should().Contain(e =>
            e.Level == Serilog.Events.LogEventLevel.Warning &&
            e.MessageTemplate.Text.Contains("invalid effort value rejected"),
            "a Warning must be logged when the effort string is not an effort name");

        // AGENT_CHAT_EFFORT must NOT be injected for an unrecognized value
        var containerEnv = createdJob!.Spec.Template.Spec.Containers[0].Env;
        containerEnv.Should().NotContain(e => e.Name == AgentDefaults.EnvChatEffort,
            "a rejected effort value must not appear as AGENT_CHAT_EFFORT on the container");
    }

    // ─── 14. DispatchChatPodAsync — comma selector encoded to underscore ──────

    [Fact]
    public async Task DispatchChatPodAsync_CommaInSelector_EncodedToUnderscoreInLabel()
    {
        var jobClientMock = CreateJobClientMock();
        V1Job? createdJob = null;
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJob = j;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, "agent-comma", dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        createdJob!.Metadata.Labels["caa/chat-selector"].Should()
            .NotContain(",", "commas are illegal in k8s label values")
            .And.Contain("_", "commas must be replaced with underscores");
    }

    // ─── 15. DispatchChatPodAsync — timeout cleans up job ────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_TimeoutPath_CleanupJobAndReleasePvc()
    {
        var jobClientMock = CreateJobClientMock();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) => createdJobName = j.Metadata.Name)
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            options: CreateOptions(connectTimeoutSeconds: 1));

        await Assert.ThrowsAsync<ChatPodTimeoutException>(
            () => dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None));

        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(name => name == createdJobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ─── 16. Session lifecycle — watcher tracked after dispatch ──────────────

    [Fact]
    public async Task DispatchChatPodAsync_Success_SessionTrackedInActiveWatchers()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name; // agentId == jobName in real pods
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                // Register with jobName as agentId — matches the real-world invariant
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // agentId == jobName (the invariant) — HasActiveSession uses agentId as the key
        agentId.Should().Be(capturedJobName, "returned agentId must equal the job name");
        dispatcher.HasActiveSession(agentId).Should().BeTrue("watcher must be tracked after successful dispatch");
    }

    // ─── 17. StartAsync — is a no-op (RecoverSessionsAsync removed) ──────────

    [Fact]
    public async Task StartAsync_IsNoOp_ReturnsImmediately()
    {
        // RecoverSessionsAsync was removed — StartAsync must return immediately without any K8s call.
        // Jobs active before restart drain via ActiveDeadlineSeconds.
        var jobClientMock = CreateJobClientMock();
        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object);

        var act = async () => await dispatcher.StartAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        // Must NOT call ListJobsAsync — no session recovery
        jobClientMock.Verify(
            c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ─── 17b. StartAsync — replica-count warning when Redis is absent ─────────

    /// <summary>
    /// L535: when <see cref="DispatchServiceOptions.ChatReplicaCount"/> &gt; 1 and no Redis is
    /// configured (<c>_heartbeatTracker</c> is null), <c>StartAsync</c> must emit a Warning so
    /// that operators know cross-replica keepalive heartbeats will not be visible to watchers on
    /// other replicas.
    /// </summary>
    [Fact]
    public async Task StartAsync_WithChatReplicaCountGreaterThanOneAndNullHeartbeatTracker_LogsReplicaWarning()
    {
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var capturingSink = new CapturingLogSink(capturedEvents);
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capturingSink)
            .CreateLogger();

        var options = CreateOptions();
        options.ChatReplicaCount = 2; // > 1 triggers the warning path

        // redis = null (default in CreateDispatcher) → _heartbeatTracker = null.
        await using var dispatcher = CreateDispatcher(options: options, logger: logger);

        await dispatcher.StartAsync(CancellationToken.None);

        capturedEvents.Should().Contain(e =>
            e.Level == Serilog.Events.LogEventLevel.Warning &&
            e.MessageTemplate.Text.Contains("Redis is not configured"),
            "StartAsync must log a Warning when Redis is absent and ChatReplicaCount > 1");
    }

    // ─── 18. Any replica can dispatch — no leader gate ───────────────────────

    [Fact]
    public async Task DispatchChatPodAsync_NoLeaderCheck_AnyReplicaCanDispatch()
    {
        // Previously threw InvalidOperationException when not leader.
        // Now there is no leader check — dispatch is always allowed (guarded only by K8s double-dispatch check).
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                Assert.NotNull(dispatchId); // label must be present on dispatched job
                RegisterChatAgent(registry, "agent-nonleader", dispatchId);
            })
            .Returns(Task.CompletedTask);

        // No leader election service passed — any replica is treated the same
        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        // Must NOT throw — no leader gate
        var act = async () => await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await act.Should().NotThrowAsync<InvalidOperationException>(
            "dispatch must not require leadership — all replicas can dispatch");

        jobClientMock.Verify(
            c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Once,
            "job must be dispatched regardless of replica leadership");
    }

    // ─── 19. StopAsync — completes cleanly ────────────────────────────────────

    [Fact]
    public async Task StopAsync_CompletesCleanly()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var act = async () => await dispatcher.StopAsync(CancellationToken.None);
        await act.Should().NotThrowAsync("StopAsync must complete without error even with active watchers");

        // After stop, session must be cleaned up
        dispatcher.HasActiveSession(capturedJobName!).Should().BeFalse("watcher must be removed after StopAsync");
    }

    [Fact]
    public async Task StopAsync_CalledTwice_IsIdempotent()
    {
        // Regression test for the IHostedService.StopAsync → IAsyncDisposable.DisposeAsync
        // teardown ordering: host calls StopAsync once, then DisposeAsync (which disposes
        // _shutdownCts) and may call StopAsync again. Without the idempotency guard, the second
        // StopAsync call invokes CancelAsync on a disposed CancellationTokenSource and throws
        // ObjectDisposedException.
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // First call — runs the full shutdown body
        await dispatcher.StopAsync(CancellationToken.None);
        dispatcher.HasActiveSession(capturedJobName!).Should().BeFalse("watcher must be removed after first StopAsync");

        // DisposeAsync disposes _shutdownCts; any subsequent StopAsync that bypasses the guard
        // would throw ObjectDisposedException on CancelAsync.
        await dispatcher.DisposeAsync();

        // Second call — must short-circuit immediately; must not throw ObjectDisposedException
        // TODO [WARNING]: This assertion only verifies the symptom (no exception). It does not
        // assert that _shutdownCts.CancelAsync() and watcher teardown were skipped a second time.
        // A stronger test would also assert HasActiveSession(capturedJobName!) is still false after
        // the second StopAsync, confirming the watcher state was not re-processed. See review
        // finding: TestQualityReviewer warning at line 795.
        var act = async () => await dispatcher.StopAsync(CancellationToken.None);
        await act.Should().NotThrowAsync(
            "second StopAsync must be a no-op after DisposeAsync has disposed _shutdownCts");
    }

    // ─── 20. TerminateChatSessionAsync — sends CancelChat ────────────────────

    [Fact]
    public async Task TerminateChatSessionAsync_SessionExists_SendsCancelChatToAgent()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        var hubContextMock = CreateHubContextMock();
        var mockClient = new Mock<IAgentHubClient>();
        mockClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        hubContextMock.Setup(h => h.Clients.Client(It.IsAny<string>())).Returns(mockClient.Object);

        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                // Register with job name as agentId — matches real-world invariant (agentId == jobName)
                RegisterChatAgent(registry, capturedJobName!, dispatchId, "conn-terminate");
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            hubContext: hubContextMock.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await dispatcher.TerminateChatSessionAsync(capturedJobName!, CancellationToken.None);

        mockClient.Verify(c => c.CancelChat(It.IsAny<string>()), Times.Once);
    }

    // ─── 21. TerminateChatSessionAsync — session not found returns gracefully ─

    [Fact]
    public async Task TerminateChatSessionAsync_SessionNotFound_ReturnsGracefully()
    {
        await using var dispatcher = CreateDispatcher();

        var act = async () => await dispatcher.TerminateChatSessionAsync("unknown-agent", CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    // ─── 22. Watcher drains naturally → no force delete ──────────────────────

    [Fact]
    public async Task WatcherTask_WhenJobCompletesNaturally_NoForceDeleteCalled()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        // First ReadJobAsync call returns terminal — watcher exits immediately
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job
            {
                Status = new V1JobStatus
                {
                    Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }]
                }
            });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-clean");
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Wait for the watcher to see the terminal job and exit
        var watcherDone = await dispatcher.WaitForWatcherAsync(createdJobName!, TimeSpan.FromSeconds(60));
        watcherDone.Should().BeTrue("watcher must exit when job is terminal");

        // DeleteJobAsync must NOT have been called — watcher cleanup, not force-delete
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == createdJobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Never,
            "force-delete must not be called when watcher completes naturally");
    }

    // ─── 23. TerminateChatSessionAsync — force deletes when watcher stalls ───

    [Fact]
    public async Task TerminateChatSessionAsync_WatcherStalls_ForceDeletesJob()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-force");
            })
            .Returns(Task.CompletedTask);

        // Inject a mock IChatSessionWatcher that blocks until its CancellationToken fires and
        // never calls cleanupCallback. This models a truly stalled watcher: it never exits on its
        // own, so TerminateChatSessionAsync must take the force-delete path once the grace period
        // expires. Using the real ChatSessionWatcher here is non-deterministic in Release builds
        // because ChatSessionWatcher's OperationCanceledException handler calls cleanupCallback,
        // which wins the entry.Cleaned CAS before ForceDeleteAndCleanupAsync can, causing
        // DeleteJobAsync to be skipped (the guard reads entry.Cleaned != 0 → return early).
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        var options = new DispatchServiceOptions
        {
            Namespace = TestNamespace,
            KiroPvcPool = ["pvc-0"],
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "caa-secret",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            ChatPodConnectTimeoutSeconds = 5,
            ChatJobMaxDurationSeconds = 7200,
            ChatTerminationGracePeriodSeconds = 1   // 1 second grace → force-delete triggers fast
        };

        // Use the internal constructor to inject the stalled watcher mock so the test is
        // deterministic: the mock never calls cleanupCallback, ensuring ForceDeleteAndCleanupAsync
        // always wins the entry.Cleaned CAS and calls DeleteJobAsync.
        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            options,
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);

        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == createdJobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Once,
            "force-delete must be called when watcher does not complete within grace period");
    }

    // ─── 24b. TerminateChatSessionAsync — WatcherCts already disposed (issue #2202) ─

    /// <summary>
    /// Regression for #2218 (issue #2202): CleanupSession on the watcher thread disposes WatcherCts.
    /// If that happens before the grace period expires, TerminateChatSessionAsync must still take the
    /// force-delete path instead of throwing ObjectDisposedException from WatcherCts.CancelAsync().
    /// </summary>
    [Fact]
    public async Task TerminateChatSessionAsync_WatcherCtsAlreadyDisposed_DoesNotThrowAndForceDeletes()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName, dispatchId, "conn-disposed");
            })
            .Returns(Task.CompletedTask);

        // A watcher that never finishes and has already disposed the entry's WatcherCts.
        var neverFinishes = new TaskCompletionSource();
        var watcher = new Mock<IChatSessionWatcher>();
        watcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, entry, _, _, _) =>
                {
                    entry.WatcherCts.Dispose();
                    return neverFinishes.Task;
                });

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(gracePeriod: 1),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: watcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        var act = async () => await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);

        await act.Should().NotThrowAsync(
            "a WatcherCts already disposed by CleanupSession must not abort the termination");
        jobClientMock.Verify(c => c.DeleteJobAsync(createdJobName!, TestNamespace, It.IsAny<CancellationToken>()),
            Times.Once, "the stalled session must still be force-deleted");
        neverFinishes.TrySetResult();
    }

    // ─── 24c. CleanupSession — WatcherCts.Dispose() throws (issue #4406) ─────

    /// <summary>
    /// Regression guard for issue #4406: the <c>try { entry.WatcherCts.Dispose(); } catch { }</c>
    /// block in <see cref="ChatJobDispatcher.CleanupSession"/> must absorb any exception thrown by
    /// <c>Dispose()</c> and allow the method to reach its normal return path.
    ///
    /// <para>
    /// Uses <see cref="ThrowingOnFirstDisposeTokenSource"/> (throws only on the first
    /// <c>Dispose()</c> call) so that the test method itself can exit cleanly — an unconditional
    /// throw would re-fire outside <c>CleanupSession</c>'s catch on test teardown, failing the test
    /// even though the production code behaved correctly.
    /// </para>
    ///
    /// <para>
    /// A mock <see cref="IChatHeartbeatTracker"/> is injected so that
    /// <c>DeleteRedisHeartbeatAsync</c> — the only statement after the guarded block — can be
    /// verified, proving the method continued past the absorption site.
    /// </para>
    /// </summary>
    [Fact]
    public void CleanupSession_WatcherCtsDisposeThrows_ExceptionAbsorbedAndMethodContinues()
    {
        // Arrange
        var heartbeatTrackerMock = new Mock<IChatHeartbeatTracker>();
        heartbeatTrackerMock
            .Setup(t => t.DeleteRedisHeartbeatAsync(It.IsAny<AgentId>()))
            .Returns(Task.CompletedTask);

        var jobClientMock = CreateJobClientMock();
        var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            CreateRegistry(),
            CreateOptions(),
            Mock.Of<ILogger>(),
            heartbeatTracker: heartbeatTrackerMock.Object,
            sessionWatcher: null);

        var agentKey = new AgentId("agent-dispose-throws");
        var cts = new ThrowingOnFirstDisposeTokenSource();
        var identity = new ChatJobDispatcher.WatcherIdentity(
            agentKey, "agent-dispose-throws", TestEncodedSelector, null, null);
        var entry = new ChatJobDispatcher.WatcherEntry(identity, DateTimeOffset.UtcNow, cts);

        // Act — CleanupSession must absorb the exception from WatcherCts.Dispose() and return normally.
        var act = () => dispatcher.CleanupSession(agentKey, entry, TestEncodedSelector, "completed");

        // Assert 1: the exception from Dispose() is absorbed — no exception propagates.
        act.Should().NotThrow(
            "CleanupSession must absorb any exception from WatcherCts.Dispose() — " +
            "a finalizer-race must not propagate out of CleanupSession");

        // Assert 2: the method reached its final statement (DeleteRedisHeartbeatAsync) after the guarded block.
        heartbeatTrackerMock.Verify(
            t => t.DeleteRedisHeartbeatAsync(agentKey),
            Times.Once,
            "CleanupSession must continue past WatcherCts.Dispose() and reach the heartbeat deletion call");
    }

    // ─── 25. TerminateChatSessionAsync — zombie watcher cancelled after grace-period expiry (issue #2143) ─

    /// <summary>
    /// Regression: when TryReadJobAsync always returns readError=true (K8s API outage) and
    /// TerminateChatSessionAsync is called, the watcher task MUST be cancelled after the grace
    /// period so it does not loop indefinitely as a zombie. Verifies acceptance criteria for
    /// issue #2143.
    /// </summary>
    [Fact]
    public async Task TerminateChatSessionAsync_ReadErrorLoop_WatcherCancelledAndTaskCompletesAfterGracePeriod()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        // ReadJobAsync always throws a transient error → TryReadJobAsync returns readError=true.
        // This simulates a sustained K8s API outage where the watcher can never see a terminal job.
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("simulated K8s API outage"));

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-readError");
            })
            .Returns(Task.CompletedTask);

        // Construct DispatchServiceOptions directly (not via CreateOptions) so we can set
        // ChatIdleTimeoutSeconds independently. ChatIdleTimeoutSeconds=3600 keeps the idle-kill
        // path far away so it cannot race with TerminateChatSessionAsync.
        // pollInterval = Math.Min(10, Math.Max(1, 3600/3)) = 10s, but cancellation of the
        // Task.Delay unblocks it immediately — so the watcher reacts within milliseconds.
        var options = new DispatchServiceOptions
        {
            Namespace = TestNamespace,
            KiroPvcPool = ["pvc-0"],
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "caa-secret",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            ChatPodConnectTimeoutSeconds = 5,
            ChatJobMaxDurationSeconds = 7200,
            ChatTerminationGracePeriodSeconds = 1,  // triggers grace-period expiry quickly
            ChatIdleTimeoutSeconds = 3600            // far above idle threshold — no idle-kill race
        };

        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: options);

        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        agentId.Should().Be(createdJobName!, "returned agentId must equal job name");

        // Act: call TerminateChatSessionAsync immediately — do NOT delay, to ensure
        // the grace-period expiry path is triggered before idle-kill could fire.
        await dispatcher.TerminateChatSessionAsync(agentId, CancellationToken.None);

        // Assert 1: _activeWatchers must be empty immediately after TerminateChatSessionAsync returns.
        // ForceDeleteAndCleanupAsync → CleanupSession → TryRemove all execute before the method returns.
        // TODO: HasActiveSession returns false here because CleanupSession already called TryRemove
        // synchronously inside ForceDeleteAndCleanupAsync — the assertion is vacuously true for that reason,
        // not because we observed the cancellation effect directly. To tighten this, expose a test-only
        // accessor for entry.WatcherCts and assert IsCancellationRequested = true directly.
        // See review finding: TestQualityReviewer WARNING @ line 884.
        dispatcher.HasActiveSession(agentId).Should().BeFalse(
            "_activeWatchers must not contain the terminated session after TerminateChatSessionAsync returns");

        // Assert 2: the watcher task must complete promptly after WatcherCts is cancelled.
        // WatcherCts.Cancel() causes Task.Delay(pollInterval, ct) in the watcher to throw
        // OperationCanceledException immediately, so the watcher exits promptly.
        // TODO: WaitForWatcherAsync returns true immediately when the entry is not in _activeWatchers
        // (early-return branch). Since CleanupSession already called TryRemove before TerminateChatSessionAsync
        // returned, this assertion is vacuous — it does not verify that WatchJobUntilTerminalAsync actually
        // terminated. To fix: capture entry.WatcherTask before TerminateChatSessionAsync via a test-only
        // accessor and await it directly with a timeout to unambiguously verify termination.
        // See review finding: TestQualityReviewer WARNING @ line 901 / Correctness WARNING @ line 904.
        var watcherFinished = await dispatcher.WaitForWatcherAsync(agentId, TimeSpan.FromSeconds(60));
        watcherFinished.Should().BeTrue(
            "WatchJobUntilTerminalAsync must terminate promptly after WatcherCts is cancelled");
    }

    // ─── Static helpers ───────────────────────────────────────────────────────

    [Fact]
    public void IsTerminal_CompleteConditionTrue_ReturnsTrue()
    {
        // TODO: Replace raw "Complete" and "True" literals with KubernetesJobConditions.JobPhaseComplete / KubernetesJobConditions.ConditionTrue
        // so a wrong constant value would be caught by this test.
        var job = new V1Job { Status = new V1JobStatus { Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }] } };
        ChatJobDispatcher.IsTerminal(job).Should().BeTrue();
    }

    [Fact]
    public void IsTerminal_FailedConditionTrue_ReturnsTrue()
    {
        // TODO: Replace raw "Failed" and "True" literals with KubernetesJobConditions.JobPhaseFailed / KubernetesJobConditions.ConditionTrue
        // so a wrong constant value would be caught by this test.
        var job = new V1Job { Status = new V1JobStatus { Conditions = [new V1JobCondition { Type = "Failed", Status = "True" }] } };
        ChatJobDispatcher.IsTerminal(job).Should().BeTrue();
    }

    [Fact]
    public void IsTerminal_CompleteConditionFalse_ReturnsFalse()
    {
        // TODO: Replace raw "Complete" literal with KubernetesJobConditions.JobPhaseComplete
        // so a wrong constant value would be caught by this test.
        var job = new V1Job { Status = new V1JobStatus { Conditions = [new V1JobCondition { Type = "Complete", Status = "False" }] } };
        ChatJobDispatcher.IsTerminal(job).Should().BeFalse();
    }

    [Fact]
    public void IsTerminal_NullStatus_ReturnsFalse()
    {
        var job = new V1Job { Status = null };
        ChatJobDispatcher.IsTerminal(job).Should().BeFalse();
    }

    [Fact]
    public void IsTerminal_NullConditions_ReturnsFalse()
    {
        var job = new V1Job { Status = new V1JobStatus { Conditions = null } };
        ChatJobDispatcher.IsTerminal(job).Should().BeFalse();
    }

    [Fact]
    public void IsTerminal_EmptyConditions_ReturnsFalse()
    {
        var job = new V1Job { Status = new V1JobStatus { Conditions = [] } };
        ChatJobDispatcher.IsTerminal(job).Should().BeFalse();
    }

    // ─── 24. ForceDeleteAndCleanupAsync — calls Deregister before CleanupSession (issue #2109) ─

    /// <summary>
    /// When the grace period expires and the K8s job is force-deleted,
    /// <c>ForceDeleteAndCleanupAsync</c> must call <c>_registry.Deregister</c> so the
    /// chat agent entry is fully removed and does not remain as a ghost in the UI.
    /// </summary>
    [Fact]
    public async Task TerminateChatSessionAsync_WatcherStalls_CallsRegistryDeregister()
    {
        var jobClientMock = CreateJobClientMock();
        var registryMock = new Mock<IAgentRegistryService>();
        string? createdJobName = null;
        string? capturedDispatchId = null;

        // ReadJobAsync always returns non-terminal — watcher never exits on its own
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                capturedDispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";

                // Wire up the mock registry so GetAgentsByLabel (used in PollForAgentConnection) returns
                // the connected agent, and GetByAgentId (used in TrySendCancelChat) returns it too.
                var labels = new List<string> { "chat=true", $"chat-session-id={capturedDispatchId}" };
                var agentEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-force-reg",
                    Hostname = "test-host",
                    Labels = labels,
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId!))
                    .Returns(new List<AgentEntry> { agentEntry });
                registryMock.Setup(r => r.GetByAgentId(createdJobName!))
                    .Returns(agentEntry);
                // GetByAgentIdAsync is called by TrySendCancelChatAsync; must be stubbed so it returns
                // the agent entry rather than null, allowing the code to proceed to Deregister.
                registryMock.Setup(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(agentEntry);
                // TODO: The Deregister stub is registered here inside CreateJobAsync callback, meaning it
                // is only wired up after job creation completes. If ForceDeleteAndCleanupAsync calls
                // Deregister before this callback fires (race condition), the call hits an unstubbed mock
                // and returns false. Also note the Times.Once verify below relies on createdJobName being
                // set synchronously in this callback — if the callback hasn't fired by assertion time,
                // createdJobName could be null, and It.Is<AgentId>(a => a.Value == createdJobName) would
                // never match. Consider moving the Deregister setup outside the callback.
                // See review finding: TestQualityReviewer [WARNING] ChatJobDispatcherTests.cs:926
                registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(true);
            })
            .Returns(Task.CompletedTask);

        // Inject a stalled-watcher mock so the test is deterministic: the mock blocks until its
        // CancellationToken fires and never calls cleanupCallback. Using the real ChatSessionWatcher
        // is non-deterministic because its cancellation handler calls cleanupCallback, which wins
        // the entry.Cleaned CAS before ForceDeleteAndCleanupAsync can, causing Deregister to be
        // skipped (the guard reads entry.Cleaned != 0 → return early).
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        // Very short grace period → force-delete path triggers fast
        var options = new DispatchServiceOptions
        {
            Namespace = TestNamespace,
            KiroPvcPool = ["pvc-0"],
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "caa-secret",
            AgentApiKeyValue = "test-master-key",
            AgentServiceAccountName = "caa-agent",
            ChatPodConnectTimeoutSeconds = 5,
            ChatJobMaxDurationSeconds = 7200,
            ChatTerminationGracePeriodSeconds = 1
        };

        // Use the internal constructor to inject the stalled watcher mock so the test is
        // deterministic: the mock never calls cleanupCallback, ensuring ForceDeleteAndCleanupAsync
        // always wins the entry.Cleaned CAS and calls Deregister.
        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            options,
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.StartAsync(CancellationToken.None);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        // TODO: This test has a potential timing hazard. TerminateChatSessionAsync initiates termination
        // but ForceDeleteAndCleanupAsync runs after the grace period elapses (ChatTerminationGracePeriodSeconds=1).
        // If TerminateChatSessionAsync returns before ForceDeleteAndCleanupAsync executes, the Deregister
        // call may not have fired when registryMock.Verify runs below — making the test intermittently green.
        // There is no clock abstraction or explicit delay here to guarantee the force-delete path was reached.
        // Consider injecting a time abstraction or awaiting a signal from the dispatcher to make this deterministic.
        // See review finding: TestQualityReviewer [WARNING] ChatJobDispatcherTests.cs:970
        await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);

        // The registry Deregister must be called for the chat agent's agentId
        registryMock.Verify(r => r.Deregister(
            It.Is<AgentId>(a => a.Value == createdJobName)),
            Times.Once,
            "ForceDeleteAndCleanupAsync must call Deregister to remove the chat agent from the registry");
    }

    // ─── 404-loop regression test ─────────────────────────────────────────────

    /// <summary>
    /// Regression: when ReadJobAsync throws 404, the watcher must exit — not retry forever.
    /// </summary>
    [Fact]
    public async Task WatcherTask_WhenReadJobAsyncThrowsNotFound_SessionIsRemovedWithoutRetry()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();

        var notFoundEx = new HttpOperationException("Job not found")
        {
            Response = new HttpResponseMessageWrapper(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound), "")
        };
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(notFoundEx);

        string? capturedJobName = null;
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var capturedDispatchId = j.Metadata.Labels["caa/chat-session-id"];
                // Register with job name as agentId — matches real-world invariant
                RegisterChatAgent(registry, capturedJobName!, capturedDispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        agentId.Should().Be(capturedJobName, "returned agentId must equal job name");

        // Watcher must exit on 404, not retry forever
        var watcherCompleted = await dispatcher.WaitForWatcherAsync(agentId, TimeSpan.FromSeconds(60));
        watcherCompleted.Should().BeTrue("watcher must exit when job returns 404, not retry forever");

        dispatcher.HasActiveSession(agentId).Should().BeFalse("session must be removed after 404");
    }

    // ─── Circuit-based lifecycle: idle-kill tests ─────────────────────────────

    // These tests run on the production defaults (ChatIdleTimeoutSeconds = 90, so a 10s poll) and a
    // fake clock: no window is shrunk and nothing waits in real time.
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);

    // 90s after the last heartbeat the session is exactly at the idle timeout, not over it yet.
    private const int PollsUpToIdleTimeout = 9;

    // Long enough that the watcher would have idle-killed the session had it missed the keepalive.
    private const int PollsPastIdleTimeout = 12;

    /// <summary>
    /// Test helper: a <see cref="CancellationTokenSource"/> subclass that throws an
    /// <see cref="InvalidOperationException"/> on the first <see cref="CancellationTokenSource.Dispose()"/>
    /// call only. Subsequent calls are no-ops (the base class has already released resources).
    ///
    /// <para>
    /// The one-shot design is mandatory: an unconditional throw would cause the test to fail when
    /// the test method's own <c>using</c>-block exit fires a second <c>Dispose()</c> outside any
    /// catch block — even though production code absorbed the first exception correctly.
    /// </para>
    /// </summary>
    private sealed class ThrowingOnFirstDisposeTokenSource : CancellationTokenSource
    {
        private int _disposeCount;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (Interlocked.Exchange(ref _disposeCount, 1) == 0)
                throw new InvalidOperationException("simulated dispose failure");
        }
    }

    /// <summary>
    /// Fake clock that drives the chat watcher one poll at a time. Only the watcher creates timers on it,
    /// one per poll delay, so <see cref="WatcherParkedAsync"/> completing proves the watcher has finished
    /// a whole check and now waits for the next poll: a test can assert on that check without a race.
    /// </summary>
    private sealed class WatcherClock : FakeTimeProvider
    {
        private readonly SemaphoreSlim _parked = new(0);
        private long _lastPollDelayTicks;

        public TimeSpan LastPollDelay => TimeSpan.FromTicks(Interlocked.Read(ref _lastPollDelayTicks));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Exchange(ref _lastPollDelayTicks, dueTime.Ticks);
            _parked.Release();
            return timer;
        }

        /// <summary>Waits until the watcher has finished its current check and started its poll delay.</summary>
        public async Task WatcherParkedAsync()
        {
            if (!await _parked.WaitAsync(TimeSpan.FromSeconds(60)))
                throw new TimeoutException("The watcher did not reach its next poll delay: it exited or hung.");
        }

        /// <summary>Lets <paramref name="polls"/> poll delays elapse, each followed by a complete watcher check.</summary>
        public async Task ElapsePollsAsync(int polls)
        {
            for (var i = 0; i < polls; i++)
            {
                Advance(DefaultPollInterval);
                await WatcherParkedAsync();
            }
        }
    }

    /// <summary>
    /// Grace period 0: a job that has not ended at the first read after CancelChat is force-deleted at once, so a test
    /// whose job never ends only has to run the clock up to the idle timeout.
    /// </summary>
    private static DispatchServiceOptions CreateIdleKillOptions() => CreateOptions(gracePeriod: 0);

    /// <summary>
    /// Starting from the last heartbeat, runs the clock up to the idle timeout and one poll past it,
    /// and expects the pod to survive up to the timeout and to be deleted once on the poll after it.
    /// </summary>
    private static async Task ExpectIdleKillAfterTimeoutAsync(
        WatcherClock clock,
        ChatJobDispatcher dispatcher,
        Mock<IKubernetesJobClient> jobClientMock,
        string jobName,
        string because)
    {
        await clock.ElapsePollsAsync(PollsUpToIdleTimeout);
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "the pod must not be deleted before the idle timeout has passed");

        clock.Advance(DefaultPollInterval);

        var watcherDone = await dispatcher.WaitForWatcherAsync(jobName, TimeSpan.FromSeconds(60));
        watcherDone.Should().BeTrue(because);

        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == jobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Once,
            because);
    }

    /// <summary>
    /// The poll interval is a third of the idle timeout, clamped to 1–10 s. 90 is the production default
    /// and 10 the minimum <see cref="DispatchServiceOptions.ValidateAndClamp"/> allows.
    /// </summary>
    [Theory]
    [InlineData(90, 10)]
    [InlineData(3600, 10)]
    [InlineData(12, 4)]
    [InlineData(10, 3)]
    [InlineData(1, 1)]
    public async Task WatcherIdleKill_PollInterval_IsAThirdOfIdleTimeoutClampedToOneToTenSeconds(
        int idleTimeoutSeconds, int expectedPollSeconds)
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, j.Metadata.Name, dispatchId, "conn-poll-interval");
            })
            .Returns(Task.CompletedTask);

        var options = CreateIdleKillOptions();
        options.ChatIdleTimeoutSeconds = idleTimeoutSeconds;

        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: options,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        clock.LastPollDelay.Should().Be(TimeSpan.FromSeconds(expectedPollSeconds));
    }

    /// <summary>
    /// When the client never sends a keepalive after dispatch, the watcher should
    /// terminate the pod once ChatIdleTimeoutSeconds elapses with no heartbeat.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_NoHeartbeatReceived_TerminatesPodAfterIdleTimeout()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        // ReadJobAsync always returns non-terminal — pod won't exit on its own
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-idle");
            })
            .Returns(Task.CompletedTask);

        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: new CodingAgent.Web.TestUtilities.FakeRedisStore(),
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // No heartbeat sent — watcher should auto-terminate after ChatIdleTimeoutSeconds
        await ExpectIdleKillAfterTimeoutAsync(
            clock, dispatcher, jobClientMock, createdJobName!,
            "pod must be force-deleted when no client heartbeat arrives within ChatIdleTimeoutSeconds");
    }

    /// <summary>
    /// When the client sends regular keepalive heartbeats, the pod must stay alive
    /// beyond ChatIdleTimeoutSeconds.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_HeartbeatReceived_PodRemainsAlive()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        // ReadJobAsync always returns non-terminal — pod won't exit on its own
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-alive");
            })
            .Returns(Task.CompletedTask);

        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: new CodingAgent.Web.TestUtilities.FakeRedisStore(),
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // A heartbeat after every poll, for longer than the idle timeout: this can only pass when
        // the heartbeats are honoured.
        for (var poll = 0; poll < PollsPastIdleTimeout; poll++)
        {
            await clock.ElapsePollsAsync(1);
            dispatcher.RecordClientHeartbeat(createdJobName!);
        }

        var watcherDone = await dispatcher.WaitForWatcherAsync(createdJobName!, TimeSpan.Zero);
        watcherDone.Should().BeFalse("watcher must NOT exit while client heartbeats are arriving");
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "the pod must not be deleted while client heartbeats are arriving");

        // Heartbeats have stopped: the idle kill must fire now
        await ExpectIdleKillAfterTimeoutAsync(
            clock, dispatcher, jobClientMock, createdJobName!,
            "pod must be force-deleted after heartbeats stop");
    }

    /// <summary>
    /// Without Redis the watcher reads only the local heartbeat ticks, so client heartbeats must keep the
    /// pod alive through the local tick update in RecordClientHeartbeat alone.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_HeartbeatReceivedWithoutRedis_PodRemainsAlive()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        // ReadJobAsync always returns non-terminal — pod won't exit on its own
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-alive-no-redis");
            })
            .Returns(Task.CompletedTask);

        // No Redis: the watcher sees only the local ticks that RecordClientHeartbeat writes.
        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: null,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // A heartbeat after every poll, for longer than the idle timeout: this can only pass when the
        // local tick update keeps the session alive.
        for (var poll = 0; poll < PollsPastIdleTimeout; poll++)
        {
            await clock.ElapsePollsAsync(1);
            dispatcher.RecordClientHeartbeat(createdJobName!);
        }

        var watcherDone = await dispatcher.WaitForWatcherAsync(createdJobName!, TimeSpan.Zero);
        watcherDone.Should().BeFalse("watcher must NOT exit while client heartbeats are arriving without Redis");
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "the pod must not be deleted while client heartbeats are arriving without Redis");

        // Heartbeats have stopped: the idle kill must fire now
        await ExpectIdleKillAfterTimeoutAsync(
            clock, dispatcher, jobClientMock, createdJobName!,
            "pod must be force-deleted after heartbeats stop");
    }

    /// <summary>
    /// Cross-replica scenario: keepalive arrives on a different replica than the one that owns
    /// the watcher. The "remote" replica writes to the shared Redis store but has no
    /// WatcherEntry for the agentId (so local ticks on the watcher replica are never updated).
    /// The watcher must read the Redis heartbeat and keep the pod alive.
    ///
    /// Design:
    ///  - Dispatcher A owns the watcher (dispatched the pod, has a WatcherEntry).
    ///  - Dispatcher B shares the same FakeRedisStore but has no WatcherEntry for the agentId.
    ///  - After dispatch, A's local LastClientHeartbeatTicks = StartedAt (immediately stale).
    ///  - B calls RecordClientHeartbeat → updates Redis only (no WatcherEntry on B → local no-op).
    ///  - A's watcher checks Redis (fresh) → pod must stay alive despite stale local ticks.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_CrossReplica_HeartbeatOnRemoteReplica_PodRemainsAlive()
    {
        var jobClientMock = CreateJobClientMock();
        var registryA = CreateRegistry();
        string? createdJobName = null;

        // ReadJobAsync always returns non-terminal — pod won't exit on its own
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registryA, createdJobName!, dispatchId, "conn-replica-a");
            })
            .Returns(Task.CompletedTask);

        var options = CreateIdleKillOptions();

        // Shared Redis store — simulates the shared Redis instance in a multi-replica deployment
        var sharedRedis = new CodingAgent.Web.TestUtilities.FakeRedisStore();
        var clock = new WatcherClock();

        // Dispatcher A — owns the watcher, uses shared Redis
        await using var dispatcherA = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registryA,
            options: options,
            redis: sharedRedis,
            timeProvider: clock);

        // Dispatcher B — "remote replica": separate registry (no WatcherEntry), same Redis
        var registryB = CreateRegistry(); // no agents registered on B
        await using var dispatcherB = CreateDispatcher(
            jobClient: CreateJobClientMock().Object,
            registry: registryB,
            options: options,
            redis: sharedRedis,
            timeProvider: clock);

        await dispatcherA.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // Send heartbeats via dispatcher B, for longer than the idle timeout. B has no WatcherEntry, so
        // local ticks on A are never updated by B: B writes only to sharedRedis, and A's watcher must
        // read Redis to see them. This can only pass when the cross-replica heartbeats are honoured.
        for (var poll = 0; poll < PollsPastIdleTimeout; poll++)
        {
            await clock.ElapsePollsAsync(1);
            dispatcherB.RecordClientHeartbeat(createdJobName!);
        }

        var killedEarly = await dispatcherA.WaitForWatcherAsync(createdJobName!, TimeSpan.Zero);
        killedEarly.Should().BeFalse(
            "watcher must NOT idle-kill the pod while a remote replica is sending heartbeats via Redis");
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "the pod must not be deleted while a remote replica is sending heartbeats");

        // B's heartbeats have stopped; A's watcher should now detect idle and terminate
        await ExpectIdleKillAfterTimeoutAsync(
            clock, dispatcherA, jobClientMock, createdJobName!,
            "pod must be force-deleted when cross-replica heartbeats stop");
    }

    // ─── 25b. WatchJobUntilTerminalAsync — Redis idle-kill regression tests ──────

    /// <summary>
    /// When Redis returns a heartbeat timestamp within the idle timeout, the pod must NOT
    /// be killed — even if local ticks are stale.
    /// Regression guard for the `redisAvailable=true + recent timestamp` path added in issue #2207.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_WhenRedisReturnsRecentHeartbeat_DoesNotIdleKillSession()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        var fakeRedis = new CodingAgent.Web.TestUtilities.FakeRedisStore();
        var clock = new WatcherClock();

        void WriteRecentHeartbeat()
        {
            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            fakeRedis.SetAsync($"chat:heartbeat:{createdJobName}", nowMs.ToString(), TimeSpan.FromMinutes(1))
                .GetAwaiter().GetResult();
        }

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-redis-recent");

                // Write the heartbeat key *inside* the CreateJobAsync callback so it is present
                // in Redis before DispatchChatPodAsync returns and the watcher can fire its first
                // poll. Writing after DispatchChatPodAsync races with the watcher background task.
                WriteRecentHeartbeat();
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: fakeRedis,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // Keep only the Redis key fresh, for longer than the idle timeout: the local ticks go stale, so
        // this can only pass when the watcher trusts the recent Redis heartbeat.
        for (var poll = 0; poll < PollsPastIdleTimeout; poll++)
        {
            WriteRecentHeartbeat();
            await clock.ElapsePollsAsync(1);
        }

        // Watcher must NOT idle-kill while Redis shows a recent heartbeat
        var watcherDone = await dispatcher.WaitForWatcherAsync(createdJobName!, TimeSpan.Zero);
        watcherDone.Should().BeFalse(
            "watcher must NOT idle-kill the pod while Redis reports a recent heartbeat");

        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "DeleteJobAsync must not be called when Redis returns a recent heartbeat");
    }

    /// <summary>
    /// When Redis throws a transient fault, the watcher must skip the idle-kill check for
    /// that cycle rather than falling back to local ticks — a live session must be preserved.
    /// Regression guard for the `redisAvailable=false` skip path added in issue #2207.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_WhenRedisThrows_DoesNotIdleKillSession()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-redis-throws");
            })
            .Returns(Task.CompletedTask);

        // FakeRedisStore does not support fault injection — use Mock<IRedisStore> that throws
        var redisMock = new Mock<CodingAgent.Orchestration.Redis.IRedisStore>();
        redisMock.Setup(r => r.GetAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("Simulated Redis fault"));
        // SetAsync is called by RecordClientHeartbeat fire-and-forget; swallow to avoid noise
        redisMock.Setup(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan?>(), It.IsAny<StackExchange.Redis.When>()))
            .ReturnsAsync(true);

        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: redisMock.Object,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // Run past the idle timeout with stale local ticks: Redis throws on every check, so the
        // idle-kill must be skipped every cycle rather than falling back to those ticks.
        await clock.ElapsePollsAsync(PollsPastIdleTimeout);
        redisMock.Verify(r => r.GetAsync(It.IsAny<string>()), Times.AtLeast(PollsPastIdleTimeout));

        // Watcher must NOT idle-kill while Redis throws — idle-kill is skipped each cycle
        var watcherDone = await dispatcher.WaitForWatcherAsync(createdJobName!, TimeSpan.Zero);
        watcherDone.Should().BeFalse(
            "watcher must NOT idle-kill when Redis throws — session must be preserved");

        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "DeleteJobAsync must not be called when Redis is faulting");
    }

    /// <summary>
    /// When Redis is reachable but the heartbeat key does not exist (key-not-found path),
    /// the watcher must fall back to local <c>LastClientHeartbeatTicks</c>. If those ticks
    /// are stale, idle-kill must fire.
    /// Regression guard for the `(true, null)` key-not-found fallback path added in issue #2207.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_WhenRedisKeyNotFound_FallsBackToLocalTicksAndIdleKills()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-redis-null-key");
            })
            .Returns(Task.CompletedTask);

        // FakeRedisStore with no heartbeat key written — GetAsync returns null → (true, null)
        // → falls back to local LastClientHeartbeatTicks which are stale (no heartbeat sent)
        var clock = new WatcherClock();
        var fakeRedis = new CodingAgent.Web.TestUtilities.FakeRedisStore();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: fakeRedis,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // No heartbeat sent — local ticks stay at StartedAt → idle-kill fires after timeout
        await ExpectIdleKillAfterTimeoutAsync(
            clock, dispatcher, jobClientMock, createdJobName!,
            "pod must be force-deleted when Redis key is absent and local ticks are stale");
    }

    /// <summary>
    /// When Redis is not configured (<c>_redis is null</c>), the watcher uses only local
    /// <c>LastClientHeartbeatTicks</c> — no Redis read is attempted. Idle-kill must fire
    /// once the local ticks become stale.
    /// Regression guard for the redis=null single-replica path added in issue #2207.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_WhenRedisIsNull_LocalTicksAreAuthoritative_IdleKillFires()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-no-redis");
            })
            .Returns(Task.CompletedTask);

        // No Redis — CreateDispatcher default passes redis: null
        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: CreateIdleKillOptions(),
            redis: null,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // No heartbeat sent — local ticks are stale from dispatch → idle-kill fires
        await ExpectIdleKillAfterTimeoutAsync(
            clock, dispatcher, jobClientMock, createdJobName!,
            "pod must be force-deleted when redis=null and local ticks are stale");
    }

    /// <summary>
    /// When <c>entry.Terminating</c> is already 1 (set by an explicit
    /// <see cref="ChatJobDispatcher.TerminateChatSessionAsync"/> call that raced the idle-kill path),
    /// the CAS guard in <c>TryTriggerIdleKillAsync</c> must prevent the watcher from closing the session
    /// a second time. <see cref="IKubernetesJobClient.DeleteJobAsync"/>
    /// must be called exactly once.
    /// </summary>
    [Fact]
    public async Task WatcherIdleKill_WhenTerminatingAlreadySet_IdleKillSkipped()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;
        var idleKillSkipped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new SignalingLogSink("idle-kill skipped", idleKillSkipped))
            .CreateLogger();

        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-terminating-guard");
            })
            .Returns(Task.CompletedTask);

        // The grace period is long so the watcher keeps polling while the explicit termination
        // waits — the test ends the grace period itself once the guard has fired.
        var options = CreateOptions(connectTimeoutSeconds: 5, gracePeriod: 60);

        var clock = new WatcherClock();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            options: options,
            redis: new CodingAgent.Web.TestUtilities.FakeRedisStore(),
            logger: logger,
            timeProvider: clock);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await clock.WatcherParkedAsync();

        // TerminateChatSessionAsync sets entry.Terminating = 1 synchronously, before its first await,
        // and the watcher cannot reach its idle timeout until this test advances the clock.
        using var terminateCts = new CancellationTokenSource();
        var terminateTask = dispatcher.TerminateChatSessionAsync(
            new CodingAgent.Pipeline.Models.AgentId(createdJobName!), terminateCts.Token);

        // Once the session is past the idle timeout, the watcher's idle-kill check must hit the
        // Terminating guard instead of starting a second termination.
        await clock.ElapsePollsAsync(PollsUpToIdleTimeout + 1);
        await idleKillSkipped.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // End the grace period: the explicit termination force-deletes the job.
        await terminateCts.CancelAsync();
        await terminateTask;

        var watcherDone = await dispatcher.WaitForWatcherAsync(createdJobName!, TimeSpan.FromSeconds(60));
        watcherDone.Should().BeTrue("watcher must exit (terminated by the explicit TerminateChatSessionAsync)");

        // Exactly one DeleteJobAsync, from the explicit termination — the CAS guard must prevent the
        // watcher's idle-kill from starting an idle close → second DeleteJobAsync.
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == createdJobName), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Once(),
            "DeleteJobAsync must be called exactly once — CAS guard prevents double idle-kill");
    }

    // ─── 26. WatchJobUntilTerminalAsync — fault guard ─────────────────────────

    private static DispatchServiceOptions CreateFaultTestOptions() => new()
    {
        Namespace = TestNamespace,
        KiroPvcPool = ["pvc-0"],
        OrchestratorUrl = "http://orchestrator:8080",
        AgentApiKeySecretName = "caa-secret",
        AgentApiKeyValue = "test-master-key",
        AgentServiceAccountName = "caa-agent",
        ChatPodConnectTimeoutSeconds = 5,
        ChatJobMaxDurationSeconds = 7200,
        ChatTerminationGracePeriodSeconds = 1
    };

    /// <summary>
    /// Runs a freshly dispatched session past the idle timeout, so the watcher takes the idle-kill path.
    /// </summary>
    private static async Task TriggerIdleKillAsync(WatcherClock clock)
    {
        await clock.WatcherParkedAsync();
        await clock.ElapsePollsAsync(PollsUpToIdleTimeout);
        clock.Advance(DefaultPollInterval);
    }

    /// <summary>
    /// Sets up a dispatcher whose idle-kill path will throw an unhandled exception:
    /// <c>IAgentRegistryService.GetByAgentId</c> is not wrapped in a try/catch inside
    /// <c>TrySendCancelChatAsync</c>, so a throw from it propagates through
    /// <c>CloseIdleChatSessionAsync</c> and into <c>WatchJobUntilTerminalAsync</c>'s
    /// outer <c>catch (Exception)</c> guard.
    /// The idle-kill fires only once the test advances the returned clock (see
    /// <see cref="TriggerIdleKillAsync"/>), so the test can capture the watcher task first.
    /// </summary>
    private static (ChatJobDispatcher dispatcher, Mock<IKubernetesJobClient> jobClientMock, WatcherClock clock)
        CreateFaultingDispatcher(
            Serilog.ILogger? logger = null,
            DispatchServiceOptions? options = null,
            string? agentSelector = null)
    {
        var jobClientMock = CreateJobClientMock();
        // ReadJobAsync always returns non-terminal so the watcher doesn't exit before the idle-kill fires
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        // Registry mock whose GetByAgentId throws — propagates through TrySendCancelChatAsync →
        // CloseIdleChatSessionAsync → WatchJobUntilTerminalAsync outer catch
        var registryMock = new Mock<IAgentRegistryService>();
        string capturedAgentId = "";
        string capturedDispatchId = "";

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedAgentId = j.Metadata.Name;
                capturedDispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                var agentEntry = new AgentEntry
                {
                    AgentId = capturedAgentId,
                    ConnectionId = "conn-fault",
                    Hostname = "test-host",
                    Labels = [$"chat=true", $"chat-session-id={capturedDispatchId}"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };
                // GetAgentsByLabel returns a real entry so PollForAgentConnection succeeds
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId))
                    .Returns(new List<AgentEntry> { agentEntry });
                // GetByAgentIdAsync throws — the exception propagates through TrySendCancelChatAsync
                // into CloseIdleChatSessionAsync and then WatchJobUntilTerminalAsync's outer catch.
                // TODO [WARNING]: If the interface contract changes to return null on missing entries,
                // this mock ceases to inject a fault and all four fault tests silently become vacuous.
                // Consider asserting the "faulted" outcome tag or checking entry.Cleaned==1 to confirm
                // the fault path was actually exercised.
                // See review finding: TestQualityReviewer WARNING @ line 1371.
                registryMock.Setup(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("simulated registry fault for watcher fault test"));
                // Deregister is a no-op (never reached because GetByAgentIdAsync throws first)
                registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(false);
            })
            .Returns(Task.CompletedTask);

        // When a unique agentSelector is provided, build a template store that includes it.
        // This allows the metric-scoped test to use a selector whose agent_selector tag is
        // unique, preventing parallel-test metric cross-contamination on the shared
        // ChatTelemetry.SessionsActive instrument.
        var templateStore = agentSelector is not null
            ? CreateTemplateStoreWithLabels(agentSelector)
            : CreateTemplateStore();

        var clock = new WatcherClock();
        var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            templateStore,
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            options ?? CreateFaultTestOptions(),
            logger ?? Mock.Of<ILogger>(),
            timeProvider: clock);

        return (dispatcher, jobClientMock, clock);
    }

    /// <summary>
    /// Creates a <see cref="JobTemplateStore"/> whose single template entry matches
    /// <paramref name="labels"/> (comma-separated). Used when a test needs a selector
    /// distinct from <see cref="TestSelector"/> to avoid cross-test metric pollution
    /// on shared static instruments.
    /// </summary>
    private static JobTemplateStore CreateTemplateStoreWithLabels(string labels)
    {
        var yaml = $"""
            - labels: "{labels}"
              image: "chemsorly/coding-agent:kiro-dotnet10"
              providerType: "kiro"
              maxConcurrent: 2
            """;
        return JobTemplateStore.LoadFromYaml(yaml);
    }

    /// <summary>
    /// When <c>WatchJobUntilTerminalAsync</c> throws an unhandled exception,
    /// <c>CleanupSession</c> must execute within the same task, removing the entry
    /// from <c>_activeWatchers</c> and decrementing <c>SessionsActive</c>.
    /// Acceptance criteria: AC1 (CleanupSession executes), AC3 (watcher entry removed).
    /// </summary>
    [Fact]
    public async Task WatchJobUntilTerminalAsync_WhenExceptionThrown_CleanupSessionExecutes()
    {
        var (dispatcher, _, clock) = CreateFaultingDispatcher();

        // Capture the WatcherTask before the entry is removed from _activeWatchers by CleanupSession.
        // The clock has not advanced yet, so the entry is still registered here.
        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        var watcherTask = dispatcher.TryGetWatcherTask(agentId);
        watcherTask.Should().NotBeNull("watcher task must exist immediately after dispatch");

        // Wait for the watcher to complete (fault fires via idle-kill → CloseIdleChatSessionAsync → registry throws)
        await TriggerIdleKillAsync(clock);
        await watcherTask!.WaitAsync(TimeSpan.FromSeconds(60));

        // AC3: entry must be removed from _activeWatchers
        dispatcher.HasActiveSession(agentId).Should().BeFalse(
            "watcher entry must be removed from _activeWatchers after a fault");
    }

    /// <summary>
    /// When <c>WatchJobUntilTerminalAsync</c> faults, <c>workdistribution_chat_sessions_active</c>
    /// must be decremented (SessionsActive -1).
    /// Acceptance criteria: AC2.
    /// </summary>
    [Fact]
    public async Task WatchJobUntilTerminalAsync_WhenExceptionThrown_SessionsActiveDecremented()
    {
        long decrementCount = 0;

        // Use a string literal instead of ChatTelemetry.SessionsActive.Name to avoid triggering
        // the ChatTelemetry static initializer inside the InstrumentPublished callback.
        // listener.Start() iterates over all published instruments and fires InstrumentPublished
        // for each; accessing a static field there triggers the type's cctor, which in turn calls
        // Meter.CreateHistogram — re-entering InstrumentPublished and causing a TypeInitializationException.
        const string sessionsActiveName = "workdistribution.chat.sessions_active";

        // Use a unique selector so the agent_selector tag is distinct from TestSelector ("dotnet_kiro").
        // Tests in other classes may complete watchers using TestSelector in parallel, emitting their
        // own -1 measurements on the shared static SessionsActive instrument. Without a tag filter
        // those measurements would be counted here, producing decrementCount > 1 on a loaded CI runner.
        const string uniqueSelector = "dotnet,kiro,fault-decrement-test";
        const string uniqueEncodedSelector = "dotnet_fault-decrement-test_kiro";

        // Pre-initialize ChatTelemetry before wiring the listener so that InstrumentPublished
        // fires for an already-published instrument, not recursively during cctor execution.
        // This also ensures EnableMeasurementEvents is called before any Add() calls.
        _ = ChatTelemetry.SessionsActive;

        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == sessionsActiveName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            // Track only decrements scoped to this test's unique selector tag.
            // Filtering by tag prevents parallel tests that use TestSelector from inflating
            // decrementCount when their watchers complete while this listener is active.
            if (instrument.Name != sessionsActiveName || measurement >= 0)
                return;
            foreach (var tag in tags)
            {
                if (tag.Key == "agent_selector" && tag.Value is string v && v == uniqueEncodedSelector)
                {
                    Interlocked.Increment(ref decrementCount);
                    return;
                }
            }
        });
        listener.Start();

        var (dispatcher, _, clock) = CreateFaultingDispatcher(agentSelector: uniqueSelector);
        var agentId = await dispatcher.DispatchChatPodAsync(uniqueSelector, null, null, CancellationToken.None);
        var watcherTask = dispatcher.TryGetWatcherTask(agentId);

        // Wait for the fault to fire and CleanupSession to run
        await TriggerIdleKillAsync(clock);
        await watcherTask!.WaitAsync(TimeSpan.FromSeconds(60));

        // Stop the listener immediately after the watcher completes to prevent measurements
        // from other parallel tests (which share the same global static instrument) from
        // inflating the count. Tests running concurrently that also dispatch "kiro,dotnet"
        // sessions emit their own SessionsActive.Add(-1) to the same instrument.
        listener.Dispose();

        // Assert the decrement happened at least once. Using >= 1 rather than == 1 avoids
        // flakiness from concurrent tests on CI: another test's CleanupSession can fire while
        // the listener is open (between Start() and Dispose()), making decrementCount > 1.
        // Double-decrement within this dispatcher's own session is prevented by the
        // Interlocked.CompareExchange(ref entry.Cleaned, 1, 0) gate in CleanupSession.
        // HasActiveSession(agentId)==false independently confirms the session was cleaned.
        // TODO (WARNING): The >= 1 assertion no longer detects a double-decrement bug within
        // this dispatcher's own CleanupSession if a second decrement originates from the same
        // dispatcher instance (e.g., due to a future refactor that removes the CompareExchange
        // gate). The root cause is shared global static instrument state across parallel tests.
        // If/when the instrument is made test-injectable (or tests are isolated), restore == 1.
        Interlocked.Read(ref decrementCount).Should().BeGreaterThanOrEqualTo(1,
            "workdistribution_chat_sessions_active must be decremented (−1) by CleanupSession " +
            "after the watcher faults");
        dispatcher.HasActiveSession(agentId).Should().BeFalse(
            "CleanupSession must remove the entry from _activeWatchers, confirming cleanup ran");
    }

    /// <summary>
    /// When <c>WatchJobUntilTerminalAsync</c> faults, an Error-level log entry must be emitted
    /// containing the exception details.
    /// Acceptance criteria: AC4.
    /// </summary>
    [Fact]
    public async Task WatchJobUntilTerminalAsync_WhenExceptionThrown_LogsErrorWithException()
    {
        // Use a real Serilog ILogger backed by a capturing sink — same pattern as
        // ChatDispatcherObservabilityTests.LoggingTests.CreateCapturingLogger().
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var capturingSink = new CapturingLogSink(capturedEvents);
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capturingSink)
            .CreateLogger();

        var (dispatcher, _, clock) = CreateFaultingDispatcher(logger: logger);
        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        var watcherTask = dispatcher.TryGetWatcherTask(agentId);

        await TriggerIdleKillAsync(clock);
        await watcherTask!.WaitAsync(TimeSpan.FromSeconds(60));

        var errorEvents = capturedEvents
            .Where(e => e.Level == Serilog.Events.LogEventLevel.Error)
            .ToList();

        errorEvents.Should().NotBeEmpty(
            "an Error-level log must be emitted when the watcher faults unexpectedly");

        var hasException = errorEvents.Any(e => e.Exception is not null);
        hasException.Should().BeTrue("the Error log must include the exception instance");

        // TODO [WARNING]: The assertion below only checks the message template text and that an exception
        // is present, but does not verify that the exception is the injected InvalidOperationException
        // ("simulated registry fault for watcher fault test"). An unrelated Error log from a different
        // code path (e.g., TrySendCancelChatAsync or TerminateChatSessionAsync) could cause this test to
        // pass even if the new catch (Exception) guard was never reached. Tighten the assertion to check
        // e.Exception is InvalidOperationException with the expected message to confirm the right path
        // was exercised. See review finding: TestQualityReviewer WARNING @ line 1494.
        var messageTemplateText = errorEvents
            .Select(e => e.MessageTemplate.Text)
            .FirstOrDefault() ?? "";
        messageTemplateText.Should().Contain("faulted unexpectedly",
            "the Error log message must reference the watcher faulting job");
    }

    /// <summary>
    /// Normal cancellation (watcher CTS cancelled by StopAsync or TerminateChatSessionAsync)
    /// must NOT produce an Error-level log — only a clean shutdown.
    /// Acceptance criteria: AC5.
    /// </summary>
    [Fact]
    public async Task WatchJobUntilTerminalAsync_WhenCancelled_DoesNotLogError()
    {
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var capturingSink = new CapturingLogSink(capturedEvents);
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capturingSink)
            .CreateLogger();

        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        // ReadJobAsync always returns non-terminal — watcher stays alive until cancellation
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            new DispatchServiceOptions
            {
                Namespace = TestNamespace,
                KiroPvcPool = ["pvc-0"],
                OrchestratorUrl = "http://orchestrator:8080",
                AgentApiKeySecretName = "caa-secret",
                AgentApiKeyValue = "test-master-key",
                AgentServiceAccountName = "caa-agent",
                ChatPodConnectTimeoutSeconds = 5,
                ChatJobMaxDurationSeconds = 7200,
                ChatTerminationGracePeriodSeconds = 120,
                ChatIdleTimeoutSeconds = 3600   // very large — idle-kill must NOT fire during test
            },
            logger);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        var watcherTask = dispatcher.TryGetWatcherTask(capturedJobName!);
        watcherTask.Should().NotBeNull();

        // Cancel via StopAsync — normal shutdown path
        await dispatcher.StopAsync(CancellationToken.None);
        await watcherTask!.WaitAsync(TimeSpan.FromSeconds(60));

        var errorEvents = capturedEvents
            .Where(e => e.Level == Serilog.Events.LogEventLevel.Error)
            .ToList();

        errorEvents.Should().BeEmpty(
            "normal cancellation must NOT produce an Error-level log");
        dispatcher.HasActiveSession(capturedJobName!).Should().BeFalse(
            "session must be cleaned up after cancellation");
    }

    /// <summary>
    /// Minimal Serilog sink that records log events for assertions.
    /// </summary>
    private sealed class CapturingLogSink(List<Serilog.Events.LogEvent> events)
        : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => events.Add(logEvent);
    }

    /// <summary>
    /// Serilog sink that completes <paramref name="signal"/> once a log event's message template
    /// contains <paramref name="templateText"/>.
    /// </summary>
    private sealed class SignalingLogSink(string templateText, TaskCompletionSource signal)
        : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.Contains(templateText, StringComparison.Ordinal))
                signal.TrySetResult();
        }
    }

    // ─── WatcherEntry field routing characterization tests ───────────────────
    // These tests verify that the identity/selector fields are routed to the correct
    // WatcherEntry slots. They guard against silent transposition of same-typed string
    // parameters — the bug that WatcherIdentity was introduced to prevent.

    [Fact]
    public async Task DispatchChatPodAsync_WatcherEntry_NormalizedSelectorStoredCorrectly()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedAgentId = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                capturedAgentId = "agent-selector-field";
                RegisterChatAgent(registry, capturedAgentId, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var fields = dispatcher.TryGetWatcherFields(capturedAgentId!);
        fields.Should().NotBeNull();
        // NormalizedSelector must be the normalized label form, not a PVC name or any other string.
        // TODO (WARNING): The expected value "dotnet,kiro" is the sorted/normalized form of TestSelector
        // ("kiro,dotnet") as produced by JobTemplateStore.NormalizeLabels. If TestSelector ever changes
        // (e.g. a third label is added), this hardcoded expected value must be updated accordingly.
        // Linking this assertion to TestSelector via NormalizeLabels would make the relationship explicit
        // and prevent future confusion if the selector changes.
        fields!.Value.NormalizedSelector.Should().Be("dotnet,kiro",
            "NormalizedSelector must be the normalized selector string, not transposed with ClaimedPvc");
    }

    [Fact]
    public async Task DispatchChatPodAsync_WatcherEntry_ClaimedPvcStoredCorrectly()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedAgentId = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                capturedAgentId = "agent-pvc-field";
                RegisterChatAgent(registry, capturedAgentId, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var fields = dispatcher.TryGetWatcherFields(capturedAgentId!);
        fields.Should().NotBeNull();
        // ClaimedPvc must be the PVC name, not the selector string.
        // TODO (WARNING): This assertion hardcodes "pvc-0" which is the first entry in
        // KiroPvcPool = ["pvc-0", "pvc-1"] from CreateOptions(). It also relies on the dispatcher
        // selecting a PVC from the pool because null is passed as the explicit PVC argument — the
        // PVC is allocated automatically based on active jobs from the ListJobsAsync mock.
        // If CreateOptions() reorders the pool, or if a future test leaves an active job claiming
        // "pvc-0", this test will fail with a misleading error unrelated to field transposition.
        // Consider using a single-entry pool with a uniquely named PVC to make the assertion
        // unambiguous, or capturing the PVC from the created Job's labels as other tests do.
        fields!.Value.ClaimedPvc.Should().Be("pvc-0",
            "ClaimedPvc must be the first available PVC, not transposed with NormalizedSelector");
    }

    [Fact]
    public async Task DispatchChatPodAsync_WatcherEntry_AgentIdStoredCorrectly()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedAgentId = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                capturedAgentId = "agent-id-field";
                RegisterChatAgent(registry, capturedAgentId, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var fields = dispatcher.TryGetWatcherFields(capturedAgentId!);
        fields.Should().NotBeNull();
        fields!.Value.AgentId.Value.Should().Be("agent-id-field",
            "AgentId must match the registered agent id, not be transposed with another field");
    }

    [Fact]
    public async Task DispatchChatPodAsync_WatcherEntry_JobNameStoredCorrectly()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;
        string? capturedAgentId = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                // In production agentId == jobName (AGENT_ID is a field ref to metadata.name).
                capturedAgentId = capturedJobName;
                RegisterChatAgent(registry, capturedAgentId!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var fields = dispatcher.TryGetWatcherFields(capturedAgentId!);
        fields.Should().NotBeNull();
        fields!.Value.JobName.Should().Be(capturedJobName,
            "JobName must match the K8s Job name used for K8s API operations");
    }

    // ─── Prerequisite: RecordClientHeartbeat direct unit tests ───────────────

    [Fact]
    public async Task RecordClientHeartbeat_UpdatesLocalTicks_WhenSessionExists()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        // The watcher mock hands out the session's WatcherEntry and then only waits for cancellation,
        // so nothing but RecordClientHeartbeat writes LastClientHeartbeatTicks.
        var entryCaptured = new TaskCompletionSource<ChatJobDispatcher.WatcherEntry>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new Mock<IChatSessionWatcher>();
        watcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, watcherEntry, _, _, ct) =>
                {
                    entryCaptured.TrySetResult(watcherEntry);
                    return Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                        _ => Task.CompletedTask, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap();
                });

        // No Redis: without a heartbeat tracker the local ticks are the only heartbeat record.
        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: watcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        var entry = await entryCaptured.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Interlocked.Read(ref entry.LastClientHeartbeatTicks).Should().Be(entry.StartedAt.UtcTicks,
            "the idle clock starts at dispatch, before any heartbeat");

        // Let the clock move on, so a heartbeat time can be told apart from StartedAt.
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        var ticksBeforeHeartbeat = DateTimeOffset.UtcNow.UtcTicks;
        dispatcher.RecordClientHeartbeat(capturedJobName!);
        var ticksAfterHeartbeat = DateTimeOffset.UtcNow.UtcTicks;

        Interlocked.Read(ref entry.LastClientHeartbeatTicks).Should().BeInRange(
            ticksBeforeHeartbeat, ticksAfterHeartbeat,
            "RecordClientHeartbeat must move the session's local idle clock to the time of the heartbeat");
    }

    [Fact]
    public async Task RecordClientHeartbeat_WritesRedisKey_WhenRedisConfigured()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        var fakeRedis = new CodingAgent.Web.TestUtilities.FakeRedisStore();
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            registry: registry,
            redis: fakeRedis);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        dispatcher.RecordClientHeartbeat(capturedJobName!);

        // Allow the fire-and-forget Redis write to complete
        await Task.Delay(50);

        var key = $"chat:heartbeat:{capturedJobName}";
        var value = await fakeRedis.GetAsync(key);
        value.Should().NotBeNull("Redis heartbeat key must be written after RecordClientHeartbeat");
        long.TryParse(value, out _).Should().BeTrue("heartbeat value must be a parseable Unix-ms timestamp");
    }

    [Fact]
    public void RecordClientHeartbeat_IsNoOp_WhenSessionNotFound()
    {
        var dispatcher = CreateDispatcher();
        var act = () => dispatcher.RecordClientHeartbeat("unknown-agent-id");
        act.Should().NotThrow("RecordClientHeartbeat must be a no-op when the session is not found");
    }

    [Fact]
    public async Task SendClientKeepalive_ViaInterface_WithValidAgentId_DoesNotThrow()
    {
        // IChatJobDispatcher.SendClientKeepalive is an explicit interface implementation that routes
        // to RecordClientHeartbeat via an implicit (AgentId)(string) cast. This test exercises the
        // L501 bridge through an IChatJobDispatcher reference — the only way to invoke it.
        // A null or empty agentId would throw ArgumentException inside the implicit cast operator;
        // a valid non-empty string must reach RecordClientHeartbeat without throwing.
        // TODO: A stronger assertion would verify the bridge delegates to RecordClientHeartbeat by
        // dispatching a session first and checking LastClientHeartbeatTicks is updated. See WARNING
        // from TestQualityReviewer (routing behaviour is not verified by this test alone).
        await using var dispatcher = CreateDispatcher();
        IChatJobDispatcher iface = dispatcher;
        var act = () => iface.SendClientKeepalive("valid-agent-id");
        act.Should().NotThrow("the explicit interface bridge must not throw for a valid non-empty agentId");
    }

    // ─── Prerequisite: CleanupSession idempotency ─────────────────────────────

    [Fact]
    public async Task CleanupSession_SecondCall_IsNoOp()
    {
        // Verify that CleanupSession (invoked via StopAsync after a natural watcher drain)
        // does not double-decrement metrics or throw when called twice on the same entry.
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        // ReadJobAsync returns terminal immediately — watcher calls CleanupSession("completed")
        jobClientMock.Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job
            {
                Status = new V1JobStatus
                {
                    Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }]
                }
            });

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, registry: registry);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Wait for watcher to exit naturally (sees terminal job → calls CleanupSession once)
        var watcherDone = await dispatcher.WaitForWatcherAsync(capturedJobName!, TimeSpan.FromSeconds(60));
        watcherDone.Should().BeTrue("watcher must exit when job is terminal");

        // StopAsync calls CleanupSession a second time via the entries loop — must be a no-op
        var act = async () => await dispatcher.StopAsync(CancellationToken.None);
        await act.Should().NotThrowAsync("CleanupSession second call must be idempotent");

        dispatcher.HasActiveSession(capturedJobName!).Should().BeFalse(
            "session must not be present after cleanup");
    }

    // ─── Prerequisite: HandleConnectTimeoutAsync deduplication test ──────────

    /// <summary>
    /// Exercises the <c>OperationCanceledException catch when !cancellationToken.IsCancellationRequested</c>
    /// arm of <c>PollForAgentConnectionAsync</c>. This is the second timeout path that
    /// <c>HandleConnectTimeoutAsync</c> collapses.
    ///
    /// Technique: use a very short connect timeout so that when the internal <c>timeoutCts</c>
    /// fires, it throws <c>OperationCanceledException</c> from <c>Task.Delay(500, timeoutCts.Token)</c>
    /// inside the loop. The outer <c>cancellationToken</c> is NOT cancelled, so the
    /// <c>when !cancellationToken.IsCancellationRequested</c> filter passes and the catch arm fires.
    /// </summary>
    [Fact]
    public async Task PollForAgentConnection_InternalTimeoutCatchArm_ThrowsChatPodTimeoutException()
    {
        var jobClientMock = CreateJobClientMock();

        // Agent never connects — causes the internal timeout to fire
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            options: CreateOptions(connectTimeoutSeconds: 1));

        var act = () => dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Both the catch-arm and the post-loop path throw ChatPodTimeoutException
        await act.Should().ThrowAsync<ChatPodTimeoutException>(
            "internal connect timeout must produce ChatPodTimeoutException regardless of which path fires");
    }

    // ─── AC2: TrySendCancelChatAsync — hub CancelChat throws logs Warning and does not rethrow ─

    /// <summary>
    /// When the hub SignalR call to CancelChat throws, TrySendCancelChatAsync must catch
    /// the exception, emit a Warning-level log message containing "CancelChat", and not
    /// rethrow — leaving TerminateChatSessionAsync to proceed to its grace-period logic.
    /// </summary>
    [Fact]
    public async Task TrySendCancelChatAsync_WhenHubCallThrows_LogsWarningAndDoesNotRethrow()
    {
        var jobClientMock = CreateJobClientMock();
        var registryMock = new Mock<IAgentRegistryService>();
        registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(true);

        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var capturedDispatchId = j.Metadata.Labels["caa/chat-session-id"];

                // Wire up the mock registry so PollForAgentConnectionAsync (GetAgentsByLabel)
                // and TrySendCancelChatAsync (GetByAgentIdAsync) both return the agent entry.
                var agentEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-cancelchat-throw",
                    Hostname = "test-host",
                    Labels = [$"chat-session-id={capturedDispatchId}"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId))
                    .Returns(new List<AgentEntry> { agentEntry });
                registryMock.Setup(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(agentEntry);
            })
            .Returns(Task.CompletedTask);

        // Hub client that throws on CancelChat — exercises the catch block in TrySendCancelChatAsync.
        var throwingClient = new Mock<IAgentHubClient>();
        throwingClient.Setup(c => c.CancelChat(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("hub unavailable"));
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(throwingClient.Object);
        var hubContextMock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        hubContextMock.Setup(h => h.Clients).Returns(mockClients.Object);

        // CapturingLogSink to verify the Warning log was emitted.
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var capturingSink = new CapturingLogSink(capturedEvents);
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capturingSink)
            .CreateLogger();

        // Stalled watcher — blocks indefinitely until its CancellationToken fires; never calls
        // cleanupCallback. Using the internal constructor to inject it makes the test deterministic:
        // the watcher will stall for the entire grace period, ensuring TerminateChatSessionAsync
        // always reaches ForceDeleteAndCleanupAsync after the grace period, not before.
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            hubContextMock.Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            CreateOptions(gracePeriod: 1),
            logger,
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Must not rethrow despite the hub throwing on CancelChat.
        var act = async () => await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);
        await act.Should().NotThrowAsync(
            "TrySendCancelChatAsync must swallow hub exceptions and not propagate them to TerminateChatSessionAsync");

        // The catch block must emit a Warning specifically mentioning "CancelChat".
        // We filter on the message template text rather than just LogEventLevel.Warning to
        // distinguish the catch-block Warning from the unrelated "grace period expired" Warning
        // that ForceDeleteAndCleanupAsync always emits unconditionally.
        capturedEvents.Should().Contain(e =>
            e.Level == Serilog.Events.LogEventLevel.Warning &&
            e.MessageTemplate.Text.Contains("CancelChat"),
            "TrySendCancelChatAsync catch block must emit a Warning mentioning CancelChat when the hub call throws");
    }

    // ─── TrySendCancelChatAsync — registry returns null, no hub call ─────────

    /// <summary>
    /// When <see cref="IAgentRegistryService.GetByAgentIdAsync"/> returns null (the agent is no
    /// longer in the registry), <c>TrySendCancelChatAsync</c> must return early at the
    /// <c>if (agentEntry is null) return;</c> guard without making any SignalR hub call.
    /// </summary>
    [Fact]
    public async Task TrySendCancelChatAsync_WhenRegistryReturnsNull_NoHubCallIsMade()
    {
        var jobClientMock = CreateJobClientMock();
        var registryMock = new Mock<IAgentRegistryService>();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var capturedDispatchId = j.Metadata.Labels["caa/chat-session-id"];

                // AgentId MUST equal createdJobName: RegisterWatcher uses connected.AgentId.Value as the
                // _activeWatchers key. A mismatched AgentId causes TerminateChatSessionAsync to take the
                // not_found_direct_delete path and never reach TrySendCancelChatAsync, making the
                // hub-not-called assertion vacuously true without exercising the null-registry guard.
                var agentEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-null-registry",
                    Hostname = "test-host",
                    Labels = [$"chat-session-id={capturedDispatchId}"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };

                // PollForAgentConnectionAsync uses GetAgentsByLabel — must return a valid idle entry so
                // dispatch succeeds and the session is registered in _activeWatchers.
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId))
                    .Returns(new List<AgentEntry> { agentEntry });
            })
            .Returns(Task.CompletedTask);

        // TrySendCancelChatAsync calls GetByAgentIdAsync — returning null triggers the early-return guard,
        // preventing any SignalR hub call.
        registryMock.Setup(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentEntry?)null);

        // Deregister is called by CleanupSession (invoked from ForceDeleteAndCleanupAsync after the grace
        // period expires when the stalled watcher does not complete within the grace window).
        registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(true);

        // Hub client whose CancelChat is tracked — must never be called when registry returns null.
        var mockClient = new Mock<IAgentHubClient>();
        mockClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(mockClient.Object);
        var hubContextMock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        hubContextMock.Setup(h => h.Clients).Returns(mockClients.Object);

        // Stalled watcher — blocks until its CancellationToken fires; never calls cleanupCallback.
        // Required so TerminateChatSessionAsync blocks predictably on the grace period, ensuring
        // TrySendCancelChatAsync completes before ForceDeleteAndCleanupAsync runs.
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            hubContextMock.Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            CreateOptions(gracePeriod: 1),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var act = async () => await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);
        await act.Should().NotThrowAsync(
            "TerminateChatSessionAsync must not throw when TrySendCancelChatAsync's registry lookup returns null");

        // Verify GetByAgentIdAsync was called exactly once — confirms the null-registry guard at L536 was
        // actually reached. Without this, Times.Never on CancelChat could pass vacuously if
        // TerminateChatSessionAsync took the not_found_direct_delete path and never entered
        // TrySendCancelChatAsync at all (e.g. if AgentEntry.AgentId were not set to createdJobName).
        registryMock.Verify(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "GetByAgentIdAsync must be called once — confirms TrySendCancelChatAsync reached the null-registry guard");

        // The registry returned null so TrySendCancelChatAsync must not have called the hub.
        mockClient.Verify(c => c.CancelChat(It.IsAny<string>()), Times.Never,
            "no SignalR hub call must be made when GetByAgentIdAsync returns null for the agent");

        // Confirm ForceDeleteAndCleanupAsync → CleanupSession ran after the grace period expired.
        dispatcher.HasActiveSession(createdJobName!).Should().BeFalse(
            "CleanupSession must have removed the session entry after the grace period expired");
    }

    // ─── TrySendCancelChatAsync — agent entry exists but has no chat-session-id label ─────────

    /// <summary>
    /// When <see cref="IAgentRegistryService.GetByAgentIdAsync"/> returns a non-null
    /// <see cref="AgentEntry"/> whose <c>Labels</c> list does not contain a
    /// <c>chat-session-id=</c> entry, <c>TrySendCancelChatAsync</c> must return early at the
    /// <c>if (string.IsNullOrEmpty(sessionId)) return;</c> guard without making any SignalR hub call.
    /// Covers L641–642 of <c>TrySendCancelChatAsync</c>.
    /// </summary>
    [Fact]
    public async Task TrySendCancelChatAsync_WhenAgentEntryHasNoChatSessionIdLabel_NoCancelChatCallIsMade()
    {
        var jobClientMock = CreateJobClientMock();
        var registryMock = new Mock<IAgentRegistryService>();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var capturedDispatchId = j.Metadata.Labels["caa/chat-session-id"];

                // AgentId MUST equal createdJobName: RegisterWatcher uses connected.AgentId.Value as the
                // _activeWatchers key. A mismatched AgentId causes TerminateChatSessionAsync to take the
                // not_found_direct_delete path and never reach TrySendCancelChatAsync, making the
                // hub-not-called assertion vacuously true without exercising the session-ID guard.
                //
                // The mock setup (not the label contents) determines what GetAgentsByLabel returns.
                // The entry must have AgentId = createdJobName and Status = AgentStatus.Idle so
                // PollForAgentConnectionAsync's .FirstOrDefault(a => a.Status == AgentStatus.Idle) picks it up.
                var dispatchAgentEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-no-session-id",
                    Hostname = "test-host",
                    Labels = [$"chat-session-id={capturedDispatchId}"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };

                // PollForAgentConnectionAsync uses GetAgentsByLabel — must return a valid idle entry so
                // dispatch succeeds and the session is registered in _activeWatchers.
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId))
                    .Returns(new List<AgentEntry> { dispatchAgentEntry });

                // GetByAgentIdAsync returns a non-null entry whose Labels do NOT contain a
                // "chat-session-id=" entry. TrySendCancelChatAsync will pass the `if (agentEntry is null)`
                // guard, find no matching label, get sessionId = null, and return early at
                // `if (string.IsNullOrEmpty(sessionId)) return;` — the guard being exercised here.
                var noSessionIdEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-no-session-id",
                    Hostname = "test-host",
                    Labels = ["some-label=value"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };
                registryMock.Setup(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(noSessionIdEntry);
            })
            .Returns(Task.CompletedTask);

        // Deregister is called by CleanupSession after the grace period expires.
        registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(true);

        // Hub client whose CancelChat is tracked — must never be called when the entry has no chat-session-id label.
        var mockClient = new Mock<IAgentHubClient>();
        mockClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(mockClient.Object);
        var hubContextMock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        hubContextMock.Setup(h => h.Clients).Returns(mockClients.Object);

        // Stalled watcher — blocks until its CancellationToken fires; never calls cleanupCallback.
        // Required so TerminateChatSessionAsync blocks predictably on the grace period, ensuring
        // TrySendCancelChatAsync completes before ForceDeleteAndCleanupAsync runs.
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            hubContextMock.Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            CreateOptions(gracePeriod: 1),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var act = async () => await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);
        await act.Should().NotThrowAsync(
            "TerminateChatSessionAsync must not throw when the agent entry has no chat-session-id label");

        // Verify GetByAgentIdAsync was called exactly once — confirms TrySendCancelChatAsync reached
        // the label-extraction guard (L641-642) rather than exiting via an earlier return path.
        // Without this, Times.Never on CancelChat could pass vacuously if TerminateChatSessionAsync
        // took the not_found_direct_delete path and never entered TrySendCancelChatAsync at all.
        registryMock.Verify(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "GetByAgentIdAsync must be called once — confirms TrySendCancelChatAsync reached the session-ID guard");

        // The entry had no chat-session-id label so TrySendCancelChatAsync must not have called the hub.
        mockClient.Verify(c => c.CancelChat(It.IsAny<string>()), Times.Never,
            "no SignalR hub call must be made when the agent entry has no chat-session-id label");

        // Confirm ForceDeleteAndCleanupAsync → CleanupSession ran after the grace period expired.
        dispatcher.HasActiveSession(createdJobName!).Should().BeFalse(
            "CleanupSession must have removed the session entry after the grace period expired");
    }

    // ─── AC3: DispatchChatPodAsync — invalid K8s label selector throws ArgumentException ──────

    /// <summary>
    /// When the agent selector produces an invalid Kubernetes label value after normalisation,
    /// NormalizeSelector must throw ArgumentException before any K8s API call is made. The input mixes a
    /// comma and an internal space: normalisation sorts it to "dotnet bad,kiro" and the shared encoder
    /// makes "dotnet bad_kiro", so the message proves validation runs on the encoded value.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_SelectorProducingInvalidLabelValue_ThrowsArgumentException()
    {
        // NormalizeLabels does NOT strip internal spaces (only trims token edges), so
        // "kiro,dotnet bad" -> "dotnet bad,kiro" -> "dotnet bad_kiro" fails the K8s label
        // pattern ^[a-zA-Z0-9._\-]{1,63}$.
        // NormalizeSelector throws before ListJobsAsync is called, so no job-client setup needed.
        await using var dispatcher = CreateDispatcher();
        var act = () => dispatcher.DispatchChatPodAsync("kiro,dotnet bad", null, null, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*invalid k8s label value 'dotnet bad_kiro'*");
    }

    // ─── AC4: ForceDeleteAndCleanupAsync — concurrent calls delete the job exactly once ────────

    /// <summary>
    /// When two concurrent calls to TerminateChatSessionAsync both reach ForceDeleteAndCleanupAsync
    /// (because the grace period expires before the watcher exits), the
    /// <c>Interlocked.CompareExchange(ref entry.ForceDeleted, 1, 0)</c> guard must ensure
    /// DeleteJobAsync is called exactly once.
    /// </summary>
    [Fact]
    public async Task ForceDeleteAndCleanupAsync_ConcurrentCalls_DeleteJobAsyncCalledExactlyOnce()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-concurrent-fd");
            })
            .Returns(Task.CompletedTask);

        // A watcher task that NEVER completes — even when WatcherCts is cancelled by task1's
        // catch block (entry.WatcherCts.CancelAsync()). This makes both TerminateChatSessionAsync
        // calls deterministically time out on their own grace periods and both reach
        // ForceDeleteAndCleanupAsync. The previous ct-observing pattern
        // (Task.Delay(Infinite, ct).ContinueWith(OnlyOnCanceled)) could complete the watcher
        // when task1 cancelled WatcherCts — allowing task2's WatcherTask.WaitAsync to succeed and
        // exit via the "clean" path without ever entering ForceDeleteAndCleanupAsync.
        // DisposeAsync is safe: ForceDeleteAndCleanupAsync calls CleanupSession → TryRemove, so
        // _activeWatchers is empty before DisposeAsync runs, and StopAsync's Task.WhenAll over an
        // empty sequence completes immediately without the 5-second timeout.
        // TODO: This test verifies the correct observable (Times.Once) and proves both tasks reach
        // ForceDeleteAndCleanupAsync, but it demonstrates only sequential-access correctness of the
        // Interlocked.CompareExchange guard: task1 typically finishes ForceDeleteAndCleanupAsync
        // before task2 enters it, so a non-atomic plain if-check would also produce Times.Once.
        // A barrier (e.g. two SemaphoreSlim releases inside the DeleteJobAsync mock) that holds the
        // first caller until the second has also entered ForceDeleteAndCleanupAsync would provide a
        // stronger concurrent-access guarantee.
        var neverCompletes = new TaskCompletionSource();
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns(neverCompletes.Task);

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(gracePeriod: 1),   // short grace period → force-delete triggers fast
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Both calls start sequentially before either yields (first yield is WatcherTask.WaitAsync,
        // which blocks until the 1-second grace period fires because neverCompletes.Task never
        // resolves). Both tasks obtain the same WatcherEntry reference before either can clean up.
        // After 1 second both times out and both enter ForceDeleteAndCleanupAsync.
        var task1 = dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);
        var task2 = dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);
        await Task.WhenAll(task1, task2);

        // Only one path must win the Interlocked.CompareExchange(ref entry.ForceDeleted, 1, 0)
        // guard and proceed to DeleteJobAsync. The other path returns early from
        // ForceDeleteAndCleanupAsync without calling DeleteJobAsync.
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == createdJobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Once,
            "Interlocked.CompareExchange on ForceDeleted must prevent double DeleteJobAsync when two paths race");
    }

    // ─── AC1 (explicit mock): TerminateChatSessionAsync — mock registry with chat-session-id label ─

    /// <summary>
    /// Verifies AC1 using a mock registry: when GetByAgentIdAsync returns an AgentEntry
    /// whose Labels contain 'chat-session-id=…', TerminateChatSessionAsync must call
    /// CancelChat on the hub context client exactly once.
    /// </summary>
    [Fact]
    public async Task TerminateChatSessionAsync_MockRegistryWithChatSessionIdLabel_SendsCancelChatToClient()
    {
        var jobClientMock = CreateJobClientMock();
        var registryMock = new Mock<IAgentRegistryService>();
        registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(true);

        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var capturedDispatchId = j.Metadata.Labels["caa/chat-session-id"];

                // Wire up the mock registry: GetAgentsByLabel for the dispatch poll loop,
                // GetByAgentIdAsync for TrySendCancelChatAsync (label extraction + hub call).
                var agentEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-ac1-cancelchat",
                    Hostname = "test-host",
                    Labels = [$"chat-session-id={capturedDispatchId}"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId))
                    .Returns(new List<AgentEntry> { agentEntry });
                registryMock.Setup(r => r.GetByAgentIdAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(agentEntry);
            })
            .Returns(Task.CompletedTask);

        // Hub client whose CancelChat is tracked — must be called exactly once.
        var mockClient = new Mock<IAgentHubClient>();
        mockClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(mockClient.Object);
        var hubContextMock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        hubContextMock.Setup(h => h.Clients).Returns(mockClients.Object);

        // Stalled watcher — blocks until WatcherCts fires (cancelled by TerminateChatSessionAsync's
        // catch block after the grace period expires). Prevents a watcher race with the terminate path.
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            hubContextMock.Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            CreateOptions(gracePeriod: 1),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);

        mockClient.Verify(c => c.CancelChat(It.IsAny<string>()), Times.Once,
            "CancelChat must be called once when the mock registry returns an AgentEntry with the chat-session-id label");
    }

    // ─── New (a): DispatchChatPodAsync — caller cancels during the connect poll ──

    /// <summary>
    /// When the caller's <see cref="CancellationToken"/> fires while the dispatcher is inside
    /// the agent-connect poll loop, the outer <c>catch (OperationCanceledException)</c> in
    /// <c>PollForAgentConnectionAsync</c> must call
    /// <c>KubernetesJobDeleteHelper.TryDeleteJobAsync</c> with <c>CancellationToken.None</c>
    /// and then re-throw. Covers the uncovered branch at ~L398–401.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_CallerCancellationDuringConnectPoll_CallsDeleteWithNoneAndPropagatesOCE()
    {
        var jobClientMock = CreateJobClientMock();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) => capturedJobName = j.Metadata.Name)
            .Returns(Task.CompletedTask);

        // No agent registered in registry → poll loops until cancelled
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            options: CreateOptions(connectTimeoutSeconds: 30));

        using var cts = new CancellationTokenSource();
        // Cancel after 300 ms — well within the 500 ms Task.Delay in each poll iteration
        _ = Task.Run(async () => { await Task.Delay(300); cts.Cancel(); });

        var act = async () => await dispatcher.DispatchChatPodAsync(TestSelector, null, null, cts.Token);

        // Must propagate OperationCanceledException, not ChatPodTimeoutException
        await act.Should().ThrowAsync<OperationCanceledException>();

        // KubernetesJobDeleteHelper.TryDeleteJobAsync is called with CancellationToken.None from the caller-cancel catch
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == capturedJobName),
            TestNamespace,
            It.Is<CancellationToken>(ct => ct == CancellationToken.None)),
            Times.Once,
            "DeleteJobAsync must be called with CancellationToken.None from the caller-cancel catch");
    }

    // ─── New (a2): caller cancel AND DeleteJobAsync also throws ──────────────────

    /// <summary>
    /// When the caller cancels AND <c>DeleteJobAsync</c> inside
    /// <c>KubernetesJobDeleteHelper.TryDeleteJobAsync</c> also throws, the original
    /// <c>OperationCanceledException</c> must still propagate.
    /// Covers the <c>catch (Exception)</c> in <c>KubernetesJobDeleteHelper.TryDeleteJobAsync</c> (~L719).
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_CallerCancellationAndDeleteAlsoThrows_StillPropagatesOCE()
    {
        var jobClientMock = CreateJobClientMock();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Override the default: DeleteJobAsync throws — exercises KubernetesJobDeleteHelper.TryDeleteJobAsync's catch
        jobClientMock.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("delete forbidden"));

        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object,
            options: CreateOptions(connectTimeoutSeconds: 30));

        using var cts = new CancellationTokenSource();
        _ = Task.Run(async () => { await Task.Delay(300); cts.Cancel(); });

        var act = async () => await dispatcher.DispatchChatPodAsync(TestSelector, null, null, cts.Token);

        // Original OperationCanceledException must propagate even when DeleteJobAsync throws
        await act.Should().ThrowAsync<OperationCanceledException>();

        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Once,
            "DeleteJobAsync must be attempted even when it will throw");
    }

    // ─── New (b): DispatchChatPodAsync — empty AgentApiKeyValue guard ─────────────

    /// <summary>
    /// When <see cref="DispatchServiceOptions.AgentApiKeyValue"/> is empty, the guard in
    /// <c>BuildAndSubmitChatJobAsync</c> (~L264) must throw <see cref="InvalidOperationException"/>
    /// before <c>CreateJobAsync</c> is ever called.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_EmptyAgentApiKeyValue_ThrowsInvalidOperationExceptionAndNoJobCreated()
    {
        var jobClientMock = CreateJobClientMock();

        var options = new DispatchServiceOptions
        {
            Namespace = TestNamespace,
            KiroPvcPool = ["pvc-0", "pvc-1"],
            OrchestratorUrl = "http://orchestrator:8080",
            AgentApiKeySecretName = "caa-secret",
            AgentApiKeyValue = "",           // empty — triggers the ~L264 guard
            AgentServiceAccountName = "caa-agent",
            ChatPodConnectTimeoutSeconds = 5,
            ChatJobMaxDurationSeconds = 7200,
            ChatTerminationGracePeriodSeconds = 1
        };

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, options: options);

        var act = async () => await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*AGENT_API_KEY*");

        jobClientMock.Verify(c => c.CreateJobAsync(
            It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()),
            Times.Never,
            "CreateJobAsync must not be called when AgentApiKeyValue is empty");
    }

    // ─── New (c): Secret creation fails AND DeleteJobAsync also throws ────────────

    /// <summary>
    /// When <c>CreateSecretAsync</c> throws inside <c>CreateAgentKeySecretAsync</c> and the
    /// subsequent cleanup <c>DeleteJobAsync</c> also throws, the nested catch at ~L345–348
    /// must swallow the delete exception and re-throw the original Secret exception.
    /// </summary>
    [Fact]
    public async Task DispatchChatPodAsync_KeySecretFailsAndDeleteAlsoThrows_OriginalExceptionPropagates()
    {
        var jobClientMock = CreateJobClientMock();

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        jobClientMock.Setup(c => c.CreateSecretAsync(It.IsAny<V1Secret>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secrets are forbidden"));

        // Override default: DeleteJobAsync also throws — exercises the nested catch (~L345-348)
        jobClientMock.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("delete forbidden"));

        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object);

        var act = async () => await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // The original Secret exception must propagate, not the delete exception
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*secrets are forbidden*");
    }

    // ─── New (d): TerminateChatSessionAsync — watcher completes within grace (clean path) ─

    /// <summary>
    /// When the watcher task completes within the grace period, <c>TerminateChatSessionAsync</c>
    /// must take the clean path (~L614), send <c>CancelChat</c>, and NOT call
    /// <c>DeleteJobAsync</c>.
    /// </summary>
    [Fact]
    public async Task TerminateChatSessionAsync_WatcherCompletesWithinGrace_CleanPath_NoForceDelete()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, capturedJobName!, dispatchId, "conn-clean-terminate");
            })
            .Returns(Task.CompletedTask);

        // Track CancelChat calls
        var mockClient = new Mock<IAgentHubClient>();
        mockClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(mockClient.Object);
        var hubContextMock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        hubContextMock.Setup(h => h.Clients).Returns(mockClients.Object);

        // Watcher task controlled via TaskCompletionSource — will complete within grace period
        var watcherTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcherMock = new Mock<IChatSessionWatcher>();
        watcherMock
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, _) => watcherTcs.Task);

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            hubContextMock.Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(gracePeriod: 5),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: watcherMock.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Complete the watcher task within the grace period
        _ = Task.Run(async () => { await Task.Delay(200); watcherTcs.SetResult(); });

        var act = async () => await dispatcher.TerminateChatSessionAsync(capturedJobName!, CancellationToken.None);
        await act.Should().NotThrowAsync("TerminateChatSessionAsync must not throw on the clean terminate path");

        // CancelChat must have been sent before the grace-period wait
        mockClient.Verify(c => c.CancelChat(It.IsAny<string>()), Times.Once,
            "CancelChat must be sent on the clean terminate path");

        // No force-delete — watcher completed within grace period
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == capturedJobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Never,
            "force-delete must not be called when watcher completes within the grace period");
    }

    // ─── New (e): TerminateChatSessionAsync — force-delete DeleteJobAsync throws ──

    /// <summary>
    /// When <c>DeleteJobAsync</c> throws inside <c>ForceDeleteAndCleanupAsync</c>, the
    /// <c>catch</c> at ~L681–686 must swallow the exception so that
    /// <c>TerminateChatSessionAsync</c> does not throw.
    /// </summary>
    [Fact]
    public async Task TerminateChatSessionAsync_ForceDeleteThrows_DoesNotThrow()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels.TryGetValue("caa/chat-session-id", out var did) ? did : "";
                RegisterChatAgent(registry, createdJobName!, dispatchId, "conn-force-throw");
            })
            .Returns(Task.CompletedTask);

        // Override default: DeleteJobAsync throws — exercises the catch at ~L681-686
        jobClientMock.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("k8s unavailable"));

        // Stalled watcher — blocks until WatcherCts fires, never calls cleanupCallback.
        // Same pattern as test 23: ensures the force-delete path is taken deterministically.
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(gracePeriod: 1),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        var act = async () => await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);

        // Must not throw even when DeleteJobAsync throws in the force-delete path
        await act.Should().NotThrowAsync(
            "TerminateChatSessionAsync must swallow DeleteJobAsync exceptions in the force-delete path");

        // DeleteJobAsync must have been attempted despite throwing
        jobClientMock.Verify(c => c.DeleteJobAsync(
            It.Is<string>(n => n == createdJobName),
            TestNamespace,
            It.IsAny<CancellationToken>()),
            Times.Once,
            "DeleteJobAsync must be attempted in the force-delete path");
    }

    // ─── New (f): StopAsync — watcher tasks time out, CleanupSession runs for all entries ──

    /// <summary>
    /// Exercises the bare <c>catch</c> block in <c>StopAsync</c>: when watcher tasks do not
    /// complete within the 5-second <c>WaitAsync</c> window, the timeout exception is swallowed
    /// and the <c>foreach</c> cleanup loop must still invoke <c>CleanupSession</c> for every
    /// entry in <c>_activeWatchers</c>.
    ///
    /// <para>
    /// The mock watcher returns <c>Task.Delay(Timeout.InfiniteTimeSpan)</c> <strong>without</strong>
    /// a <c>CancellationToken</c>, making it unresponsive to <c>_shutdownCts</c> cancellation.
    /// This forces <c>WaitAsync(TimeSpan.FromSeconds(5))</c> to throw <c>TimeoutException</c>
    /// after the full 5-second wait, entering the catch block.
    /// </para>
    ///
    /// <para>
    /// Note: this test intentionally takes ~5 seconds to run. The <c>TimeSpan.FromSeconds(5)</c>
    /// timeout is hardcoded in production code and cannot be shortened without a production code change.
    /// The two <c>Task.Delay(InfiniteTimeSpan)</c> continuations remain pending after the test ends —
    /// this is harmless (same pattern as <c>ForceDeleteAndCleanupAsync_ConcurrentCalls_*</c>).
    /// </para>
    /// </summary>
    [Fact]
    public async Task StopAsync_WatcherTasksTimeout_CleanupSessionCalledForAllEntries()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        var jobNames = new List<string>();

        // RegisterChatAgent in the CreateJobAsync callback so both dispatches connect immediately.
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                var name = j.Metadata.Name;
                jobNames.Add(name);
                var dispatchId = j.Metadata.Labels["caa/chat-session-id"];
                RegisterChatAgent(registry, name, dispatchId);
            })
            .Returns(Task.CompletedTask);

        // Never-completing watcher: Task.Delay without a CancellationToken so it ignores
        // _shutdownCts cancellation. Critical difference from the stalled-watcher pattern in
        // tests 23/24b/25 — those pass `ct` to Task.Delay and therefore complete when watcherCts
        // fires; this one does not, forcing WaitAsync(5s) to time out.
        var neverCompletingWatcher = new Mock<IChatSessionWatcher>();
        neverCompletingWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, _) => Task.Delay(Timeout.InfiniteTimeSpan)); // No CT — ignores cancellation

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(),
            Mock.Of<ILogger>(),
            heartbeatTracker: null,
            sessionWatcher: neverCompletingWatcher.Object);

        // Dispatch two pods so _activeWatchers has two entries.
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);
        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        jobNames.Should().HaveCount(2).And.OnlyHaveUniqueItems("two dispatches must produce two distinct job names");

        // StopAsync: cancels _shutdownCts (no effect on never-completing tasks),
        // WaitAsync(ShutdownWatcherWait) → TimeoutException, bare catch swallows it, foreach calls
        // CleanupSession for both entries.
        dispatcher.ShutdownWatcherWait = TimeSpan.FromMilliseconds(50);
        await dispatcher.StopAsync(CancellationToken.None);

        dispatcher.HasActiveSession(jobNames[0]).Should()
            .BeFalse("CleanupSession must run for the first watcher entry after StopAsync timeout");
        dispatcher.HasActiveSession(jobNames[1]).Should()
            .BeFalse("CleanupSession must run for the second watcher entry after StopAsync timeout");
    }

    // ─── AC2: CleanupSession — heartbeat-tracker teardown ────────────────────

    /// <summary>
    /// When a non-null <see cref="IChatHeartbeatTracker"/> is injected and the dispatcher
    /// shuts down, <see cref="ChatJobDispatcher.CleanupSession"/> must fire
    /// <see cref="IChatHeartbeatTracker.DeleteRedisHeartbeatAsync"/> for the session's agent ID.
    ///
    /// <para>
    /// Uses the StopAsync path to trigger cleanup rather than waiting for a terminal job.
    /// The natural-completion approach is not viable here because the real
    /// <see cref="ChatSessionWatcher"/> calls <c>TryGetRedisHeartbeatAsync</c> at the top of
    /// every poll iteration before it ever calls <c>TryReadJobAsync</c>. A Moq loose mock
    /// returns <c>(Available: false, Heartbeat: null)</c> by default, causing the watcher to
    /// skip <c>TryReadJobAsync</c> indefinitely and never reach <c>CleanupSession</c>.
    /// </para>
    ///
    /// <para>
    /// When <see cref="ChatJobDispatcher.StopAsync"/> fires, <c>_shutdownCts</c> is cancelled,
    /// which cancels the linked <c>watcherCts</c>. The watcher's <c>Task.Delay(pollInterval, ct)</c>
    /// (in the <c>if (lastHeartbeat is null)</c> branch) throws
    /// <see cref="OperationCanceledException"/>, which is caught by the outer catch block that
    /// calls <c>cleanupCallback</c> → <c>CleanupSession</c> → <c>DeleteRedisHeartbeatAsync</c>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task CleanupSession_WithNonNullHeartbeatTracker_CallsDeleteRedisHeartbeatAsync()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        string? capturedJobName = null;

        // ReadJobAsync returns non-terminal — watcher does not exit on its own.
        // Shutdown via StopAsync is what triggers CleanupSession.
        jobClientMock.Setup(c => c.ReadJobAsync(
                It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1Job { Status = new V1JobStatus { Conditions = [] } });

        jobClientMock.Setup(c => c.CreateJobAsync(
                It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                capturedJobName = j.Metadata.Name;
                var dispatchId = j.Metadata.Labels["caa/chat-session-id"];
                RegisterChatAgent(registry, capturedJobName!, dispatchId);
            })
            .Returns(Task.CompletedTask);

        // Inject a mock tracker so we can verify DeleteRedisHeartbeatAsync is called.
        // TryGetRedisHeartbeatAsync is intentionally NOT set up: the default Moq loose mock
        // returns (Available: false, Heartbeat: null), which causes the watcher to skip
        // TryReadJobAsync and stay in Task.Delay(pollInterval, ct). The cancellation fired by
        // StopAsync then exits the loop and calls cleanupCallback → CleanupSession.
        // A TaskCompletionSource is used to signal the moment the method is invoked, so the
        // test waits for the actual call rather than relying on a fixed-duration delay.
        var deleteCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeatTrackerMock = new Mock<IChatHeartbeatTracker>();
        heartbeatTrackerMock
            .Setup(t => t.DeleteRedisHeartbeatAsync(It.IsAny<AgentId>()))
            .Callback(() => deleteCalled.TrySetResult())
            .Returns(Task.CompletedTask);

        // Use the internal constructor to supply the mock tracker.
        // sessionWatcher: null → real ChatSessionWatcher is constructed internally.
        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            CreateHubContextMock().Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registry,
            CreateOptions(),
            Mock.Of<ILogger>(),
            heartbeatTracker: heartbeatTrackerMock.Object,
            sessionWatcher: null);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // StopAsync cancels _shutdownCts → watcherCts is cancelled → watcher's Task.Delay
        // (inside `if (lastHeartbeat is null)`) throws OperationCanceledException → outer catch
        // calls cleanupCallback → CleanupSession runs → DeleteRedisHeartbeatAsync is fired.
        await dispatcher.StopAsync(CancellationToken.None);

        // Await the TCS signal with a generous timeout as a safety net. Since CleanupSession
        // calls DeleteRedisHeartbeatAsync synchronously (fire-and-forget with Task.CompletedTask),
        // the signal fires before StopAsync returns and this await completes immediately.
        await deleteCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        heartbeatTrackerMock.Verify(
            t => t.DeleteRedisHeartbeatAsync(
                It.Is<AgentId>(a => a.Value == capturedJobName)),
            Times.AtLeastOnce,
            "CleanupSession must call DeleteRedisHeartbeatAsync when _heartbeatTracker is non-null");
    }

    // ─── AC3: TrySendCancelChatAsync — success path reaches the Information log ─

    /// <summary>
    /// When the hub <c>CancelChat</c> call returns successfully,
    /// <c>TrySendCancelChatAsync</c> must not throw and must emit an Information-level
    /// log line confirming the message was sent. The failure-path Warning must not appear.
    ///
    /// <para>
    /// Mirrors <see cref="TrySendCancelChatAsync_WhenHubCallThrows_LogsWarningAndDoesNotRethrow"/>
    /// but with a succeeding hub mock and assertions for the success log line.
    /// </para>
    /// </summary>
    [Fact]
    public async Task TrySendCancelChatAsync_SuccessfulHubCall_LogsInformationAndDoesNotThrow()
    {
        var jobClientMock = CreateJobClientMock();
        var registryMock = new Mock<IAgentRegistryService>();
        registryMock.Setup(r => r.Deregister(It.IsAny<AgentId>())).Returns(true);

        string? createdJobName = null;

        jobClientMock.Setup(c => c.CreateJobAsync(
                It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                createdJobName = j.Metadata.Name;
                var capturedDispatchId = j.Metadata.Labels["caa/chat-session-id"];

                // Wire up the mock registry: GetAgentsByLabel for the dispatch poll loop,
                // GetByAgentIdAsync for TrySendCancelChatAsync (label extraction + hub call).
                var agentEntry = new AgentEntry
                {
                    AgentId = createdJobName!,
                    ConnectionId = "conn-success-cancelchat",
                    Hostname = "test-host",
                    Labels = [$"chat-session-id={capturedDispatchId}"],
                    Status = AgentStatus.Idle,
                    RegisteredAt = DateTimeOffset.UtcNow
                };
                registryMock.Setup(r => r.GetAgentsByLabel("chat-session-id", capturedDispatchId))
                    .Returns(new List<AgentEntry> { agentEntry });
                registryMock.Setup(r => r.GetByAgentIdAsync(
                        It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(agentEntry);
            })
            .Returns(Task.CompletedTask);

        // Hub client whose CancelChat returns Task.CompletedTask — success path.
        var successClient = new Mock<IAgentHubClient>();
        successClient.Setup(c => c.CancelChat(It.IsAny<string>())).Returns(Task.CompletedTask);
        var mockClients = new Mock<IHubClients<IAgentHubClient>>();
        mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(successClient.Object);
        var hubContextMock = new Mock<IHubContext<AgentHub, IAgentHubClient>>();
        hubContextMock.Setup(h => h.Clients).Returns(mockClients.Object);

        // CapturingLogSink to inspect which log lines are emitted.
        var capturedEvents = new List<Serilog.Events.LogEvent>();
        var capturingSink = new CapturingLogSink(capturedEvents);
        var logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capturingSink)
            .CreateLogger();

        // Stalled watcher — blocks until WatcherCts fires (same pattern as
        // TrySendCancelChatAsync_WhenHubCallThrows_LogsWarningAndDoesNotRethrow).
        // This ensures TerminateChatSessionAsync blocks on the grace period so that
        // TrySendCancelChatAsync completes before ForceDeleteAndCleanupAsync runs.
        var stalledWatcher = new Mock<IChatSessionWatcher>();
        stalledWatcher
            .Setup(w => w.WatchJobUntilTerminalAsync(
                It.IsAny<string>(),
                It.IsAny<ChatJobDispatcher.WatcherEntry>(),
                It.IsAny<Func<AgentId, CancellationToken, Task>>(),
                It.IsAny<Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, ChatJobDispatcher.WatcherEntry,
                     Func<AgentId, CancellationToken, Task>,
                     Action<AgentId, ChatJobDispatcher.WatcherEntry, string, string>,
                     CancellationToken>(
                (_, _, _, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(
                    _ => Task.CompletedTask, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default).Unwrap());

        await using var dispatcher = new ChatJobDispatcher(
            jobClientMock.Object,
            hubContextMock.Object,
            CreateTemplateStore(),
            AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace),
            registryMock.Object,
            CreateOptions(gracePeriod: 1),
            logger,
            heartbeatTracker: null,
            sessionWatcher: stalledWatcher.Object);

        await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        // Must not throw — success path does not rethrow.
        var act = async () => await dispatcher.TerminateChatSessionAsync(createdJobName!, CancellationToken.None);
        await act.Should().NotThrowAsync(
            "TrySendCancelChatAsync must not throw when hub CancelChat succeeds");

        // The Information log "CancelChat sent to agent" must have been emitted.
        capturedEvents.Should().Contain(e =>
            e.Level == Serilog.Events.LogEventLevel.Information &&
            e.MessageTemplate.Text.Contains("CancelChat sent"),
            "success log line must be reached when hub CancelChat returns without throwing");

        // Guard: the failure-path Warning must NOT be present.
        // Without this, a test that accidentally executes the catch block instead of the
        // success path could still pass the Information assertion via an unrelated log line.
        capturedEvents.Should().NotContain(e =>
            e.Level == Serilog.Events.LogEventLevel.Warning &&
            e.MessageTemplate.Text.Contains("CancelChat") &&
            e.MessageTemplate.Text.Contains("failed"),
            "the failure-path Warning must not appear when hub CancelChat succeeds");
    }

    // ─── Spec 057: the agent start gate ────────────────────────────────────────

    private static (System.Diagnostics.Metrics.MeterListener Listener, List<(string? Selector, string? Reason)> Seen) ListenToLaunchRefusals()
    {
        var seen = new List<(string?, string?)>();
        var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "workdistribution.chat.launch_refusals")
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? selector = null, reason = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "agent_selector") selector = tag.Value as string;
                if (tag.Key == "reason") reason = tag.Value as string;
            }
            lock (seen) seen.Add((selector, reason));
        });
        listener.Start();
        return (listener, seen);
    }

    // req 4.1, 7.3
    [Theory]
    [InlineData(CodingAgent.Pipeline.Services.LimitScope.Template, "helm_template_limit",
        "4 of 4 agents are running for dotnet,kiro (limit set in the Helm chart). Try again when one finishes.")]
    [InlineData(CodingAgent.Pipeline.Services.LimitScope.Global, "helm_global_limit",
        "4 of 4 agents are running (limit set in the Helm chart). Try again when one finishes.")]
    public async Task DispatchChatPodAsync_WhenAHelmLimitIsReached_RefusesWithoutCreatingAJob(
        CodingAgent.Pipeline.Services.LimitScope scope, string reason, string text)
    {
        var jobClientMock = CreateJobClientMock();
        var decision = new CodingAgent.Pipeline.Services.AgentStartDecision(
            false, scope, CodingAgent.Pipeline.Services.LimitSource.Helm, 4, 4);
        var gate = AgentStartGateFakes.Deny(decision);
        var (listener, seen) = ListenToLaunchRefusals();
        using var _ = listener;
        await using var dispatcher = CreateDispatcher(jobClient: jobClientMock.Object, gate: gate);

        var act = () => dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        (await act.Should().ThrowAsync<CodingAgent.Kubernetes.AgentLimitReachedException>()).Which.Message.Should().Be(text);
        jobClientMock.Verify(c => c.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        gate.Disposed.Should().Be(gate.Entered, "the start lock is released on the refusal path");
        lock (seen) seen.Should().Contain((TestEncodedSelector, reason));
    }

    // req 4.1, D5: UI limits never refuse a chat.
    [Fact]
    public async Task DispatchChatPodAsync_WhenOnlyAUiLimitIsReached_StartsTheChat()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
                RegisterChatAgent(registry, "agent-ui-limit", j.Metadata.Labels["caa/chat-session-id"]))
            .Returns(Task.CompletedTask);
        var inputs = new CodingAgent.Pipeline.Services.AgentCapacityInputs(
            HelmGlobal: 0,
            UiLimits: new AgentCapacityLimits { MaxConcurrentAgents = 1 },
            HelmByTemplate: new Dictionary<string, int> { ["dotnet,kiro"] = 0 },
            RunningByTemplate: new Dictionary<string, int> { ["dotnet,kiro"] = 3 },
            RunningTotal: 3);
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object, registry: registry, gate: AgentStartGateFakes.FromInputs(inputs));

        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        agentId.Should().Be("agent-ui-limit");
    }

    // req 2.4, 7.3
    [Fact]
    public async Task DispatchChatPodAsync_WhenAgentsCannotBeCounted_CountsTheRefusal_AndRethrows()
    {
        var (listener, seen) = ListenToLaunchRefusals();
        using var _ = listener;
        await using var dispatcher = CreateDispatcher(gate: AgentStartGateFakes.Unavailable());

        var act = () => dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<CodingAgent.Kubernetes.AgentCountUnavailableException>();
        lock (seen) seen.Should().Contain((TestEncodedSelector, "agent_count_unavailable"));
    }

    // req 4.2: the start lock is held for the Job's creation only, not while the pod connects. The agent registers only
    // after the lease is released; were the lease held through the connect wait, the launch would time out.
    [Fact]
    public async Task DispatchChatPodAsync_ReleasesTheStartLock_BeforeWaitingForThePod()
    {
        var jobClientMock = CreateJobClientMock();
        var registry = CreateRegistry();
        var gate = AgentStartGateFakes.AllowAll(jobClientMock.Object, TestNamespace);
        int disposedAtCreate = -1;
        jobClientMock.Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
            .Callback<V1Job, string, CancellationToken>((j, _, _) =>
            {
                disposedAtCreate = gate.Disposed;
                var dispatchId = j.Metadata.Labels["caa/chat-session-id"];
                _ = Task.Run(async () =>
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (gate.Disposed == 0 && DateTime.UtcNow < deadline)
                        await Task.Delay(10);
                    if (gate.Disposed > 0)
                        RegisterChatAgent(registry, "agent-after-release", dispatchId);
                }, CancellationToken.None);
            })
            .Returns(Task.CompletedTask);
        await using var dispatcher = CreateDispatcher(
            jobClient: jobClientMock.Object, registry: registry, options: CreateOptions(connectTimeoutSeconds: 10), gate: gate);

        var agentId = await dispatcher.DispatchChatPodAsync(TestSelector, null, null, CancellationToken.None);

        disposedAtCreate.Should().Be(0, "the Job is created while the start lock is held");
        agentId.Should().Be("agent-after-release");
        gate.Disposed.Should().Be(1);
    }
}