using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services.Steps;

/// <summary>
/// Isolated unit tests for <see cref="RunQualityGatesStep"/> using mocked <see cref="IQualityGateExecutor"/>.
/// Decision (Issue #297): Approach 1 — interfaces already exist and are mockable.
/// </summary>
public class RunQualityGatesStepIsolatedTests
{
    private readonly Mock<IQualityGateExecutor> _qualityGates = new();
    private readonly Mock<IConfigurationStore> _configStore = new();
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Serilog.ILogger _logger = new Serilog.LoggerConfiguration().CreateLogger();
    private readonly PipelineRun _run;

    public RunQualityGatesStepIsolatedTests()
    {
        _run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.RunningQualityGates,
            RepositoryName = "owner/repo",
            WorkspacePath = "/tmp/test"
        };
    }

    private PipelineStepContext BuildContext()
    {
        return new PipelineStepContext
        {
            Run = _run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp" },
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = new CancellationTokenSource(),
            ConfigStore = _configStore.Object,
            Callbacks = _callbacks.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = _qualityGates.Object,
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger),
            Logger = _logger
        };
    }

    [Fact]
    public async Task ExecuteAsync_UsesPreResolvedQualityGateConfigs_WhenSet()
    {
        var qgcs = new List<QualityGateConfiguration>
        {
            new() { DisplayName = "TestQGC", CompilationCommand = "dotnet build" }
        };

        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = qgcs;

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        _qualityGates.Verify(x => x.ProceedToQualityGatesAsync(
            It.Is<QualityGateContext>(qgc => qgc.QualityGateConfigs.Count == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        _configStore.Verify(x => x.LoadQualityGateConfigsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ResolvesFromConfigStore_WhenPreResolvedIsNull()
    {
        var qgcs = new List<QualityGateConfiguration>
        {
            new() { DisplayName = "FromStore", CompilationCommand = "mvn compile" }
        };
        _configStore.Setup(x => x.LoadQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(qgcs);

        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = null;

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        _configStore.Verify(x => x.LoadQualityGateConfigsAsync(It.IsAny<CancellationToken>()), Times.Once);
        _qualityGates.Verify(x => x.ProceedToQualityGatesAsync(
            It.Is<QualityGateContext>(qgc => qgc.QualityGateConfigs.Count == 1 && qgc.QualityGateConfigs[0].DisplayName == "FromStore"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsContinue_WhenRunNotInTerminalState()
    {
        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        var result = await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsStop_WhenRunTransitionsToFailed()
    {
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => _run.CurrentStep = PipelineStep.Failed);

        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        var result = await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsStop_WhenRunTransitionsToCompleted()
    {
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => _run.CurrentStep = PipelineStep.Completed);

        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        var result = await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsStop_WhenRunTransitionsToCancelled()
    {
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => _run.CurrentStep = PipelineStep.Cancelled);

        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        var result = await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task ExecuteAsync_PassesCorrectContextProperties_ToQualityGateExecutor()
    {
        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        _qualityGates.Verify(x => x.ProceedToQualityGatesAsync(
            It.Is<QualityGateContext>(qgc =>
                qgc.Run == _run &&
                qgc.Config == context.Config &&
                qgc.Callbacks == _callbacks.Object),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_PropagatesInjectedSecrets_ToQualityGateContext()
    {
        // Verifies that InjectedSecrets set on PipelineStepContext flow into QualityGateContext
        // so the QualityGateExecutor can forward them to the fix agent (issue #1913).
        var secrets = new Dictionary<string, string>
        {
            ["NUGET_KEY"] = "secret-nuget-value",
            ["REGISTRY_TOKEN"] = "registry-token-value"
        };

        var context = BuildContext();
        context.InjectedSecrets = secrets;
        context.PreResolvedQualityGateConfigs = [];

        QualityGateContext? capturedContext = null;
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateContext, CancellationToken>((ctx, _) => capturedContext = ctx);

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        capturedContext.Should().NotBeNull();
        capturedContext!.InjectedSecrets.Should().NotBeNull();
        capturedContext.InjectedSecrets.Should().ContainKey("NUGET_KEY").WhoseValue.Should().Be("secret-nuget-value");
        capturedContext.InjectedSecrets.Should().ContainKey("REGISTRY_TOKEN").WhoseValue.Should().Be("registry-token-value");
    }

    [Fact]
    public async Task ExecuteAsync_NullInjectedSecrets_PropagatesNullToQualityGateContext()
    {
        var context = BuildContext();
        context.InjectedSecrets = null;
        context.PreResolvedQualityGateConfigs = [];

        QualityGateContext? capturedContext = null;
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateContext, CancellationToken>((ctx, _) => capturedContext = ctx);

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        capturedContext.Should().NotBeNull();
        capturedContext!.InjectedSecrets.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_SetsNoReviewCallback_WhenNoReviewedTree()
    {
        QualityGateContext? capturedContext = null;
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateContext, CancellationToken>((ctx, _) => capturedContext = ctx);
        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        capturedContext.Should().NotBeNull();
        capturedContext!.ReviewChangesSinceReview.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_SetsReviewCallback_WhenReviewedTreeIsRecorded()
    {
        _run.ReviewedTreeSha = "abc";
        QualityGateContext? capturedContext = null;
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateContext, CancellationToken>((ctx, _) => capturedContext = ctx);
        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        capturedContext.Should().NotBeNull();
        capturedContext!.ReviewChangesSinceReview.Should().NotBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_ReviewCallback_BuildsAgentPhaseContextAndCallsAgentExecution()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "42",
            Title = "Test",
            Description = "Test description",
            Labels = ["bug"]
        };
        var parsedIssue = new ParsedIssue { RequirementsSection = "Requirements", AcceptanceCriteria = ["AC1"] };
        var reviewers = new List<ReviewerConfiguration>
        {
            new()
            {
                DisplayName = "Test Reviewer",
                Agents = [new ReviewAgent { Name = "Agent1", Prompt = "Review as Agent1" }]
            }
        };
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        _run.ReviewedTreeSha = "abc";
        var context = BuildContext();
        context.PreResolvedQualityGateConfigs = [];
        context.Issue = issue;
        context.ParsedIssue = parsedIssue;
        context.ResolvedReviewerConfigs = reviewers;

        var agentExecution = Mock.Get(context.AgentExecution);
        agentExecution
            .Setup(a => a.ReviewChangesSinceReviewAsync(
                It.IsAny<AgentPhaseContext>(),
                It.IsAny<IReadOnlyList<ReviewerConfiguration>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        QualityGateContext? capturedContext = null;
        _qualityGates
            .Setup(x => x.ProceedToQualityGatesAsync(It.IsAny<QualityGateContext>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateContext, CancellationToken>((ctx, _) => capturedContext = ctx);

        await new RunQualityGatesStep().ExecuteAsync(context, CancellationToken.None);

        capturedContext.Should().NotBeNull();
        var callback = capturedContext!.ReviewChangesSinceReview;
        callback.Should().NotBeNull();
        var result = await callback!(token);

        result.Should().BeTrue();
        agentExecution.Verify(a => a.ReviewChangesSinceReviewAsync(
            It.Is<AgentPhaseContext>(c => c.Run == _run && c.Issue == issue && c.ParsedIssue == parsedIssue),
            It.Is<IReadOnlyList<ReviewerConfiguration>?>(r => r == reviewers),
            It.Is<CancellationToken>(t => t == token)), Times.Once);
    }
}
