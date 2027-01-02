using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="WriteProjectContextStep"/>.
/// Verifies .agent/project-context.md generation for cross-repo decomposition.
/// Feature: 029-pipeline-projects
/// </summary>
public class WriteProjectContextStepTests : IDisposable
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<Serilog.ILogger> _logger = new();
    private readonly string _workspacePath;

    public WriteProjectContextStepTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"write-ctx-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspacePath))
            Directory.Delete(_workspacePath, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ExecuteAsync_ProjectContextIsNull_ReturnsContinueWithoutWritingFile()
    {
        // Arrange
        var run = CreateRun();
        var context = BuildContext(run, projectContext: null);
        var step = new WriteProjectContextStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);
        var agentDir = Path.Combine(_workspacePath, ".agent");
        Directory.Exists(agentDir).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_ProjectContextHasRepositories_GeneratesProjectContextMd()
    {
        // Arrange
        var projectContext = new DecompositionProjectContext
        {
            ProjectName = "MyProject",
            Repositories =
            [
                new RepositoryTarget
                {
                    TemplateName = "backend-api",
                    Description = "Backend REST API service",
                    DecompositionEnabled = true,
                    Available = true,
                    Labels = ["csharp", "dotnet"]
                },
                new RepositoryTarget
                {
                    TemplateName = "frontend-web",
                    Description = "React web frontend",
                    DecompositionEnabled = false,
                    Available = true,
                    Labels = ["typescript", "react"]
                }
            ]
        };

        var run = CreateRun();
        var context = BuildContext(run, projectContext);
        var step = new WriteProjectContextStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);

        var filePath = Path.Combine(_workspacePath, ".agent", "project-context.md");
        File.Exists(filePath).Should().BeTrue();

        var content = await File.ReadAllTextAsync(filePath);
        content.Should().Contain("# Project Context");
        content.Should().Contain("**Project:** MyProject");
        content.Should().Contain("### backend-api");
        content.Should().Contain("- **Description:** Backend REST API service");
        content.Should().Contain("- **Decomposition enabled:** True");
        content.Should().Contain("- **Status:** ✓");
        content.Should().Contain("- **Labels:** csharp, dotnet");
        content.Should().Contain("### frontend-web");
        content.Should().Contain("- **Decomposition enabled:** False");
        content.Should().Contain("- **Labels:** typescript, react");
        content.Should().Contain("## Routing Instructions");
    }

    [Fact]
    public async Task ExecuteAsync_RepositoryWithEmptyLabels_NoLabelsLineInOutput()
    {
        // Arrange
        var projectContext = new DecompositionProjectContext
        {
            ProjectName = "NoLabelsProject",
            Repositories =
            [
                new RepositoryTarget
                {
                    TemplateName = "service-a",
                    Description = "Service A",
                    DecompositionEnabled = true,
                    Available = true,
                    Labels = [] // empty labels
                }
            ]
        };

        var run = CreateRun();
        var context = BuildContext(run, projectContext);
        var step = new WriteProjectContextStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);

        var filePath = Path.Combine(_workspacePath, ".agent", "project-context.md");
        var content = await File.ReadAllTextAsync(filePath);

        // The "Labels:" line should NOT appear for repos with empty labels
        content.Should().NotContain("- **Labels:**");
    }

    [Fact]
    public async Task ExecuteAsync_UnavailableRepository_ShowsUnavailableStatus()
    {
        // Arrange
        var projectContext = new DecompositionProjectContext
        {
            ProjectName = "MixedAvailability",
            Repositories =
            [
                new RepositoryTarget
                {
                    TemplateName = "healthy-service",
                    Description = "Healthy service",
                    DecompositionEnabled = true,
                    Available = true,
                    Labels = []
                },
                new RepositoryTarget
                {
                    TemplateName = "broken-service",
                    Description = "Broken service",
                    DecompositionEnabled = true,
                    Available = false,
                    Labels = []
                }
            ]
        };

        var run = CreateRun();
        var context = BuildContext(run, projectContext);
        var step = new WriteProjectContextStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);

        var filePath = Path.Combine(_workspacePath, ".agent", "project-context.md");
        var content = await File.ReadAllTextAsync(filePath);

        // healthy-service should show ✓
        content.Should().Contain("### healthy-service");
        content.Should().Contain("- **Status:** ✓");

        // broken-service should show ⚠️ unavailable
        content.Should().Contain("### broken-service");
        content.Should().Contain("- **Status:** ⚠️ unavailable");
    }

    [Theory]
    [InlineData(PipelineRunType.DecompositionAnalysis)]
    [InlineData(PipelineRunType.EpicReview)]
    [InlineData(PipelineRunType.Decomposition)]
    [InlineData(PipelineRunType.Triage)]
    [InlineData(PipelineRunType.Implementation)]
    public async Task ExecuteAsync_RunType_SelectsExactPhaseTextForBothSections(PipelineRunType runType)
    {
        // Arrange
        var projectContext = new DecompositionProjectContext
        {
            ProjectName = "PhaseProject",
            Repositories =
            [
                new RepositoryTarget
                {
                    TemplateName = "backend-api",
                    Description = "Backend REST API service",
                    DecompositionEnabled = true,
                    Available = true,
                    Labels = []
                }
            ]
        };
        var run = CreateRun(runType: runType);
        var context = BuildContext(run, projectContext);
        var step = new WriteProjectContextStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);
        var content = (await File.ReadAllTextAsync(Path.Combine(_workspacePath, ".agent", "project-context.md")))
            .ReplaceLineEndings("\n");
        var (intro, rules) = ExpectedPhaseText(runType);
        var routing = string.Join("\n", rules.Select(r => $"- {r}"));

        content.Should().Contain($"## Available Repositories\n\n{intro}\n\n");
        content.Should().Contain($"## Routing Instructions\n\n{routing}\n");

        PipelineRunType[] phaseTypes =
        [
            PipelineRunType.DecompositionAnalysis,
            PipelineRunType.EpicReview,
            PipelineRunType.Decomposition,
            PipelineRunType.Triage
        ];
        if (phaseTypes.Contains(runType))
        {
            foreach (var other in phaseTypes.Where(t => t != runType))
            {
                var (otherIntro, otherRules) = ExpectedPhaseText(other);
                var otherRouting = string.Join("\n", otherRules.Select(r => $"- {r}"));
                content.Should().NotContain(otherIntro);
                content.Should().NotContain(otherRouting);
            }
        }

        if (runType is PipelineRunType.DecompositionAnalysis or PipelineRunType.EpicReview)
            content.Should().NotContain("targetRepository");
        else
            content.Should().Contain("targetRepository");
    }

    private static (string Intro, string[] Rules) ExpectedPhaseText(PipelineRunType runType) => runType switch
    {
        PipelineRunType.DecompositionAnalysis => (
            "When proposing sub-issues, assign each to the most appropriate repository in the `Repository` column of the plan. Values must EXACTLY match a repository name below (case-sensitive).",
            [
                "Write the exact template name above into the `Repository` column of each sub-issue",
                "If an issue spans multiple repositories, assign it to the PRIMARY repository and name the others in its scope",
                "Sub-issues without a repository will be created in the default repository"
            ]),
        PipelineRunType.EpicReview => (
            "Check the epic's goals in all of these repositories: the workspace root is one of them, the others are read-only clones. Name the repository that must change in the `repository` field of each missing part. Values must EXACTLY match a repository name below (case-sensitive).",
            [
                "Set each missing part's `repository` to the exact name above",
                "If a gap spans repositories, propose one part per repository",
                "Never change, commit or push the read-only clones"
            ]),
        PipelineRunType.Triage => (
            "Investigate any of these repositories: the workspace root is one of them, the others are read-only clones. Assign each draft to the repository that must change using the `targetRepository` field. Values must EXACTLY match a repository name below (case-sensitive).",
            [
                "Set each draft's `targetRepository` to the exact name above of the repository that must change",
                "If a fix spans repositories, propose one draft per repository",
                "Never change, commit or push the read-only clones"
            ]),
        _ => (
            "When proposing decomposed issues, assign each to the most appropriate repository using the `targetRepository` field. Values must EXACTLY match a repository name below (case-sensitive).",
            [
                "Set `targetRepository` in each sub-issue JSON file to the exact template name above",
                "If an issue spans multiple repositories, assign to the PRIMARY repository and note cross-cutting dependencies in the issue body",
                "Issues without `targetRepository` will be created in the default repository"
            ])
    };

    [Fact]
    public async Task ExecuteAsync_FileWriteThrows_ReturnsStepResultContinueAndLogsWarning()
    {
        // Arrange — create a file where the .agent directory should be,
        // so Directory.CreateDirectory throws IOException (file exists at path).
        var blockerFile = Path.Combine(_workspacePath, ".agent");
        File.WriteAllText(blockerFile, "I am a file, not a directory");
        // Now workspace points to a path whose .agent entry is a file — CreateDirectory will throw.
        // TODO: This relies on Directory.CreateDirectory throwing when a file exists at the target path,
        // which is POSIX/Win32 behaviour but is not a documented .NET BCL contract. Consider injecting a
        // file-system abstraction that can be faulted deterministically for a more robust test.

        var run = CreateRun(_workspacePath);
        var projectContext = new DecompositionProjectContext
        {
            ProjectName = "FailProject",
            Repositories =
            [
                new RepositoryTarget
                {
                    TemplateName = "some-repo",
                    Description = "Some repo",
                    DecompositionEnabled = true,
                    Available = true,
                    Labels = []
                }
            ]
        };
        var context = BuildContext(run, projectContext);
        var step = new WriteProjectContextStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert — exception is swallowed; run continues
        result.Should().Be(StepResult.Continue);

        // Assert — warning was logged with the run ID
        // TODO: Tighten this Verify to check the actual RunId value is forwarded, e.g.:
        //   It.Is<string>(id => id == run.RunId) as the third argument instead of It.IsAny<string>().
        // The current matcher accepts any string (or even an empty/null value), so a regression that
        // drops or changes the RunId in the log call would not be caught. Also note that Moq's handling
        // of Serilog's params object[] overload may differ between versions — consider using
        // It.IsAny<object>() or It.IsAny<object[]>() if the verify behaves unexpectedly.
        _logger.Verify(
            l => l.Warning(
                It.IsAny<Exception>(),
                It.IsAny<string>(),
                It.IsAny<string>()),
            Times.Once);
    }

    #region Helpers

    private PipelineStepContext BuildContext(PipelineRun run, DecompositionProjectContext? projectContext)
    {
        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp", MaxDecompositionSubIssues = 10 },
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger.Object),
            Logger = _logger.Object,
            ProjectContext = projectContext
        };
    }

    private PipelineRun CreateRun(string? workspacePath = null, PipelineRunType runType = PipelineRunType.Decomposition) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "42",
        IssueTitle = "Test Epic",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        RunType = runType,
        WorkspacePath = workspacePath ?? _workspacePath
    };

    #endregion
}
