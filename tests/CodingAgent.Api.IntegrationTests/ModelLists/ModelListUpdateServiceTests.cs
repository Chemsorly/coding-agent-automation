using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Health;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Web.TestUtilities;
using k8s.Models;
using Moq;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.ModelLists;

/// <summary>
/// Spec 058 DD3, DD9, req 2.8, 2.9, 8.1–8.3: <see cref="ModelListUpdateService"/> over a real
/// <see cref="ModelFetchJobService"/> with a faked Kubernetes client and agent answer.
/// </summary>
public sealed class ModelListUpdateServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    // Counter and span callbacks run on the recording flow, so a flag that flows with the test scopes them to it.
    private static readonly AsyncLocal<bool> InThisTest = new();

    private readonly string _db = Guid.NewGuid().ToString();
    private readonly List<LogEvent> _events = [];
    private readonly Mock<IKubernetesJobClient> _kube = new();
    private readonly Mock<IModelFetchReceiver> _receiver = new();
    private readonly AgentRoutingTestSupport.SemaphoreLockProvider _locks = new();
    private readonly AgentModelListStore _store;
    private IAgentStartGate _gate = AgentStartGateFakes.AllowAll();
    private IReadOnlyList<string> _pool = ["pvc-0"];
    private JobTemplateStore _templates = AgentRoutingTestData.JobTemplates(
        ("dotnet,kiro", JobTemplateProviderType.Kiro),
        ("claude", JobTemplateProviderType.Claude),
        ("opencode", JobTemplateProviderType.Opencode));

    public ModelListUpdateServiceTests()
    {
        _store = new AgentModelListStore(new AgentRoutingTestSupport.InMemoryFactory(_db), Serilog.Core.Logger.None);
        _kube.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, string _, CancellationToken _) => new V1Job { Metadata = new V1ObjectMeta { Name = name, Uid = "uid" } });
    }

    private ModelListUpdateService Service()
    {
        InThisTest.Value = true;
        var options = new DispatchServiceOptions { Namespace = "ns", AgentApiKeyValue = "test-master-key", KiroPvcPool = [.. _pool] };
        var config = new Mock<IPipelineConfigStore>();
        config.Setup(c => c.LoadPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        var fetch = new ModelFetchJobService(new ModelFetchJobDependencies(
            _kube.Object, _templates, options, config.Object, _receiver.Object, _gate,
            PollTimeoutSecondsOverride: 1, PollIntervalMs: 1, Logger: Serilog.Core.Logger.None));
        return new ModelListUpdateService(
            fetch, _store, _locks, new CredentialPause.SettableTime(Now), AgentRoutingTestSupport.Logger(_events));
    }

    private void Answer(ModelFetchReceiveResult result, Action? onWait = null)
    {
        _receiver.Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => onWait?.Invoke())
            .ReturnsAsync(result);
        _receiver.Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => onWait?.Invoke())
            .ReturnsAsync(result);
    }

    private static ModelFetchReceiveResult Models(params string[] ids) =>
        ModelFetchReceiveResult.Success(ids.Select(id => new AgentModelInfo { ModelId = id, Description = id + " label" }).ToList());

    private sealed class Measured : IDisposable
    {
        private readonly MeterListener _listener = new();
        public List<(string Tool, string Outcome, string Reason)> Updates { get; } = [];

        public Measured()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PipelineTelemetry.SourceName && instrument.Name == "pipeline.model_list.updates")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                if (!InThisTest.Value)
                    return;
                string tool = "<missing>", outcome = "<missing>", reason = "<missing>";
                foreach (var t in tags)
                {
                    switch (t.Key)
                    {
                        case "tool": tool = t.Value as string ?? ""; break;
                        case "outcome": outcome = t.Value as string ?? ""; break;
                        case "reason": reason = t.Value as string ?? ""; break;
                    }
                }
                lock (Updates)
                    Updates.Add((tool, outcome, reason));
            });
            _listener.Start();
        }

        public void Dispose() { _listener.Dispose(); GC.SuppressFinalize(this); }
    }

    // ── Success ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Success_StoresTheNormalizedList_CountsUpdated_AndLogs_Spec058DD3()
    {
        using var measured = new Measured();
        Answer(Models("sonnet", "default", "has space", "claude-sonnet-5-5"));

        var result = await Service().UpdateAsync("claude", CancellationToken.None);

        result.Error.Should().BeNull();
        result.Busy.Should().BeFalse();
        result.List!.Entries.Select(e => e.Name).Should().Equal("sonnet", "claude-sonnet-5-5");
        result.List.UpdatedAt.Should().Be(Now);
        result.List.JobName.Should().StartWith("caa-models-");
        (await _store.LoadAsync("claude", CancellationToken.None))!.Entries.Should().HaveCount(2);
        measured.Updates.Should().Equal(("claude", "updated", ""));
        var log = _events.Should().ContainSingle(e => e.MessageTemplate.Text.StartsWith("Model list update {Outcome}: {Tool} {ModelCount}")).Which;
        log.Level.Should().Be(LogEventLevel.Information);
        log.Properties["Outcome"].ToString().Should().Be("\"updated\"");
        log.Properties["ModelCount"].ToString().Should().Be("2");
        log.Properties["DroppedCount"].ToString().Should().Be("2");
        log.Properties["JobName"].ToString().Should().Contain("caa-models-");
    }

    // ── Failures (req 2.8: keep the list, store the error, 502) ─────────────

    public static TheoryData<string, string> FailureCases() => new()
    {
        { "no_template", "no-template" },
        { "no_credential_pvc", "empty-pool" },
        { "start_lock", "lock-timeout" },
        { "job_failed", "create-throws" },
        { "not_connected", "not-connected" },
        { "no_answer", "no-answer" },
        { "tool_error", "tool-error" },
        { "no_models", "no-models" },
    };

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task EachFailure_KeepsTheEntries_StoresTheError_AndCountsItsReason_Spec058Req2_8(string reason, string scenario)
    {
        await _store.SaveListAsync("kiro", [new AgentModelEntry("kept", null)], "caa-models-old", Now.AddDays(-1), CancellationToken.None);
        switch (scenario)
        {
            case "no-template": _templates = AgentRoutingTestData.JobTemplates(("claude", JobTemplateProviderType.Claude)); break;
            case "empty-pool": _pool = []; break;
            case "lock-timeout": _gate = AgentStartGateFakes.LockTimeout(); break;
            case "create-throws":
                _kube.Setup(k => k.CreateJobAsync(It.IsAny<V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("forbidden"));
                break;
            case "not-connected": Answer(ModelFetchReceiveResult.Failed(ModelFetchFailure.NotConnected, "did not connect")); break;
            case "no-answer": Answer(ModelFetchReceiveResult.Failed(ModelFetchFailure.NoAnswer, "no answer")); break;
            case "tool-error": Answer(ModelFetchReceiveResult.Failed(ModelFetchFailure.ToolError, "kiro-cli exited with code 1: boom")); break;
            case "no-models": Answer(Models("auto", "default")); break;
        }
        using var measured = new Measured();

        var result = await Service().UpdateAsync("kiro", CancellationToken.None);

        result.Error.Should().NotBeNullOrEmpty();
        var stored = await _store.LoadAsync("kiro", CancellationToken.None);
        stored!.Entries.Select(e => e.Name).Should().Equal("kept");
        stored.UpdatedAt.Should().Be(Now.AddDays(-1));
        stored.LastError.Should().Be(result.Error);
        stored.LastErrorAt.Should().Be(Now);
        measured.Updates.Should().Equal(("kiro", "failed", reason));
        var log = _events.Should().ContainSingle(e => e.MessageTemplate.Text.StartsWith("Model list update {Outcome}: {Tool} via")).Which;
        log.Level.Should().Be(LogEventLevel.Warning);
        log.Properties["Reason"].ToString().Should().Be($"\"{reason}\"");
        if (scenario is "no-template" or "empty-pool" or "lock-timeout")
            log.Properties["JobName"].ToString().Should().Be("\"no job\"", "no Job was built");
        if (scenario == "no-models")
            result.Error.Should().Be("The tool reported no models.");
    }

    // ── Cancelled (review-1 S2) ────────────────────────────────────────────

    [Fact]
    public async Task Cancelled_StoresNothing_CountsCancelled_AndRethrows_Spec058S2()
    {
        using var cts = new CancellationTokenSource();
        Answer(ModelFetchReceiveResult.Failed(ModelFetchFailure.Cancelled, "Fetch models was cancelled."), () => cts.Cancel());
        using var measured = new Measured();

        var act = () => Service().UpdateAsync("claude", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _store.LoadAsync("claude", CancellationToken.None)).Should().BeNull("a cancelled update stores nothing");
        measured.Updates.Should().Equal(("claude", "failed", "cancelled"));
    }

    // A result that arrived before the cancel is stored: the store writes do not take the request's token.
    [Fact]
    public async Task ACancelAfterTheAnswer_StillStoresTheList_Spec058DD3()
    {
        using var cts = new CancellationTokenSource();
        Answer(Models("sonnet"), () => cts.Cancel());

        var result = await Service().UpdateAsync("claude", cts.Token);

        result.List!.Entries.Select(e => e.Name).Should().Equal("sonnet");
        (await _store.LoadAsync("claude", CancellationToken.None))!.Entries.Should().ContainSingle();
    }

    // ── One update per tool (req 2.9) ──────────────────────────────────────

    [Fact]
    public async Task ASecondUpdateOfTheSameTool_IsBusy_AndNotCounted_Spec058Req2_9()
    {
        await using var held = await _locks.AcquireAsync(AgentModelList.KeyOf("claude"));
        using var measured = new Measured();

        var result = await Service().UpdateAsync("claude", CancellationToken.None);

        result.Busy.Should().BeTrue();
        measured.Updates.Should().BeEmpty();
        _receiver.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnUpdateOfAnotherTool_IsNotBlocked_Spec058Req2_9()
    {
        await using var held = await _locks.AcquireAsync(AgentModelList.KeyOf("claude"));
        Answer(Models("inferx/deepseek-v4.1"));

        var result = await Service().UpdateAsync("opencode", CancellationToken.None);

        result.List.Should().NotBeNull();
    }

    [Fact]
    public async Task ARequestCancelledDuringTheLockWait_IsNotBusy_ButRethrows_Spec058DD3()
    {
        await using var held = await _locks.AcquireAsync(AgentModelList.KeyOf("claude"));
        using var cts = new CancellationTokenSource();

        // UpdateAsync runs synchronously up to the held lock's WaitAsync, so the request is waiting when this returns.
        var update = Service().UpdateAsync("claude", cts.Token);
        update.IsCompleted.Should().BeFalse("the request must be waiting for the held lock");
        await cts.CancelAsync();

        var act = () => update;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── Span (req 8.2, DD9) ────────────────────────────────────────────────

    [Fact]
    public async Task TheUpdate_RecordsAModelListUpdateSpan_WithItsTags_Spec058Req8_2()
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (InThisTest.Value && a.OperationName == "ModelList.Update")
                    lock (spans) spans.Add(a);
            },
        };
        ActivitySource.AddActivityListener(listener);
        Answer(Models("sonnet", "auto"));
        await Service().UpdateAsync("claude", CancellationToken.None);
        Answer(ModelFetchReceiveResult.Failed(ModelFetchFailure.ToolError, "boom"));
        await Service().UpdateAsync("claude", CancellationToken.None);

        spans.Should().HaveCount(2);
        var ok = spans[0];
        ok.GetTagItem("gen_ai.provider.name").Should().Be("claude");
        ok.GetTagItem("k8s.job.name").As<string>().Should().StartWith("caa-models-");
        ok.GetTagItem("model_list.count").Should().Be(1);
        ok.GetTagItem("model_list.dropped").Should().Be(1);
        ok.GetTagItem("model_list.outcome").Should().Be("updated");
        var failed = spans[1];
        failed.Status.Should().Be(ActivityStatusCode.Error);
        failed.StatusDescription.Should().Be("tool_error");
        failed.GetTagItem("model_list.outcome").Should().Be("failed");
        failed.GetTagItem("model_list.reason").Should().Be("tool_error");
    }

    // ── List keys (spec 061 req 6.1) ────────────────────────────────────────

    [Fact]
    public async Task UpdateAsync_TheClaudeSubscription_FetchesWithTheClaudeTool_AndStoresUnderItsListKey_Spec061Req6_1()
    {
        using var measured = new Measured();
        string? sentTool = null;
        string? sentAuthMode = null;
        _receiver.Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string tool, string? authMode, int _, int _, CancellationToken _) =>
            {
                sentTool = tool;
                sentAuthMode = authMode;
            })
            .ReturnsAsync(Models("sonnet"));

        var result = await Service().UpdateAsync("claude-subscription", CancellationToken.None);

        result.Error.Should().BeNull();
        sentTool.Should().Be("claude");
        sentAuthMode.Should().Be("subscription");
        var stored = await _store.LoadAsync("claude-subscription", CancellationToken.None);
        stored!.Tool.Should().Be("claude");
        stored.Credential.Should().Be("claude-subscription");
        stored.Entries.Select(e => e.Name).Should().Equal("sonnet");
        measured.Updates.Should().Equal(("claude-subscription", "updated", ""));
    }

    [Fact]
    public async Task UpdateAsync_AnOpenCodeBackend_UpdatesTheOneOpenCodeList_Spec061Req6_1()
    {
        string? sentTool = null;
        _receiver.Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string tool, int _, int _, CancellationToken _) => sentTool = tool)
            .ReturnsAsync(Models("sonnet"));

        var result = await Service().UpdateAsync("opencode:commandcode", CancellationToken.None);

        result.Error.Should().BeNull();
        sentTool.Should().Be("opencode");
        var stored = await _store.LoadAsync("opencode", CancellationToken.None);
        stored!.Entries.Select(e => e.Name).Should().Equal("sonnet");
        (await _store.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().BeNull();
    }
}
