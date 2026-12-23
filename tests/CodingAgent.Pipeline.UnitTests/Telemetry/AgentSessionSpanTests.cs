using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Telemetry;

/// <summary>
/// Tests verifying that <see cref="AgentStallMonitor.ExecuteWithMonitoringAsync"/> creates a span
/// per agent session with the expected GenAI semantic convention attributes.
/// </summary>
public class AgentSessionSpanTests : IDisposable
{
    private readonly ActivityListener _listener;
    // ConcurrentBag is used instead of List because ActivityStopped is invoked on the thread
    // that stops the Activity, which may differ from the test thread. Enumerating a plain List
    // while another thread calls Add causes a "Collection was modified" InvalidOperationException.
    private readonly ConcurrentBag<Activity> _stoppedActivities = [];
    // Unique test-run tag to isolate activities from concurrent tests
    private readonly string _testRunTag = Guid.NewGuid().ToString("N")[..8];

    public AgentSessionSpanTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => _stoppedActivities.Add(a)
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() { _listener.Dispose(); GC.SuppressFinalize(this); }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_ClaudeCodeProvider_TagsSpanWithUsageDetails()
    {
        var uniquePhase = $"codegen_{_testRunTag}";
        var agentResult = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 10, OutputTokens = 20, ReasoningTokens = 5, CacheReadTokens = 300, CacheWriteTokens = 40 },
            Cost = 0.12m,
            UsageDetails = new AgentUsageDetails { BillingMode = AgentBillingModes.Api, Turns = 3, ApiDurationSeconds = 4.5, WebSearchRequests = 2, PeakContextTokens = 90_000, StartContextTokens = 30_000, EndContextTokens = 70_000, ContextWindowTokens = 200_000 }
        };
        var provider = CreateMockProvider(AgentProviderType.ClaudeCode, model: "claude-opus-5-5", result: agentResult);

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, CreateRun(), CreateConfig(), "Codegen agent", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.GetTagItem("gen_ai.provider.name").Should().Be("claude");
        span.GetTagItem("gen_ai.usage.reasoning_tokens").Should().Be(5L);
        span.GetTagItem("gen_ai.usage.cache_read_input_tokens").Should().Be(300L);
        span.GetTagItem("gen_ai.usage.cache_creation_input_tokens").Should().Be(40L);
        span.GetTagItem("agent.cost_usd").Should().Be(0.12);
        span.GetTagItem("agent.billing").Should().Be("api");
        span.GetTagItem("agent.turns").Should().Be(3);
        span.GetTagItem("agent.web_search_requests").Should().Be(2);
        span.GetTagItem("agent.context.peak_tokens").Should().Be(90_000L);
        span.GetTagItem("agent.context.window_tokens").Should().Be(200_000L);
        span.GetTagItem("agent.context.start_tokens").Should().Be(30_000L);
        span.GetTagItem("agent.context.end_tokens").Should().Be(70_000L);
    }

    // Spec 058 req 6.2: the model the tool reported is gen_ai.response.model; without one the tag is absent.
    [Theory]
    [InlineData("claude-sonnet-5-5")]
    [InlineData(null)]
    public async Task ExecuteWithMonitoringAsync_ReportedModel_IsTheResponseModelTag_Spec058Req6_2(string? reported)
    {
        var uniquePhase = $"codegen_{_testRunTag}";
        var agentResult = new AgentResult { ExitCode = 0, OutputLines = [], ReportedModel = reported };
        var provider = CreateMockProvider(AgentProviderType.ClaudeCode, model: "claude-opus-5-5", result: agentResult);

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, CreateRun(), CreateConfig(), "Codegen agent", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.GetTagItem("gen_ai.request.model").Should().Be("claude-opus-5-5");
        span.GetTagItem("gen_ai.response.model").Should().Be(reported);
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_KiroProvider_CreatesSpanWithGenAiAttributes()
    {
        var uniquePhase = $"review_{_testRunTag}";
        var agentResult = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 150, OutputTokens = 75 }
        };
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: "claude-sonnet-4-5", result: agentResult);
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "Review agent", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.OperationName.Should().Be("invoke_agent review", "the span name carries the normalized phase, not the raw key");
        span.GetTagItem("gen_ai.operation.name").Should().Be("invoke_agent");
        span.GetTagItem("gen_ai.provider.name").Should().Be("kiro");
        span.GetTagItem("gen_ai.request.model").Should().Be("claude-sonnet-4-5");
        span.GetTagItem("pipeline.phase").Should().Be("review");
        span.GetTagItem("pipeline.phase_key").Should().Be(uniquePhase);
        span.GetTagItem("agent.session.resumed").Should().Be(false);
        span.GetTagItem("agent.exit_code").Should().Be(0);
        span.GetTagItem("gen_ai.usage.input_tokens").Should().Be(150L);
        span.GetTagItem("gen_ai.usage.output_tokens").Should().Be(75L);
        span.GetTagItem("gen_ai.usage.total_tokens").Should().Be(225L);
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_KiroWithOnlyContext_TagsTheContextAndNoZeroUsage()
    {
        // The realistic Kiro result: no token counts, only the context read from its session file.
        var uniquePhase = $"codegen_{_testRunTag}";
        var agentResult = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            UsageDetails = new AgentUsageDetails { PeakContextTokens = 80_000, ContextWindowTokens = 200_000 }
        };
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: "auto", result: agentResult);

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, CreateRun(), CreateConfig(), "Codegen agent", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.GetTagItem("agent.context.peak_tokens").Should().Be(80_000L);
        span.GetTagItem("agent.context.window_tokens").Should().Be(200_000L);
        span.GetTagItem("gen_ai.usage.input_tokens").Should().BeNull();
        span.GetTagItem("gen_ai.usage.total_tokens").Should().BeNull();
        span.GetTagItem("agent.turns").Should().BeNull("Kiro does not report turns; a 0 would skew averages");
        span.GetTagItem("agent.api_duration_s").Should().BeNull();
        span.GetTagItem("agent.billing").Should().BeNull();
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_OpenCodeProvider_SetsProviderTagToOpencode()
    {
        var uniquePhase = $"codegen_{_testRunTag}";
        var provider = CreateMockProvider(AgentProviderType.OpenCode, model: null, result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "Code generation", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.GetTagItem("gen_ai.provider.name").Should().Be("opencode");
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_WithResume_SetsSessionResumedToTrue()
    {
        var uniquePhase = $"codegen_{_testRunTag}_resume";
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: null, result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();
        var request = new AgentRequest
        {
            Prompt = "fix the bug",
            WorkspacePath = "/tmp/workspace",
            UseResume = true
        };

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "QGC retry agent", null, Serilog.Log.Logger), request,
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.GetTagItem("agent.session.resumed").Should().Be(true);
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_NoPhase_FallsBackToNormalizedDescription()
    {
        // No phase= parameter; phaseDescription "Code generation" normalizes to "codegen"
        // We can't fully isolate "codegen" from other parallel tests here, so just verify
        // our call created at least one "invoke_agent codegen" span in this test's listener.
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: null, result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "Code generation", null, Serilog.Log.Logger), CreateRequest(), ct: CancellationToken.None);

        _stoppedActivities.Should().Contain(a => a.OperationName == "invoke_agent codegen"
            && (string?)a.GetTagItem("pipeline.phase") == "codegen");
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_WithPhase_AccumulatesSessionInPhaseBreakdown()
    {
        var uniquePhase = $"analysis_{_testRunTag}_session";
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: "my-model", result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "Analysis agent", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        run.Metrics.PhaseBreakdown.Should().ContainKey(uniquePhase);
        run.Metrics.PhaseBreakdown[uniquePhase].SessionCount.Should().Be(1);
        // TODO: BeGreaterThanOrEqualTo(0) is vacuously true for a double — it passes even if
        // AccumulateAgentSession is never called. Use BeGreaterThan(0) or inject a fake TimeProvider
        // with a known elapsed value and assert the exact accumulated seconds.
        run.Metrics.PhaseBreakdown[uniquePhase].AgentTimeSeconds.Should().BeGreaterThanOrEqualTo(0);
        run.Metrics.PhaseBreakdown[uniquePhase].Provider.Should().Be("kiro");
        run.Metrics.PhaseBreakdown[uniquePhase].Model.Should().Be("my-model");
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_MultipleInvocations_AccumulatesSessionCounts()
    {
        var uniquePhase = $"codegen_{_testRunTag}_multi";
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: null, result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "QGC retry", null, Serilog.Log.Logger), CreateRequest(), phase: uniquePhase, ct: CancellationToken.None);
        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "QGC retry", null, Serilog.Log.Logger), CreateRequest(), phase: uniquePhase, ct: CancellationToken.None);

        run.Metrics.PhaseBreakdown[uniquePhase].SessionCount.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_NoPhase_DoesNotAccumulateSession()
    {
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: null, result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "Code generation", null, Serilog.Log.Logger), CreateRequest(), ct: CancellationToken.None);

        run.Metrics.PhaseBreakdown.Should().BeEmpty("no phase= was specified so no session is accumulated");
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_NoModel_OmitsModelAttribute()
    {
        var uniquePhase = $"reflection_{_testRunTag}";
        var provider = CreateMockProvider(AgentProviderType.KiroCli, model: null, result: SimpleResult());
        var run = CreateRun();
        var config = CreateConfig();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, config, "Reflection", null, Serilog.Log.Logger), CreateRequest(),
            phase: uniquePhase, ct: CancellationToken.None);

        var span = SpanFor(uniquePhase);
        span.GetTagItem("gen_ai.request.model").Should().BeNull("model tag must be absent when provider.Model is null");
    }

    // ── Light tier: the span and the phase breakdown name the model the call used ──────────────

    /// <summary>
    /// Runs one monitored call of <paramref name="request"/> on a provider whose route model is <c>route-model</c> and
    /// returns its session span and the phase breakdown's model.
    /// </summary>
    private async Task<(Activity Span, string? PhaseModel)> RunLightScenarioAsync(
        string phaseSuffix, AgentRequest request, string? lightModel)
    {
        var uniquePhase = $"light_{_testRunTag}_{phaseSuffix}";
        var provider = CreateMockProvider(AgentProviderType.ClaudeCode, model: "route-model", result: SimpleResult());
        provider.SetupGet(p => p.LightModel).Returns(lightModel);
        var run = CreateRun();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, CreateConfig(), "Light call", null, Serilog.Log.Logger),
            request, phase: uniquePhase, ct: CancellationToken.None);

        return (SpanFor(uniquePhase), run.Metrics.PhaseBreakdown[uniquePhase].Model);
    }

    [Fact]
    public async Task LightCall_TagsTheLightModel()
    {
        var (span, phaseModel) = await RunLightScenarioAsync(
            "applies", CreateRequest(useLightTier: true), lightModel: "light-model");

        span.GetTagItem("gen_ai.request.model").Should().Be("light-model");
        phaseModel.Should().Be("light-model");
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "session-1")]
    public async Task LightFlagOnResumedCall_TagsTheRouteModel(bool useResume, string? resumeSessionId)
    {
        var request = CreateRequest(useLightTier: true, useResume: useResume, resumeSessionId: resumeSessionId);

        var (span, phaseModel) = await RunLightScenarioAsync($"resumed_{useResume}", request, lightModel: "light-model");

        span.GetTagItem("gen_ai.request.model").Should().Be("route-model");
        phaseModel.Should().Be("route-model");
    }

    [Fact]
    public async Task LightCall_WithoutALightModel_TagsTheRouteModel()
    {
        var (span, phaseModel) = await RunLightScenarioAsync(
            "unset", CreateRequest(useLightTier: true), lightModel: null);

        span.GetTagItem("gen_ai.request.model").Should().Be("route-model");
        phaseModel.Should().Be("route-model");
    }

    [Fact]
    public async Task CallWithoutTheLightFlag_TagsTheRouteModel_EvenWhenTheProviderHasALightModel()
    {
        var (span, phaseModel) = await RunLightScenarioAsync("noflag", CreateRequest(), lightModel: "light-model");

        span.GetTagItem("gen_ai.request.model").Should().Be("route-model");
        phaseModel.Should().Be("route-model");
    }

    // Spec 061 req 4.8: the phase breakdown books a switched call under the model it finished on; the span keeps
    // the model the call was sent with.
    [Fact]
    public async Task ExecuteWithMonitoringAsync_AProviderThatSwitchedDuringTheCall_BooksTheCallUnderTheNewModel_Spec061Req4_8()
    {
        var uniquePhase = $"codegen_{_testRunTag}";
        var current = "main-model";
        var provider = CreateMockProvider(AgentProviderType.ClaudeCode, model: "main-model", result: SimpleResult());
        provider.SetupGet(p => p.Model).Returns(() => current);
        provider.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                current = "fallback-model";
                return SimpleResult();
            });
        var run = CreateRun();

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, CreateConfig(), "Switched call", null, Serilog.Log.Logger),
            CreateRequest(), phase: uniquePhase, ct: CancellationToken.None);

        run.Metrics.PhaseBreakdown[uniquePhase].Model.Should().Be("fallback-model");
        SpanFor(uniquePhase).GetTagItem("gen_ai.request.model").Should().Be("main-model");
    }

    [Fact]
    public async Task ExecuteWithMonitoringAsync_ACallPaidAnotherWayThanThePhase_BooksTheSessionOnTheFallbackKey()
    {
        var uniquePhase = $"quality_gate_{_testRunTag}";
        var apiResult = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            UsageDetails = new AgentUsageDetails { BillingMode = AgentBillingModes.Api }
        };
        var provider = CreateMockProvider(AgentProviderType.ClaudeCode, model: "claude-sonnet-5-5", result: apiResult);
        var run = CreateRun();
        run.AccumulateTokenUsage(new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 1, OutputTokens = 2 },
            UsageDetails = new AgentUsageDetails { BillingMode = AgentBillingModes.Subscription }
        }, uniquePhase);

        await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(provider.Object, run, CreateConfig(), "Switched call", null, Serilog.Log.Logger),
            CreateRequest(), phase: uniquePhase, ct: CancellationToken.None);

        run.Metrics.PhaseBreakdown[uniquePhase].SessionCount.Should().Be(0);
        run.Metrics.PhaseBreakdown[$"{uniquePhase}_fallback"].SessionCount.Should().Be(1);
    }

    // ── Static helpers ─────────────────────────────────────────────────────────────────────────

    private Activity SpanFor(string phaseKey) =>
        _stoppedActivities.Should()
            .Contain(a => (string?)a.GetTagItem("pipeline.phase_key") == phaseKey).Which;

    private static AgentRequest CreateRequest(
        bool useLightTier = false, bool useResume = false, string? resumeSessionId = null) => new()
        {
            Prompt = "do something",
            WorkspacePath = "/tmp/workspace",
            Timeout = TimeSpan.FromSeconds(30),
            UseLightTier = useLightTier,
            UseResume = useResume,
            ResumeSessionId = resumeSessionId
        };

    private static AgentResult SimpleResult() => new() { ExitCode = 0, OutputLines = [] };

    private static Mock<IAgentProvider> CreateMockProvider(
        AgentProviderType providerType,
        string? model,
        AgentResult result)
    {
        var mock = new Mock<IAgentProvider>();
        mock.SetupGet(p => p.ProviderType).Returns(providerType);
        mock.SetupGet(p => p.Model).Returns(model);
        mock.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(result);
        mock.Setup(p => p.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true });
        return mock;
    }

    private static PipelineRun CreateRun() => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "owner/repo#1",
        IssueTitle = "Test",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        RunType = PipelineRunType.Implementation,
        ProjectId = "test-project",
        ProjectName = "Test Project"
    };

    private static PipelineConfiguration CreateConfig() => new()
    {
        AgentTimeout = TimeSpan.FromSeconds(60),
        StallPollInterval = TimeSpan.FromSeconds(60), // long poll so monitor never fires in test
        StallWarningInterval = TimeSpan.FromSeconds(60)
    };
}
