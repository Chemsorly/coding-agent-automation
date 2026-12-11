using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="WriteLinkedIssueContextStep"/>.
/// Verifies implementation-run linked issue context file writing.
/// </summary>
public sealed class WriteLinkedIssueContextStepTests : IDisposable
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Serilog.ILogger _logger = new Serilog.LoggerConfiguration().CreateLogger();
    private readonly List<CancellationTokenSource> _tokenSources = new();
    private readonly string _workspacePath;

    public WriteLinkedIssueContextStepTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"write-linked-issue-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspacePath))
            Directory.Delete(_workspacePath, recursive: true);
        foreach (var cts in _tokenSources)
            cts.Dispose();
        GC.SuppressFinalize(this);
    }

    private PipelineStepContext BuildContext(PipelineRun run)
    {
        var cts = new CancellationTokenSource();
        _tokenSources.Add(cts);
        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = run.WorkspacePath ?? "/tmp" },
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = cts,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger),
            Logger = _logger
        };
    }

    private PipelineRun MakeRun(IReadOnlyList<LinkedIssueContext>? linkedIssues, string? workspacePath = null) => new()
    {
        RunId = "test-run",
        IssueIdentifier = "1",
        IssueTitle = "Test",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        WorkspacePath = workspacePath ?? _workspacePath,
        RunType = PipelineRunType.Implementation,
        LinkedIssueContexts = linkedIssues
    };

    [Fact]
    public async Task ExecuteAsync_WithLinkedIssues_WritesOneFilePerIssue()
    {
        var run = MakeRun(
        [
            new() { Identifier = "3", Title = "First", Description = "First body", IsAuthorVerified = true },
            new() { Identifier = "12", Title = "Second", Description = "Second body", IsAuthorVerified = true }
        ]);

        var result = await new WriteLinkedIssueContextStep().ExecuteAsync(BuildContext(run), CancellationToken.None);

        result.Should().Be(StepResult.Continue);

        var firstPath = Path.Combine(_workspacePath, ".agent", "linked-issue-3.md");
        var secondPath = Path.Combine(_workspacePath, ".agent", "linked-issue-12.md");
        File.Exists(firstPath).Should().BeTrue();
        File.Exists(secondPath).Should().BeTrue();
        (await File.ReadAllTextAsync(firstPath)).Should().StartWith("# Issue #3: ");
    }

    [Fact]
    public async Task ExecuteAsync_UnverifiedAuthor_FileHasUnverifiedSection()
    {
        var run = MakeRun(
        [
            new() { Identifier = "5", Title = "Linked", Description = "Body", IsAuthorVerified = false }
        ]);

        await new WriteLinkedIssueContextStep().ExecuteAsync(BuildContext(run), CancellationToken.None);

        var filePath = Path.Combine(_workspacePath, ".agent", "linked-issue-5.md");
        var content = await File.ReadAllTextAsync(filePath);
        content.Should().Contain(UnverifiedInputText.SectionHeading);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_NullOrEmptyLinkedIssues_WritesNothing(bool isNull)
    {
        IReadOnlyList<LinkedIssueContext>? linkedIssues = isNull ? null : Array.Empty<LinkedIssueContext>();
        var run = MakeRun(linkedIssues);

        var result = await new WriteLinkedIssueContextStep().ExecuteAsync(BuildContext(run), CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var metadataDir = Path.Combine(_workspacePath, ".agent");
        if (Directory.Exists(metadataDir))
            Directory.GetFiles(metadataDir, "linked-issue-*.md").Should().BeEmpty();
        else
            Directory.Exists(metadataDir).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WriteFails_ContinuesWithoutThrowing()
    {
        var filePath = Path.Combine(_workspacePath, "workspace-is-a-file");
        await File.WriteAllTextAsync(filePath, "not a directory");
        var run = MakeRun(
        [
            new() { Identifier = "3", Title = "First", Description = "Body", IsAuthorVerified = true }
        ], workspacePath: filePath);

        var step = new WriteLinkedIssueContextStep();
        var result = StepResult.Stop;
        var act = async () => { result = await step.ExecuteAsync(BuildContext(run), CancellationToken.None); };

        await act.Should().NotThrowAsync();
        result.Should().Be(StepResult.Continue);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsContinue()
    {
        var run = MakeRun(
        [
            new() { Identifier = "3", Title = "First", Description = "Body", IsAuthorVerified = true }
        ]);

        var result = await new WriteLinkedIssueContextStep().ExecuteAsync(BuildContext(run), CancellationToken.None);

        result.Should().Be(StepResult.Continue);
    }

    [Fact]
    public void StepName_IsWriteLinkedIssueContext()
    {
        new WriteLinkedIssueContextStep().StepName.Should().Be("WriteLinkedIssueContext");
    }
}
