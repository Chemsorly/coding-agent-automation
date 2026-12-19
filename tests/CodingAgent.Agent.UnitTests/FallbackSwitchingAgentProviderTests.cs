using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Spec 061: the provider decorator switches a refused call to the fallback route once and repeats the call once on the
/// fallback, reporting the switch and keeping the recorder's view of the call.
/// </summary>
public class FallbackSwitchingAgentProviderTests
{
    private static ProviderConfig Config(string model, string authMode, string? lightModel = null)
    {
        var settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.AuthMode] = authMode,
            [ProviderSettingKeys.Model] = model,
        };
        if (lightModel is not null)
            settings[ProviderSettingKeys.LightModel] = lightModel;
        return new ProviderConfig
        {
            DisplayName = "claude",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.ClaudeCode,
            Settings = settings,
        };
    }

    private static ProviderConfig MainConfig(string? lightModel = null) =>
        Config("main-model", ClaudeCodeAuthModes.Subscription, lightModel);

    private static ProviderConfig FallbackConfig(string? lightModel = null) =>
        Config("fallback-model", ClaudeCodeAuthModes.ApiKey, lightModel);

    private static AgentRequest Request(
        string prompt = "do it",
        bool useResume = false,
        bool useLightTier = false,
        string? resumeSessionId = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null) => new()
        {
            Prompt = prompt,
            WorkspacePath = "/ws",
            UseResume = useResume,
            UseLightTier = useLightTier,
            ResumeSessionId = resumeSessionId,
            EnvironmentVariables = environmentVariables,
        };

    private static AgentResult Quota(string detail = "usage limit") => new()
    {
        ExitCode = 1,
        OutputLines = [],
        ErrorCategory = AgentErrorCategory.ProviderQuotaExhausted,
        ProviderFailure = AgentProviderFailure.Create(AgentProviderFailure.QuotaExhausted, null, detail),
    };

    private static AgentResult AuthFailure() => new()
    {
        ExitCode = 1,
        OutputLines = [],
        ErrorCategory = AgentErrorCategory.PermanentAuthFailure,
        ProviderFailure = AgentProviderFailure.Create(AgentProviderFailure.AuthFailed, null, "login rejected"),
    };

    private static AgentResult Success() => new() { ExitCode = 0, OutputLines = [] };

    private static FallbackSwitchingAgentProvider Decorator(
        FakeSwitchableProvider fake,
        ProviderFailureRecorder recorder,
        ProviderConfig? main = null,
        ProviderConfig? fallback = null) =>
        new(fake, main ?? MainConfig(), fallback ?? FallbackConfig(), recorder);

    [Fact]
    public async Task Success_PassesThrough_WithoutASwitch_Spec061Req4_2()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var success = Success();
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(success));
        var decorator = Decorator(fake, recorder);

        var result = await decorator.ExecuteAsync(Request(), CancellationToken.None);

        result.Should().BeSameAs(success);
        fake.Calls.Should().ContainSingle();
        fake.SwitchCount.Should().Be(0);
        reports.Should().BeEmpty();
    }

    [Fact]
    public async Task QuotaOnTheMain_SwitchesOnce_RepeatsOnceOnTheFallback_AndReportsOnce_Spec061Req4_2()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var success = Success();
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : success));
        var decorator = Decorator(fake, recorder);

        var result = await decorator.ExecuteAsync(Request(), CancellationToken.None);

        result.Should().BeSameAs(success);
        fake.Calls.Should().HaveCount(2);
        fake.Calls[0].Model.Should().Be("main-model");
        fake.Calls[1].Model.Should().Be("fallback-model");
        fake.SwitchCount.Should().Be(1);
        reports.Should().ContainSingle();
        reports[0].Failure.Category.Should().Be(AgentProviderFailure.QuotaExhausted);
        reports[0].Failure.Model.Should().Be("main-model");
    }

    [Fact]
    public async Task AuthFailureOnTheMain_AlsoSwitches_Spec061Req4_2()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var success = Success();
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? AuthFailure() : success));
        var decorator = Decorator(fake, recorder);

        var result = await decorator.ExecuteAsync(Request(), CancellationToken.None);

        result.Should().BeSameAs(success);
        fake.Calls.Should().HaveCount(2);
        fake.SwitchCount.Should().Be(1);
        reports.Should().ContainSingle().Which.Failure.Category.Should().Be(AgentProviderFailure.AuthFailed);
    }

    [Theory]
    [InlineData(AgentErrorCategory.ProviderRateLimit)]
    [InlineData(AgentErrorCategory.ProviderOverload)]
    [InlineData(AgentErrorCategory.ProviderMisconfigured)]
    [InlineData(AgentErrorCategory.None)]
    public async Task OtherResults_DoNotSwitch_Spec061Req4_2(AgentErrorCategory category)
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var resultObject = new AgentResult
        {
            ExitCode = category == AgentErrorCategory.None ? 0 : 1,
            OutputLines = [],
            ErrorCategory = category,
        };
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(resultObject));
        var decorator = Decorator(fake, recorder);

        var result = await decorator.ExecuteAsync(Request(), CancellationToken.None);

        result.Should().BeSameAs(resultObject);
        fake.Calls.Should().ContainSingle();
        fake.SwitchCount.Should().Be(0);
        reports.Should().BeEmpty();
    }

    [Fact]
    public async Task RefusedAgainOnTheFallback_TheSecondFailureIsReturnedUnchanged_Spec061Req4_4()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var mainResult = Quota();
        var fallbackResult = Quota();
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? mainResult : fallbackResult));
        var decorator = Decorator(fake, recorder);

        var result = await decorator.ExecuteAsync(Request(), CancellationToken.None);

        result.Should().BeSameAs(fallbackResult);
        fake.Calls.Should().HaveCount(2);
        fake.SwitchCount.Should().Be(1);
        reports.Should().ContainSingle();
    }

    [Fact]
    public async Task ACallStartedAfterTheSwitch_IsNotRepeated_Spec061Req4_4()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var laterResult = Quota();
        var fake = new FakeSwitchableProvider((model, request) =>
        {
            if (model == "main-model")
                return Task.FromResult(Quota());
            return Task.FromResult(request.Prompt == "first" ? Success() : laterResult);
        });
        var decorator = Decorator(fake, recorder);

        var first = await decorator.ExecuteAsync(Request("first"), CancellationToken.None);
        var later = await decorator.ExecuteAsync(Request("later"), CancellationToken.None);

        first.Success.Should().BeTrue();
        later.Should().BeSameAs(laterResult);
        fake.Calls.Should().HaveCount(3);
        fake.SwitchCount.Should().Be(1);
        reports.Should().ContainSingle();
    }

    [Fact]
    public async Task ResumingRequest_IsRepeatedWithTheSwitchNote_Spec061DD8()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);

        await decorator.ExecuteAsync(Request("continue it", useResume: true), CancellationToken.None);

        fake.Calls.Should().HaveCount(2);
        fake.Calls[1].Request.Prompt.Should().Be(FallbackSwitchingAgentProvider.SwitchNote + "continue it");
    }

    [Fact]
    public async Task FreshRequest_IsRepeatedAsItWas_Spec061DD8()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);

        await decorator.ExecuteAsync(Request("fresh prompt"), CancellationToken.None);

        fake.Calls.Should().HaveCount(2);
        fake.Calls[1].Request.Prompt.Should().Be("fresh prompt");
    }

    [Fact]
    public async Task ResumeSessionIdWithoutUseResume_IsRepeatedWithTheSwitchNote_Spec061DD8()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);

        await decorator.ExecuteAsync(Request("continue session", resumeSessionId: "session-1"), CancellationToken.None);

        fake.Calls.Should().HaveCount(2);
        fake.Calls[1].Request.Prompt.Should().Be(FallbackSwitchingAgentProvider.SwitchNote + "continue session");
    }

    [Fact]
    public async Task FreshLightRequest_IsRepeatedAsALightRequest_Spec061DD8()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider(
            (model, _) => Task.FromResult(model == "main-light-model" ? Quota() : Success()),
            lightModel: "main-light-model");
        var decorator = Decorator(fake, recorder, MainConfig("main-light-model"), FallbackConfig());

        await decorator.ExecuteAsync(Request(useLightTier: true), CancellationToken.None);

        fake.Calls.Should().HaveCount(2);
        fake.Calls[0].Model.Should().Be("main-light-model");
        fake.Calls[1].Request.UseLightTier.Should().BeTrue();
        fake.Calls[1].Request.UseResume.Should().BeFalse();
        fake.Calls[1].Request.ResumeSessionId.Should().BeNull();
        fake.Calls[1].Request.Prompt.Should().Be("do it");
    }

    [Fact]
    public async Task LightTierRefusal_ReportsTheLightModel_Spec061B1()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var fake = new FakeSwitchableProvider(
            (model, _) => Task.FromResult(model == "main-light-model" ? Quota() : Success()),
            lightModel: "main-light-model");
        var decorator = Decorator(fake, recorder, MainConfig("main-light-model"), FallbackConfig());

        await decorator.ExecuteAsync(Request(useLightTier: true), CancellationToken.None);

        reports.Should().ContainSingle().Which.Failure.Model.Should().Be("main-light-model");
    }

    [Fact]
    public async Task LightTierRequestThatResumes_ReportsTheRouteModel_Spec061B1()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var fake = new FakeSwitchableProvider(
            (model, _) => Task.FromResult(model == "main-model" ? Quota() : Success()),
            lightModel: "main-light-model");
        var decorator = Decorator(fake, recorder, MainConfig("main-light-model"), FallbackConfig());

        await decorator.ExecuteAsync(
            Request(useResume: true, useLightTier: true, resumeSessionId: "session-1"),
            CancellationToken.None);

        fake.Calls[0].Model.Should().Be("main-model");
        reports.Should().ContainSingle().Which.Failure.Model.Should().Be("main-model");
    }

    [Fact]
    public async Task TwoParallelRefusedCalls_SwitchOnce_AndEachIsRepeatedOnce_Spec061R5()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new ConcurrentBag<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var fake = new FakeSwitchableProvider(async (model, _) =>
        {
            if (model == "main-model")
            {
                if (Interlocked.Increment(ref started) == 2)
                    allStarted.SetResult();
                await allStarted.Task;
                return Quota();
            }
            return Success();
        });
        var decorator = Decorator(fake, recorder);

        var tasks = Enumerable.Range(0, 2)
            .Select(_ => Task.Run(() => decorator.ExecuteAsync(Request(), CancellationToken.None)))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
        fake.SwitchCount.Should().Be(1);
        reports.Should().ContainSingle();
        fake.Calls.Should().HaveCount(4);
        fake.Calls.Count(c => c.Model == "main-model").Should().Be(2);
        fake.Calls.Count(c => c.Model == "fallback-model").Should().Be(2);
    }

    [Fact]
    public async Task ParallelCalls_TwoRefusedOneSucceeds_OnlyTheRefusedAreRepeated_Spec061R5()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new ConcurrentBag<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var fake = new FakeSwitchableProvider(async (model, request) =>
        {
            if (model == "main-model")
            {
                if (Interlocked.Increment(ref started) == 3)
                    allStarted.SetResult();
                await allStarted.Task;
                return request.Prompt == "ok" ? Success() : Quota();
            }
            return Success();
        });
        var decorator = Decorator(fake, recorder);
        var prompts = new[] { "ok", "refused-1", "refused-2" };

        var tasks = prompts
            .Select(prompt => Task.Run(() => decorator.ExecuteAsync(Request(prompt), CancellationToken.None)))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
        fake.SwitchCount.Should().Be(1);
        reports.Should().ContainSingle();
        fake.Calls.Should().HaveCount(5);
        fake.Calls.Count(c => c.Model == "main-model").Should().Be(3);
        fake.Calls.Count(c => c.Model == "fallback-model").Should().Be(2);
    }

    [Fact]
    public async Task TheSwitch_AddsTheSpanEvent_AndReportsTheStepOfTheCurrentSpan_Spec061DD13()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);

        using var activity = new Activity("invoke_agent codegen").Start();
        activity.SetTag("pipeline.phase", "codegen");
        await decorator.ExecuteAsync(Request(), CancellationToken.None);

        var events = activity.Events.ToList();
        events.Should().ContainSingle();
        events[0].Name.Should().Be("agent.fallback_switch");
        events[0].Tags.Should().NotBeNull();
        var tags = events[0].Tags!.ToDictionary(t => t.Key, t => t.Value);
        tags.Should().HaveCount(2);
        tags["gen_ai.request.model"].Should().Be("fallback-model");
        tags["pipeline.phase"].Should().Be("codegen");
        reports.Should().ContainSingle().Which.Step.Should().Be("codegen");
    }

    [Fact]
    public async Task TheSwitch_WithoutASpan_ReportsStepUnknown_Spec061DD12()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);
        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            await decorator.ExecuteAsync(Request(), CancellationToken.None);
        }
        finally
        {
            Activity.Current = previous;
        }

        reports.Should().ContainSingle().Which.Step.Should().Be("unknown");
    }

    [Fact]
    public async Task TheSwitch_WritesOneOutputLine_Spec061DD8()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);
        var lines = new List<string>();

        await decorator.ExecuteAsync(Request(), CancellationToken.None, lines.Add);

        lines.Should().ContainSingle().Which.Should()
            .Be("🔀 Claude subscription refused the call (quota_exhausted); continuing on Claude API key · fallback-model.");
    }

    [Fact]
    public async Task TheReportedDetail_IsMasked_Spec061S3()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota("failed to reach postgres://secret-value") : Success()));
        var decorator = Decorator(fake, recorder);
        var request = Request(environmentVariables: new Dictionary<string, string>
        {
            ["DATABASE_URL"] = "postgres://secret-value",
        });

        await decorator.ExecuteAsync(request, CancellationToken.None);

        reports.Should().ContainSingle().Which.Failure.Detail.Should().NotContain("secret-value");
    }

    [Fact]
    public async Task RateLimitsObserved_IsForwardedToTheProvider_Spec061B3()
    {
        var recorder = new ProviderFailureRecorder();
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(Success()));
        var decorator = Decorator(fake, recorder);
        decorator.RateLimitsObserved.Should().BeNull();
        _ = new ProviderFailureRecordingAgentProvider(decorator, recorder);
        fake.RateLimitsObserved.Should().NotBeNull();
        decorator.RateLimitsObserved.Should().NotBeNull();
        var relayed = new List<IReadOnlyList<AgentRateLimitObservation>>();
        using var relay = recorder.RelayRateLimits(relayed.Add);
        IReadOnlyList<AgentRateLimitObservation> readings =
        [
            new() { Provider = "claude", Window = "five_hour", Status = "allowed", Utilization = 0.5 },
        ];

        fake.RateLimitsObserved!(readings);

        relayed.Should().ContainSingle().Which.Should().BeEquivalentTo(readings);
    }

    [Fact]
    public async Task TheRecorder_NeverSeesTheSwitchedAwayFailure_Spec061DD8()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider((model, _) =>
            Task.FromResult(model == "main-model" ? Quota() : Success()));
        var decorator = Decorator(fake, recorder);
        var recording = new ProviderFailureRecordingAgentProvider(decorator, recorder);

        var result = await recording.ExecuteAsync(Request(), CancellationToken.None);

        result.Success.Should().BeTrue();
        recorder.Failure.Should().BeNull();
    }

    [Fact]
    public async Task TheRecorder_RecordsTheFallbacksModel_WhenTheRepeatIsRefusedToo_Spec061B1()
    {
        var recorder = new ProviderFailureRecorder();
        using var relay = recorder.RelayFallbackSwitch(_ => { });
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(Quota()));
        var decorator = Decorator(fake, recorder);
        var recording = new ProviderFailureRecordingAgentProvider(decorator, recorder);

        await recording.ExecuteAsync(Request(), CancellationToken.None);

        recorder.Failure!.Model.Should().Be("fallback-model");
    }

    [Fact]
    public void Constructor_ProviderThatCannotSwitch_Throws()
    {
        var act = () => new FallbackSwitchingAgentProvider(
            new Mock<IAgentProvider>().Object,
            MainConfig(),
            FallbackConfig(),
            new ProviderFailureRecorder());

        act.Should().Throw<ArgumentException>().WithMessage("The provider cannot switch its settings.*");
    }

    [Fact]
    public void Constructor_AnyNullArgument_Throws()
    {
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(Success()));
        var recorder = new ProviderFailureRecorder();

        Action nullInner = () => new FallbackSwitchingAgentProvider(null!, MainConfig(), FallbackConfig(), recorder);
        Action nullMain = () => new FallbackSwitchingAgentProvider(fake, null!, FallbackConfig(), recorder);
        Action nullFallback = () => new FallbackSwitchingAgentProvider(fake, MainConfig(), null!, recorder);
        Action nullRecorder = () => new FallbackSwitchingAgentProvider(fake, MainConfig(), FallbackConfig(), null!);

        nullInner.Should().Throw<ArgumentNullException>();
        nullMain.Should().Throw<ArgumentNullException>();
        nullFallback.Should().Throw<ArgumentNullException>();
        nullRecorder.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task InnerProviderException_PassesThrough_WithoutASwitch_OrRepeat()
    {
        var recorder = new ProviderFailureRecorder();
        var reports = new List<CredentialFallbackReport>();
        using var relay = recorder.RelayFallbackSwitch(reports.Add);
        var fake = new FakeSwitchableProvider((_, _) =>
            Task.FromException<AgentResult>(new InvalidOperationException("boom")));
        var decorator = Decorator(fake, recorder);
        var lines = new List<string>();

        await decorator.Invoking(d => d.ExecuteAsync(Request(), CancellationToken.None, lines.Add))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");

        fake.Calls.Should().ContainSingle();
        fake.SwitchCount.Should().Be(0);
        reports.Should().BeEmpty();
        lines.Should().BeEmpty();
    }

    [Fact]
    public void RateLimitsObserved_WithoutAReportingInner_IsNull_AndSetterIsANoOp()
    {
        var provider = new Mock<IAgentProvider>();
        _ = provider.As<ISwitchableAgentProvider>();
        var decorator = new FallbackSwitchingAgentProvider(
            provider.Object, MainConfig(), FallbackConfig(), new ProviderFailureRecorder());

        decorator.RateLimitsObserved.Should().BeNull();
        Action act = () => decorator.RateLimitsObserved = _ => { };
        act.Should().NotThrow();
        decorator.RateLimitsObserved.Should().BeNull();
    }

    [Fact]
    public async Task DisposeAsync_DisposesTheInnerProvider()
    {
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(Success()));
        var decorator = Decorator(fake, new ProviderFailureRecorder());

        await decorator.DisposeAsync();

        fake.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task DisposeAsync_WhenTheInnerThrows_Propagates()
    {
        var fake = new FakeSwitchableProvider((_, _) => Task.FromResult(Success()))
        {
            DisposeException = new InvalidOperationException("dispose boom"),
        };
        var decorator = Decorator(fake, new ProviderFailureRecorder());

        await decorator.Invoking(d => d.DisposeAsync().AsTask())
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("dispose boom");
    }

    [Fact]
    public async Task ForwardsEveryProviderMemberToTheInner()
    {
        var fake = new FakeSwitchableProvider(
            (_, _) => Task.FromResult(Success()),
            lightModel: "main-light-model");
        var decorator = Decorator(fake, new ProviderFailureRecorder());

        decorator.Inner.Should().BeSameAs(fake);
        decorator.ProviderType.Should().Be(fake.ProviderType);
        decorator.Model.Should().Be("main-model");
        decorator.LightModel.Should().Be("main-light-model");
        decorator.McpConfigPath.Should().Be(fake.McpConfigPath);
        decorator.SupportsParallelExecution.Should().Be(fake.SupportsParallelExecution);
        decorator.PipelineInjectedPaths.Should().BeSameAs(fake.PipelineInjectedPaths);
        decorator.SupportsVisionInput.Should().Be(fake.SupportsVisionInput);
        decorator.GetHealthStatus().Should().BeSameAs(fake.HealthStatus);
        await decorator.EnsureSessionAsync("/ws", CancellationToken.None);
        await decorator.KillAsync();
        await decorator.ValidateAsync(CancellationToken.None);
        (await decorator.GetLatestSessionIdAsync("/ws", CancellationToken.None)).Should().Be("session-1");
        fake.EnsureSessionCount.Should().Be(1);
        fake.KillCount.Should().Be(1);
        fake.ValidateCount.Should().Be(1);
    }

    [Fact]
    public void BuildSwitchRequest_CopiesEveryField()
    {
        var images = new List<string> { "/tmp/a.png" };
        var env = new Dictionary<string, string> { ["KEY"] = "value" };
        var original = new AgentRequest
        {
            Prompt = "do it",
            WorkspacePath = "/ws/custom",
            Timeout = TimeSpan.FromMinutes(7),
            UseResume = true,
            ResumeSessionId = "session-42",
            ImagePaths = images,
            EnvironmentVariables = env,
            EffortOverride = AgentEffortLevel.High,
            UseLightTier = true,
        };

        var copy = FallbackSwitchingAgentProvider.BuildSwitchRequest(original);

        copy.Prompt.Should().Be(FallbackSwitchingAgentProvider.SwitchNote + "do it");
        copy.WorkspacePath.Should().Be("/ws/custom");
        copy.Timeout.Should().Be(TimeSpan.FromMinutes(7));
        copy.UseResume.Should().BeTrue();
        copy.ResumeSessionId.Should().Be("session-42");
        copy.ImagePaths.Should().BeSameAs(images);
        copy.EnvironmentVariables.Should().BeSameAs(env);
        copy.EffortOverride.Should().Be(AgentEffortLevel.High);
        copy.UseLightTier.Should().BeTrue();
    }

    [Fact]
    public void BuildSwitchRequest_Null_Throws()
    {
        Action act = () => FallbackSwitchingAgentProvider.BuildSwitchRequest(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    private sealed class FakeSwitchableProvider : IAgentProvider, ISwitchableAgentProvider, IReportsRateLimits
    {
        private readonly Func<string?, AgentRequest, Task<AgentResult>> _answer;
        private readonly object _callsLock = new();
        private readonly List<(AgentRequest Request, string? Model)> _calls = [];
        private string? _model;
        private string? _lightModel;
        private int _switchCount;

        public FakeSwitchableProvider(
            Func<string?, AgentRequest, Task<AgentResult>> answer,
            string? model = "main-model",
            string? lightModel = null)
        {
            _answer = answer;
            _model = model;
            _lightModel = lightModel;
        }

        public string? Model => Volatile.Read(ref _model);
        public string? LightModel => Volatile.Read(ref _lightModel);
        public AgentProviderType ProviderType => AgentProviderType.ClaudeCode;
        public string McpConfigPath => "/tmp/pipeline-mcp.json";
        public bool SupportsParallelExecution => true;
        public IReadOnlyList<string> PipelineInjectedPaths { get; } = ["/tmp/injected"];
        public bool SupportsVisionInput => true;
        public AgentHealthStatus HealthStatus { get; } = new() { IsExecuting = false };
        public Action<IReadOnlyList<AgentRateLimitObservation>>? RateLimitsObserved { get; set; }
        public int SwitchCount => Volatile.Read(ref _switchCount);
        public int DisposeCount { get; private set; }
        public int EnsureSessionCount { get; private set; }
        public int KillCount { get; private set; }
        public int ValidateCount { get; private set; }
        public Exception? DisposeException { get; set; }

        public IReadOnlyList<(AgentRequest Request, string? Model)> Calls
        {
            get
            {
                lock (_callsLock)
                    return _calls.ToList();
            }
        }

        public void SwitchTo(ProviderConfig fallback)
        {
            Interlocked.Increment(ref _switchCount);
            Volatile.Write(ref _model, ProviderConfigRoute.ModelOf(fallback));
            Volatile.Write(ref _lightModel, ProviderConfigRoute.LightModelOf(fallback));
        }

        public AgentHealthStatus GetHealthStatus() => HealthStatus;

        public Task EnsureSessionAsync(WorkspacePath workspacePath, CancellationToken ct)
        {
            EnsureSessionCount++;
            return Task.CompletedTask;
        }

        public async Task<AgentResult> ExecuteAsync(
            AgentRequest request,
            CancellationToken ct,
            Action<string>? onOutputLine = null)
        {
            var model = request.AppliesLightTier && LightModel is { } lightModel ? lightModel : Model;
            lock (_callsLock)
                _calls.Add((request, model));
            return await _answer(model, request);
        }

        public Task KillAsync()
        {
            KillCount++;
            return Task.CompletedTask;
        }

        public Task ValidateAsync(CancellationToken ct)
        {
            ValidateCount++;
            return Task.CompletedTask;
        }

        public Task<string?> GetLatestSessionIdAsync(WorkspacePath workspacePath, CancellationToken ct) =>
            Task.FromResult<string?>("session-1");

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return DisposeException is { } ex ? ValueTask.FromException(ex) : ValueTask.CompletedTask;
        }
    }
}
