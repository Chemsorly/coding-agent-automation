using System.Collections.Concurrent;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Helpers;

/// <summary>A workspace, the mocks and the step context for the tests of the steps of an epic review.</summary>
internal sealed class EpicReviewStepHarness : IDisposable
{
    private readonly Serilog.Core.Logger _logger;
    private readonly CollectingSink _sink = new();

    public EpicReviewStepHarness()
    {
        Workspace = Directory.CreateTempSubdirectory("epic-review-test-").FullName;
        _logger = new Serilog.LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger();
        Run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Epic",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.EpicReview,
            ProjectId = "epic-review-project",
            ProjectName = "Epic Review Project",
            WorkspacePath = Workspace
        };

        Callbacks.Setup(c => c.TransitionTo(It.IsAny<PipelineStep>())).Callback<PipelineStep>(Transitions.Add);
        Callbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>())).Callback<string>(OutputLines.Add);
    }

    public string Workspace { get; }
    public PipelineRun Run { get; }
    public Mock<IPipelineCallbacks> Callbacks { get; } = new();
    public Mock<IAgentIssueOperations> IssueOps { get; } = new();
    public Mock<IAgentProvider> AgentProvider { get; } = new();
    public List<PipelineStep> Transitions { get; } = [];
    public List<string> OutputLines { get; } = [];
    public IReadOnlyCollection<LogEvent> LogEvents => _sink.Events;

    public PipelineStepContext Context(PipelineConfiguration? config = null, DecompositionProjectContext? projectContext = null) =>
        new()
        {
            Run = Run,
            Config = config ?? new PipelineConfiguration { WorkspaceBaseDirectory = Workspace },
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = AgentProvider.Object,
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = Callbacks.Object,
            IssueOps = IssueOps.Object,
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger),
            Logger = _logger,
            ProjectContext = projectContext
        };

    /// <summary>A project of two repositories, as a project epic's review gets it.</summary>
    public static DecompositionProjectContext Project() => new()
    {
        ProjectName = "Shop",
        Repositories =
        [
            new RepositoryTarget { TemplateName = "api", Description = "The API" },
            new RepositoryTarget { TemplateName = "web", Description = "The web app" }
        ]
    };

    /// <summary>The full path of <paramref name="relativePath"/> in the workspace.</summary>
    public string PathOf(string relativePath) => Path.Combine(Workspace, relativePath);

    public void Write(string relativePath, string content)
    {
        var path = PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        _logger.Dispose();
        if (Directory.Exists(Workspace))
            Directory.Delete(Workspace, recursive: true);
    }

    // Not the harness itself: the logger disposes a sink that is disposable
    private sealed class CollectingSink : Serilog.Core.ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }
}
