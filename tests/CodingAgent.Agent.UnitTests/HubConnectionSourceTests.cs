using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// A running job looks its hub connection up on every call (<see cref="HubConnectionSource"/>), so its calls follow
/// a connection that the connection manager replaces during the run. Each test hands the source over while one
/// connection is current and replaces it before the call.
/// </summary>
public sealed class HubConnectionSourceTests
{
    private const string Issue = "owner/repo#1";

    private readonly RecordingHubConnection _replaced = new();
    private readonly RecordingHubConnection _replacement = new();
    private readonly HubConnectionSource _source;
    private HubConnection _current;

    public HubConnectionSourceTests()
    {
        _current = _replaced;
        _source = new HubConnectionSource(() => _current);
    }

    private static readonly Dictionary<string, (string HubMethod, Func<OrchestratorProxy, Task> Call)> ProxyCalls = new()
    {
        ["post comment"] = (HubMethodNames.RequestPostComment, p => p.PostCommentAsync(Issue, "body", default)),
        ["swap label"] = (HubMethodNames.RequestLabelChange, p => p.SwapLabelAsync(Issue, "agent:done", default)),
        ["swap label on a target"] = (HubMethodNames.RequestLabelChange,
            p => p.SwapLabelAsync(Issue, "agent:done", LabelTargetKind.Issue, default)),
        ["refresh token"] = (HubMethodNames.RequestTokenRefresh, p => p.RequestTokenRefreshAsync(ProviderKind.Repository, default)),
        ["create issue"] = (HubMethodNames.RequestCreateIssue, p => p.CreateIssueAsync("t", "b", [], default)),
        ["create issue for a provider"] = (HubMethodNames.RequestCreateIssueForProvider,
            p => p.CreateIssueForProviderAsync("ip", "t", "b", [], default)),
        ["list open issues"] = (HubMethodNames.RequestListOpenIssues, p => p.ListOpenIssuesAsync(1, 10, null, default)),
        ["list closed issues"] = (HubMethodNames.RequestListClosedIssues, p => p.ListClosedIssuesAsync(1, 10, null, null, default)),
        ["list open issues for a provider"] = (HubMethodNames.RequestListOpenIssuesForProvider,
            p => p.ListOpenIssuesForProviderAsync("ip", 1, 10, null, default)),
        ["list closed issues for a provider"] = (HubMethodNames.RequestListClosedIssuesForProvider,
            p => p.ListClosedIssuesForProviderAsync("ip", 1, 10, null, null, default)),
        ["get issue"] = (HubMethodNames.RequestGetIssue, p => p.GetIssueAsync(Issue, default)),
        ["list comments"] = (HubMethodNames.RequestListComments, p => p.ListCommentsAsync(Issue, default)),
        ["update comment"] = (HubMethodNames.RequestUpdateComment, p => p.UpdateCommentAsync(Issue, 1, "body", default)),
        ["report triage result"] = (HubMethodNames.ReportTriageResult, p => p.ReportTriageResultAsync("{}", default))
    };

    private static readonly Dictionary<string, (string HubMethod, Func<PipelineSignalRReporter, Task> Call)> ReporterCalls = new()
    {
        ["brain sync"] = (HubMethodNames.ReportBrainSyncResult, r => r.ReportBrainSyncResultAsync(true, 1, default)),
        ["awaited step"] = (HubMethodNames.ReportStepTransition, r => r.ReportStepTransitionAsync(PipelineStep.CreatingBranch, default)),
        ["step"] = (HubMethodNames.ReportStepTransition, r => r.TransitionToInternalAsync(PipelineStep.CreatingBranch, default)),
        ["quality gate"] = (HubMethodNames.ReportQualityGateResult,
            r => r.ReportQualityGateResultInternalAsync(null!, default)),
        ["run event"] = (HubMethodNames.ReportPipelineRunEvent,
            r => r.ReportPipelineRunEventInternalAsync(
                new PipelineRunEventReport { Kind = PipelineRunEventKind.RateLimitReading }, default))
    };

    public static TheoryData<string> ProxyCallNames => [.. ProxyCalls.Keys];

    public static TheoryData<string> ReporterCallNames => [.. ReporterCalls.Keys];

    [Fact]
    public void NullArguments_Throw()
    {
        var nullDelegate = () => new HubConnectionSource(null!);
        var nullConnection = () => (HubConnectionSource)(HubConnection)null!;

        nullDelegate.Should().Throw<ArgumentNullException>().WithParameterName("current");
        nullConnection.Should().Throw<ArgumentNullException>().WithParameterName("connection");
    }

    [Fact]
    public void Current_IsLookedUpOnEveryRead()
    {
        _source.Current.Should().BeSameAs(_replaced);

        _current = _replacement;

        _source.Current.Should().BeSameAs(_replacement);
    }

    [Fact]
    public void Conversion_GivesASourceOfThatConnection()
    {
        HubConnectionSource source = _replaced;

        source.Current.Should().BeSameAs(_replaced);
    }

    [Theory]
    [MemberData(nameof(ProxyCallNames))]
    public async Task OrchestratorProxy_CallsTheCurrentConnection(string name)
    {
        var (hubMethod, call) = ProxyCalls[name];
        if (hubMethod == HubMethodNames.RequestTokenRefresh)
            _replacement.InvokeResult = new TokenRefreshResponse { Token = "t", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        using var proxy = new OrchestratorProxy(_source, "job-1");

        _current = _replacement;
        await call(proxy);

        _replacement.Invocations.Should().ContainSingle().Which.MethodName.Should().Be(hubMethod);
        _replaced.Invocations.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(ReporterCallNames))]
    public async Task PipelineSignalRReporter_CallsTheCurrentConnection(string name)
    {
        var (hubMethod, call) = ReporterCalls[name];
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(
            _source, batcher, "job-1", CreateRun(), null, Mock.Of<Serilog.ILogger>());

        _current = _replacement;
        await call(reporter);

        _replacement.Invocations.Should().ContainSingle().Which.MethodName.Should().Be(hubMethod);
        _replaced.Invocations.Should().BeEmpty();
    }

    // The production factory must hand the source itself to the reporter, not the connection current at creation.
    [Fact]
    public async Task PipelineReporterFactory_CreatesAReporterThatFollowsTheSource()
    {
        var factory = new PipelineReporterFactory(Mock.Of<Serilog.ILogger>());
        var run = CreateRun();
        PipelineStep? reported = null;
        await using var batcher = new OutputBatcher();
        await using var reporter = factory.Create(_source, batcher, "job-1", run, step => reported = step);

        _current = _replacement;
        await reporter.TransitionToInternalAsync(PipelineStep.GeneratingCode, CancellationToken.None);

        var invocation = _replacement.Invocations.Should().ContainSingle().Subject;
        invocation.MethodName.Should().Be(HubMethodNames.ReportStepTransition);
        invocation.Args[0].Should().Be("job-1");
        _replaced.Invocations.Should().BeEmpty();
        run.CurrentStep.Should().Be(PipelineStep.GeneratingCode);
        reported.Should().Be(PipelineStep.GeneratingCode);
    }

    // A plain connection converts to a source, so a layer that passed `Current` on would freeze it silently.
    [Theory]
    [InlineData(WorkItemTaskType.Implementation)]
    [InlineData(WorkItemTaskType.Consolidation)]
    public async Task WorkItemExecutorRouter_PassesTheSourceOn(WorkItemTaskType taskType)
    {
        var pipeline = new Mock<IPipelineExecutor>();
        var consolidation = new Mock<IConsolidationExecutor>();
        consolidation.Setup(c => c.ExecuteAsync(It.IsAny<ConsolidationJobMessage>(), It.IsAny<HubConnectionSource>(),
                It.IsAny<OutputBatcher?>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConsolidationJobResult { JobId = "job-1", Success = true });
        var router = new WorkItemExecutorRouter(pipeline.Object, consolidation.Object, Mock.Of<Serilog.ILogger>());
        await using var batcher = new OutputBatcher();

        await router.ExecuteAsync(CreateAssignment(taskType), _source, batcher, null, CancellationToken.None);

        var received = pipeline.Invocations.Concat(consolidation.Invocations).Should().ContainSingle().Subject;
        received.Arguments[1].Should().BeSameAs(_source);
    }

    [Fact]
    public async Task AgentJobRunner_PassesTheSourceOn()
    {
        HubConnectionSource? received = null;
        await using var batcher = new OutputBatcher();

        await AgentJobRunner.ExecuteAsync(new AgentJobExecutionRequest(
            (_, connection, _, _, _) =>
            {
                received = connection;
                return Task.FromResult(new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow });
            },
            CreateAssignment(WorkItemTaskType.Implementation), _source, batcher, null));

        received.Should().BeSameAs(_source);
    }

    // The connection is replaced after the executor took the source: the token for the brain clone, which the
    // proxy requests, and the final report must both go to the new one.
    [Fact]
    public async Task LocalConsolidationExecutor_CallsTheCurrentConnection()
    {
        _replacement.InvokeException = new HubException("no token");
        HubConnectionSource? reporterSource = null;
        var reporterFactory = ReporterFactory(source =>
        {
            reporterSource = source;
            _current = _replacement;
        });
        var workspace = Path.Combine(Path.GetTempPath(), $"hub-source-{Guid.NewGuid():N}");
        var executor = new LocalConsolidationExecutor(Mock.Of<IKiroCliOrchestrator>(), Mock.Of<IHttpClientFactory>(),
            Mock.Of<Serilog.ILogger>(), reporterFactory: reporterFactory.Object);
        var job = new ConsolidationJobMessage
        {
            JobId = "job-1",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs =
            [
                new ProviderConfig
                {
                    Id = "brain", DisplayName = "brain", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub,
                    RepositoryRole = RepositoryRole.Brain,
                    Settings = new Dictionary<string, string>
                    {
                        [ProviderSettingKeys.ApiUrl] = "http://localhost:1",
                        [ProviderSettingKeys.Owner] = "owner",
                        [ProviderSettingKeys.Repo] = "brain",
                        [ProviderSettingKeys.BaseBranch] = "main"
                    }
                },
                new ProviderConfig { Id = "agent", DisplayName = "agent", Kind = ProviderKind.Agent, ProviderType = ProviderTypes.KiroCli }
            ],
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = workspace }
        };
        await using var batcher = new OutputBatcher();

        try
        {
            var result = await executor.ExecuteAsync(job, _source, batcher, null, CancellationToken.None);

            result.Success.Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
        }

        reporterSource.Should().BeSameAs(_source);
        _replacement.Invocations.Select(i => i.MethodName).Should()
            .Contain(HubMethodNames.RequestTokenRefresh)
            .And.Contain(HubMethodNames.ReportConsolidationComplete);
        _replaced.Invocations.Should().BeEmpty();
    }

    /// <summary>A factory of real reporters that shows the test which source each one gets.</summary>
    internal static Mock<IPipelineReporterFactory> ReporterFactory(Action<HubConnectionSource> onCreate)
    {
        var factory = new Mock<IPipelineReporterFactory>();
        factory.Setup(f => f.Create(It.IsAny<HubConnectionSource>(), It.IsAny<OutputBatcher>(), It.IsAny<string>(),
                It.IsAny<PipelineRun>(), It.IsAny<Action<PipelineStep?>?>()))
            .Returns((HubConnectionSource source, OutputBatcher batcher, string jobId, PipelineRun run, Action<PipelineStep?>? onStep) =>
            {
                onCreate(source);
                return new PipelineSignalRReporter(source, batcher, jobId, run, onStep, Mock.Of<Serilog.ILogger>());
            });
        return factory;
    }

    private static PipelineRun CreateRun() => new()
    {
        RunId = "job-1",
        IssueIdentifier = Issue,
        IssueTitle = "Test issue",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow
    };

    private static JobAssignmentMessage CreateAssignment(WorkItemTaskType taskType) => new()
    {
        JobId = "job-1",
        TaskType = taskType,
        IssueIdentifier = Issue,
        IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = Issue, Title = "Test", Description = "", Labels = [] },
        ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
        RepoProviderConfigId = "repo",
        AgentProviderConfigId = "agent",
        PipelineConfiguration = new PipelineConfiguration(),
        ProviderConfigs = [],
        ReviewerConfigs = [],
        QualityGateConfigs = [],
        IssueComments = [],
        InitiatedBy = "test"
    };
}
