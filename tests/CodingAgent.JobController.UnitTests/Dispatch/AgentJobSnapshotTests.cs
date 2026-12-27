using AwesomeAssertions;
using CodingAgent.Kubernetes;
using k8s.Models;
using Moq;
using Xunit;

namespace CodingAgent.JobController.UnitTests.Dispatch;

/// <summary>Spec 057 req 2.1, 2.2, DD1, DD2: counting running agent Jobs per job template.</summary>
public sealed class AgentJobSnapshotTests
{
    private const string Kiro = "dotnet,dotnet10,kiro";
    private const string Claude = "claude,dotnet,dotnet10";

    private static V1Job Job(string? selectorLabel, bool run, string? pvc = null, string? terminal = null)
    {
        var labels = new Dictionary<string, string> { ["app.kubernetes.io/component"] = "agent-job" };
        if (selectorLabel is not null) labels["caa/agent-selector"] = selectorLabel;
        if (run) labels["caa/work-item-id"] = Guid.NewGuid().ToString();
        return new V1Job
        {
            Metadata = new V1ObjectMeta { Name = $"caa-{Guid.NewGuid():N}"[..12], Labels = labels },
            Spec = new V1JobSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Spec = new V1PodSpec
                    {
                        Containers = [],
                        Volumes = pvc is null ? [] : [new V1Volume
                        {
                            Name = "creds",
                            PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvc }
                        }]
                    }
                }
            },
            Status = terminal is null ? new V1JobStatus() : new V1JobStatus
            {
                Conditions = [new V1JobCondition { Type = terminal, Status = "True" }]
            }
        };
    }

    private static async Task<AgentJobSnapshot> ReadAsync(IEnumerable<string> keys, params V1Job[] jobs)
    {
        var client = new Mock<IKubernetesJobClient>();
        client.Setup(c => c.ListJobsAsync("ns", AgentJobPvcs.AgentJobSelector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = jobs });
        return await AgentJobSnapshot.ReadAsync(client.Object, "ns", keys.ToList(), CancellationToken.None);
    }

    // req 2.1, 2.2
    [Fact]
    public async Task WhenJobsRun_ShouldCountRunsAndChatsPerTemplate_AndSkipEndedJobs()
    {
        var snapshot = await ReadAsync([Kiro, Claude],
            Job("dotnet.dotnet10.kiro", run: true),
            Job("dotnet.dotnet10.kiro", run: true),
            Job("dotnet.dotnet10.kiro", run: false),
            Job("claude.dotnet.dotnet10", run: true, terminal: "Complete"),
            Job("claude.dotnet.dotnet10", run: false, terminal: "Failed"));

        snapshot.Counts.ByTemplate[Kiro].Should().Be((2, 1));
        snapshot.Counts.ByTemplate[Claude].Should().Be((0, 0));
        snapshot.Counts.UnknownTemplate.Should().Be((0, 0));
        snapshot.Counts.Total.Should().Be(3);
    }

    // req 2.1: a missing label or one that matches no deployed template counts toward the total only.
    [Fact]
    public async Task WhenALabelIsMissingOrUnknown_ShouldCountItAsUnknownTemplate()
    {
        var snapshot = await ReadAsync([Kiro],
            Job(null, run: true),
            Job("old.template", run: false));

        snapshot.Counts.ByTemplate[Kiro].Should().Be((0, 0));
        snapshot.Counts.UnknownTemplate.Should().Be((1, 1));
        snapshot.Counts.Total.Should().Be(2);
    }

    // DD2: the transform is applied to the keys, so a key that contains a dot still maps.
    [Fact]
    public async Task WhenAKeyContainsADot_ShouldStillMapItsJobs()
    {
        var snapshot = await ReadAsync(["python3.12,kiro"], Job("python3.12.kiro", run: true));

        snapshot.Counts.ByTemplate["python3.12,kiro"].Should().Be((1, 0));
    }

    // req 1.4: the template without labels has the key "" and the label value "".
    [Fact]
    public async Task WhenTheTemplateHasNoLabels_ShouldMapTheEmptyLabel()
    {
        var snapshot = await ReadAsync([""], Job("", run: true));

        snapshot.Counts.ByTemplate[""].Should().Be((1, 0));
        snapshot.Counts.UnknownTemplate.Should().Be((0, 0));
    }

    // DD2: colliding keys share the Job's count; the total counts it once.
    [Fact]
    public async Task WhenTwoKeysGiveTheSameLabel_ShouldCountTheJobForBoth_AndTheTotalOnce()
    {
        var snapshot = await ReadAsync(["a.b", "a,b"], Job("a.b", run: true));

        snapshot.Counts.ByTemplate["a.b"].Should().Be((1, 0));
        snapshot.Counts.ByTemplate["a,b"].Should().Be((1, 0));
        snapshot.Counts.Total.Should().Be(1);
    }

    // DD1: the snapshot's held PVCs equal what AgentJobPvcs reports for the same Jobs.
    [Fact]
    public async Task HeldPvcs_ShouldEqualAgentJobPvcsForTheSameJobs()
    {
        var jobs = new[]
        {
            Job("dotnet.dotnet10.kiro", run: true, pvc: "pvc-0"),
            Job("dotnet.dotnet10.kiro", run: false, pvc: "pvc-1"),
            Job("dotnet.dotnet10.kiro", run: true, pvc: "pvc-2", terminal: "Complete"),
        };
        var client = new Mock<IKubernetesJobClient>();
        client.Setup(c => c.ListJobsAsync("ns", AgentJobPvcs.AgentJobSelector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = jobs });

        var snapshot = await AgentJobSnapshot.ReadAsync(client.Object, "ns", [Kiro], CancellationToken.None);
        var held = await AgentJobPvcs.ListHeldAsync(client.Object, "ns", CancellationToken.None);

        snapshot.HeldPvcs.Should().BeEquivalentTo(held);
        snapshot.HeldPvcs.Should().BeEquivalentTo(["pvc-0", "pvc-1"]);
    }

    private static V1Job FetchJob(string pvc, string? terminal = null)
    {
        var job = Job(selectorLabel: null, run: false, pvc: pvc, terminal: terminal);
        job.Metadata.Labels = new Dictionary<string, string> { ["app.kubernetes.io/component"] = "model-fetch" };
        return job;
    }

    private static Mock<IKubernetesJobClient> Client(V1Job[] agentJobs, V1Job[]? fetchJobs)
    {
        var client = new Mock<IKubernetesJobClient>();
        client.Setup(c => c.ListJobsAsync("ns", AgentJobPvcs.AgentJobSelector, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = agentJobs });
        if (fetchJobs is not null)
            client.Setup(c => c.ListJobsAsync("ns", AgentJobPvcs.ModelFetchSelector, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new V1JobList { Items = fetchJobs });
        return client;
    }

    // Spec 058 DD14, req 2.12: a running model-fetch Job holds its PVC but is not counted.
    [Fact]
    public async Task WhenAModelFetchJobRuns_ItsPvcIsHeld_AndTheCountsAreUnchanged_Spec058DD14()
    {
        var client = Client([Job("dotnet.dotnet10.kiro", run: true, pvc: "pvc-0")], [FetchJob("pvc-1")]);

        var snapshot = await AgentJobSnapshot.ReadAsync(client.Object, "ns", [Kiro], CancellationToken.None);
        var held = await AgentJobPvcs.ListHeldAsync(client.Object, "ns", CancellationToken.None);

        snapshot.Counts.Total.Should().Be(1);
        snapshot.Counts.ByTemplate[Kiro].Should().Be((1, 0));
        snapshot.Counts.UnknownTemplate.Should().Be((0, 0));
        snapshot.HeldPvcs.Should().BeEquivalentTo(["pvc-0", "pvc-1"]);
        held.Should().BeEquivalentTo(["pvc-0", "pvc-1"]);
    }

    // Spec 058 DD14: a finished model-fetch Job holds nothing.
    [Fact]
    public async Task WhenAModelFetchJobHasEnded_ItsPvcIsFree_Spec058DD14()
    {
        var client = Client([], [FetchJob("pvc-1", terminal: "Complete")]);

        var snapshot = await AgentJobSnapshot.ReadAsync(client.Object, "ns", [Kiro], CancellationToken.None);

        snapshot.HeldPvcs.Should().BeEmpty();
        (await AgentJobPvcs.ListHeldAsync(client.Object, "ns", CancellationToken.None)).Should().BeEmpty();
    }

    // Spec 058 DD14: a client that answers the model-fetch selector with null behaves as before.
    [Fact]
    public async Task WhenTheModelFetchListIsNull_TheSnapshotIsAsBefore_Spec058DD14()
    {
        var client = Client([Job("dotnet.dotnet10.kiro", run: false, pvc: "pvc-0")], fetchJobs: null);

        var snapshot = await AgentJobSnapshot.ReadAsync(client.Object, "ns", [Kiro], CancellationToken.None);

        snapshot.Counts.ByTemplate[Kiro].Should().Be((0, 1));
        snapshot.HeldPvcs.Should().BeEquivalentTo(["pvc-0"]);
    }

    // Issue #5053: a dispatch that finds its Job records the claim the Job mounts, ended Job or not.
    [Fact]
    public void MountedBy_ShouldListTheClaimsOfThePodTemplate_AndSkipOtherVolumes()
    {
        var job = Job("dotnet.dotnet10.kiro", run: true, pvc: "pvc-0", terminal: "Complete");
        job.Spec.Template.Spec.Volumes.Insert(0, new V1Volume { Name = "config", Secret = new V1SecretVolumeSource() });

        AgentJobPvcs.MountedBy(job).Should().Equal("pvc-0");
        AgentJobPvcs.MountedBy(new V1Job()).Should().BeEmpty();
    }

    [Fact]
    public void MountedBy_ShouldRejectNull()
    {
        var act = () => AgentJobPvcs.MountedBy(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task WhenTheListIsNull_ShouldCountNoJobs()
    {
        var client = new Mock<IKubernetesJobClient>();

        var snapshot = await AgentJobSnapshot.ReadAsync(client.Object, "ns", [Kiro], CancellationToken.None);

        snapshot.Counts.Total.Should().Be(0);
        snapshot.Counts.ByTemplate[Kiro].Should().Be((0, 0));
        snapshot.HeldPvcs.Should().BeEmpty();
    }

    [Fact]
    public void LabelCollisions_ShouldReturnOnlyGroupsOfTwoOrMore()
    {
        var collisions = AgentJobSnapshot.LabelCollisions(["a.b", "a,b", Kiro, Claude]);

        collisions.Should().ContainSingle().Which.Should().Equal("a,b", "a.b");
    }

    // Issue #4544: the shared chat label names are the K8s keys ChatJobDispatcher writes.
    [Fact]
    public void ChatJobLabelNames_ShouldBeTheK8sKeys()
    {
        AgentJobSnapshot.ChatSessionIdLabel.Should().Be("caa/chat-session-id");
        AgentJobSnapshot.ChatSelectorLabel.Should().Be("caa/chat-selector");
    }

    // Issue #4544: one shared encoding for the chat selector label and the agent_selector metric tag.
    [Theory]
    [InlineData("a,b,c", "a_b_c")]
    [InlineData("dotnet,kiro", "dotnet_kiro")]
    [InlineData("single", "single")]
    [InlineData("", "")]
    [InlineData("a.b", "a.b")]
    public void SelectorLabelValue_ShouldReplaceCommasWithUnderscores(string selector, string expected)
    {
        AgentJobSnapshot.SelectorLabelValue(selector).Should().Be(expected);
    }

    // Issue #4544: the agent-selector Job label keeps its dot encoding; the two encodings stay distinct.
    [Fact]
    public void AgentSelectorLabelValue_ShouldStillReplaceCommasWithDots()
    {
        AgentJobSnapshot.LabelValue("a,b,c").Should().Be("a.b.c");
    }
}
