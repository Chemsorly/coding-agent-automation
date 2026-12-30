using AwesomeAssertions;
using CodingAgent.Agent.Executors;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using Moq;

namespace CodingAgent.Agent.UnitTests.Executors;

/// <summary>
/// Unit tests for <see cref="BrainConsolidationExecutor"/>.
/// Tests: commits and pushes on success, marks failed when the push fails, refuses a read-only brain.
/// The merge of a rejected push is tested in BrainUpdateServiceConsolidationMergeTests.
/// </summary>
public class BrainConsolidationExecutorTests
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly Mock<IRepositoryProvider> _mockBrainProvider = new();
    private readonly Mock<IAgentProvider> _mockAgentProvider = new();
    private readonly Mock<IBrainUpdateService> _mockBrainUpdateService = new();

    public BrainConsolidationExecutorTests()
    {
        // The brain update service pushes through the brain provider; a push it cannot merge fails like the provider's.
        _mockBrainUpdateService
            .Setup(x => x.PushConsolidationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .Returns(async (string path, string _, IRepositoryProvider provider, CancellationToken ct, int _) =>
            {
                await provider.PushBranchAsync(path, provider.BaseBranch, ct);
                return 1;
            });
        // Validation reads the files of the commit the agent started from; an empty brain unless a test says otherwise.
        _mockBrainUpdateService
            .Setup(x => x.ReadFilesAtCommit(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Dictionary<string, string?>());
    }

    private BrainConsolidationExecutor CreateExecutor() => new(_mockLogger.Object, _mockBrainUpdateService.Object);

    private async Task ArrangeValidReviewAsync(ConsolidationJobMessage job, string summaryJson = "{}")
    {
        var summaryFilePath = Path.Combine(Path.GetTempPath(), job.JobId, ".agent", "brain-review-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(summaryFilePath)!);
        await File.WriteAllTextAsync(summaryFilePath, summaryJson);
        _mockBrainUpdateService.Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>())).Returns(new List<BrainPathChange>());
        _mockBrainUpdateService.Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());
    }

    private static ConsolidationJobMessage CreateJob(string? jobId = null, bool brainReadOnly = false) => new()
    {
        JobId = jobId ?? Guid.NewGuid().ToString(),
        Type = ConsolidationRunType.BrainConsolidation,
        TemplateId = "template-1",
        TemplateName = "Test Template",
        ProviderConfigs = [],
        PipelineConfiguration = new PipelineConfiguration { BrainReadOnly = brainReadOnly, WorkspaceBaseDirectory = Path.GetTempPath() },
        LastSuccessfulRunUtc = DateTime.UtcNow.AddDays(-7)
    };

    [Fact]
    public async Task ExecuteAsync_AgentSucceeds_CommitsAndPushes()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 3", "Entries merged: 5", "Contradictions resolved: 1", "Entries pruned: 2"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.JobId.Should().Be(job.JobId);
        result.Summary.Should().NotBeNullOrWhiteSpace();

        _mockBrainProvider.Verify(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBrainProvider.Verify(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.Is<string>(m => m.Contains(job.JobId)), It.IsAny<CancellationToken>()), Times.Once);
        _mockBrainProvider.Verify(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()), Times.Once);
        // The push goes through the consolidation merge, with the commit's message.
        _mockBrainUpdateService.Verify(x => x.PushConsolidationAsync(
            It.IsAny<string>(), It.Is<string>(m => m.Contains(job.JobId)), _mockBrainProvider.Object,
            It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_BrainReadOnly_DoesNotCloneOrRunTheAgent()
    {
        // Arrange: the configuration resolved at claim time makes the brain read-only for the template
        var executor = CreateExecutor();
        var job = CreateJob(brainReadOnly: true);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("read-only");
        _mockBrainProvider.Verify(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockAgentProvider.Verify(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _mockBrainUpdateService.Verify(x => x.PushConsolidationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_PushStillRejected_MarksRunAsFailed()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("non-fast-forward: push rejected"));

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 1"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.JobId.Should().Be(job.JobId);
        result.ErrorMessage.Should().Contain("non-fast-forward");
    }

    [Fact]
    public async Task ExecuteAsync_AgentFails_ReturnsFailedResult()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["Error: something went wrong"]
            });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("exit");

        // Should NOT attempt commit or push when agent fails
        _mockBrainProvider.Verify(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockBrainProvider.Verify(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_WithProgress_ReportsStepsInOrder()
    {
        // Arrange
        var job = CreateJob();
        var steps = new List<PipelineStep>();
        var progress = new ConsolidationProgress(ConsolidationProgress.CreateRun(job), steps.Add);
        var executor = new BrainConsolidationExecutor(_mockLogger.Object, _mockBrainUpdateService.Object, progress);

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Use It.IsAny for the callback param since TryGenerateDiffSummaryAsync now passes onOutputLine through
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 1", "Entries merged: 2", "Contradictions resolved: 0", "Entries pruned: 0"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        steps.Should().Equal(
            PipelineStep.CloningRepository,
            PipelineStep.ConsolidatingKnowledge,
            PipelineStep.ReviewingBrainChanges,
            PipelineStep.PushingBrainChanges);
    }

    [Fact]
    public async Task ExecuteAsync_AgentSucceeds_ReturnsBrainOutcome()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("3f9b2c1d0e");
        _mockBrainProvider
            .Setup(x => x.GetCommitWebUrl("3f9b2c1d0e"))
            .Returns("https://github.com/org/brain/commit/3f9b2c1d0e");

        _mockBrainUpdateService
            .Setup(x => x.PushConsolidationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .ReturnsAsync(2);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 3", "Entries merged: 5", "Contradictions resolved: 1", "Entries pruned: 2"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainOutcome.Should().NotBeNull();
        result.BrainOutcome!.PushedCommitSha.Should().Be("3f9b2c1d0e");
        result.BrainOutcome.PushedCommitUrl.Should().Be("https://github.com/org/brain/commit/3f9b2c1d0e");
        result.BrainOutcome.PushAttempts.Should().Be(2);
        result.BrainOutcome.BaseBranch.Should().Be("main");
    }

    [Fact]
    public async Task WhenReviewIsValid_OutcomeCarriesThePushedCommit()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("3f9b2c1d0e");
        _mockBrainProvider
            .Setup(x => x.GetCommitWebUrl("3f9b2c1d0e"))
            .Returns("https://github.com/org/brain/commit/3f9b2c1d0e");

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainOutcome.Should().NotBeNull();
        result.BrainOutcome!.PushedCommitSha.Should().Be("3f9b2c1d0e");
        result.BrainOutcome.PushedCommitUrl.Should().Be("https://github.com/org/brain/commit/3f9b2c1d0e");
        result.BrainOutcome.PushAttempts.Should().Be(1);
        result.BrainOutcome.BaseBranch.Should().Be("main");
    }

    [Fact]
    public async Task WhenReviewListsChanges_SummaryAndOutcomeComeFromTheReview()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("3f9b2c1d0e");
        // Counts in the agent's text are not part of the outcome.
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["Files modified: 3", "Entries merged: 5"] });
        const string line = """{"scope":"general","file":"general/SKILL.md","text":"For a, b"}""";
        await ArrangeValidReviewAsync(job,
            $$"""{"promoted":[{{line}},{{line}}],"retired":[{{line}}],"missedAgain":[{{line}},{{line}},{{line}}]}""");

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Summary.Should().Be("Brain review: 2 promoted, 0 appended, 1 retired, 3 missed again");
        result.BrainOutcome.Should().NotBeNull();
        result.BrainOutcome!.Promoted.Should().Be(2);
        result.BrainOutcome.Appended.Should().Be(0);
        result.BrainOutcome.Retired.Should().Be(1);
        result.BrainOutcome.MissedAgain.Should().Be(3);
        result.BrainOutcome.Lines.Should().HaveCount(6);
        result.BrainOutcome.FilesModified.Should().Be(0);
        result.BrainOutcome.EntriesMerged.Should().Be(0);
        result.BrainOutcome.PushedCommitSha.Should().Be("3f9b2c1d0e");
        result.BrainOutcome.PushAttempts.Should().Be(1);
        result.BrainOutcome.BaseBranch.Should().Be("main");
    }

    [Fact]
    public async Task ExecuteAsync_ShaCannotBeRead_StillSucceedsWithoutCommit()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("git log failed"));

        // TODO: PushConsolidationAsync is not set up here; Moq loose default returns Task.FromResult(0),
        // so pushAttempts = 0 and BrainOutcome.PushAttempts = 0, which cannot occur in production
        // (a successful push always returns ≥ 1). The regression is caught by
        // ExecuteAsync_AgentSucceeds_ReturnsBrainOutcome; consider adding a push mock returning 1 here
        // to make the scenario internally coherent.
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 3", "Entries merged: 5", "Contradictions resolved: 1", "Entries pruned: 2"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainOutcome.Should().NotBeNull();
        result.BrainOutcome!.PushedCommitSha.Should().BeNull();
        result.BrainOutcome.PushedCommitUrl.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_ShaIsEmpty_TreatsItAsNull()
    {
        // Verifies the string.IsNullOrEmpty guard: GetHeadCommitShaAsync returning "" is normalised to
        // null before being stored in BrainOutcome, and GetCommitWebUrl is never called with "".
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("");

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 3", "Entries merged: 5", "Contradictions resolved: 1", "Entries pruned: 2"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainOutcome.Should().NotBeNull();
        result.BrainOutcome!.PushedCommitSha.Should().BeNull("empty SHA must be normalised to null");
        result.BrainOutcome.PushedCommitUrl.Should().BeNull("URL must be null when SHA is null");
        _mockBrainProvider.Verify(x => x.GetCommitWebUrl(It.IsAny<string>()), Times.Never,
            "GetCommitWebUrl must not be called with an empty SHA");
    }

    [Fact]
    public async Task ExecuteAsync_PushFails_HasNoBrainOutcome()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockBrainUpdateService
            .Setup(x => x.PushConsolidationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .ThrowsAsync(new InvalidOperationException("non-fast-forward: push rejected"));

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Files modified: 1"]
            });
        await ArrangeValidReviewAsync(job);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainOutcome.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_CancelledBeforeBrainFileScan_ReturnsCancelledResult()
    {
        // Regression for issue #4014: when the CancellationToken is cancelled and the brain file scan
        // starts iterating, ct.ThrowIfCancellationRequested() inside the try block throws OCE. The
        // catch (OperationCanceledException) { throw; } re-throws it, it propagates through the outer
        // archive-step catch (which excludes OCE via `when (ex is not OperationCanceledException)`),
        // and WrapWithCancellationHandlingAsync converts it to a cancelled result.
        //
        // This also exercises the `catch (OperationCanceledException) { throw; }` branch added by the
        // fix — the branch is now reachable via ct.ThrowIfCancellationRequested() on each file.

        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        // Return paths successfully (CT is not checked by the mock); the OCE is thrown by
        // ct.ThrowIfCancellationRequested() inside the lambda on the first iteration.
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "general/SKILL.md" }.AsReadOnly());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, cts.Token);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().ContainEquivalentOf("cancel");
    }

    [Fact]
    public async Task ExecuteAsync_UnreadableBrainFile_ContinuesAndLogsWarning()
    {
        // Regression for issue #4014: when ListTrackedFilesAsync returns a path that does not exist on
        // disk, the FileNotFoundException thrown by new StreamReader(full, ...) was previously swallowed
        // by the bare catch {}, producing a BrainTrackedFile with firstLine==null with no diagnostic.
        // After the fix the exception is caught by catch (Exception ex), Logger.Warning is emitted, and
        // the executor continues to completion.
        //
        // The path "general/SKILL.md" is a v2 skill path. BrainV1Archiver.Plan only archives it when
        // firstLine is not the v2 skill marker ("<!-- brain:v2 skill -->"). Since the read failed,
        // firstLine remains null (the initialised default), so archival is planned; File.Move then fails
        // (the file does not exist) and Logger.Warning("Brain archive step failed...") is emitted.
        // The secondary assertion below confirms firstLine was not silently replaced with the marker
        // value, which would have suppressed the archival attempt.

        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // "general/SKILL.md" is a v2 skill path. It does not exist on disk, so StreamReader throws
        // FileNotFoundException. BrainV1Archiver archives it when firstLine != the skill marker,
        // letting File.Move failure serve as an indirect witness that firstLine was null/non-marker.
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "general/SKILL.md" }.AsReadOnly());
        // Prevent NullReferenceException in the review validation step (step 6) that would emit
        // an unrelated Warning and interfere with the warning-count assertions below.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        // Write a valid brain review summary so the validator passes. Without this, after the fix the
        // run returns Success = false (SummaryMissing) because GetWorkingTreeChanges + ReadFilesAtCommit
        // are both set up (making validation run) but no summary file exists on disk.
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        var summaryFilePath = Path.Combine(workspacePath, ".agent", "brain-review-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(summaryFilePath)!);
        await File.WriteAllTextAsync(summaryFilePath, "{}");

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue("the executor should continue past an unreadable brain file");

        // Primary: the fix's catch (Exception ex) branch was reached and emitted the "brain file" warning.
        // The compiler resolves Warning(ex, "Failed to read brain file {Path}", full) — where full is a
        // string — to Warning<string>(Exception?, string, string).
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(t => t.Contains("brain file")),
            It.IsAny<string>()),
            Times.AtLeastOnce);

        // Secondary (indirect firstLine==null witness): BrainV1Archiver scheduled the skill file for
        // archival (firstLine was null, not the v2 marker), File.Move failed, and the outer archive-step
        // catch emitted "Brain archive step failed". If firstLine had been replaced with the marker
        // "<!-- brain:v2 skill -->", no archival would have been planned and this warning would be absent.
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(t => t.Contains("Brain archive step failed")),
            It.IsAny<string>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task ArchiveStep_MovesV1FilesToArchive_AndCommitsBeforeTheAgent()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        var v1Files = new Dictionary<string, string>
        {
            ["general/SKILL.md"] = "# General\nA v1 general lesson.\n",
            ["notes/old.md"] = "# Notes\nA v1 note outside the v2 layout.\n",
        };
        const string markedSkillPath = "projects/app/SKILL.md";
        var markedSkill = $"{BrainLayout.SkillMarker}\n- [2+] For retries, back off (#1, #2).\n";

        // An older archive copy is already at one target: the move has to overwrite it.
        var trackedFiles = new Dictionary<string, string>(v1Files)
        {
            [markedSkillPath] = markedSkill,
            [$"{BrainLayout.ArchiveV1Directory}/notes/old.md"] = "A stale archive copy.\n",
        };

        // Only recorded here and asserted after the run: the archive step would swallow a failed assertion.
        var archivedAtCommit = false;
        var events = await ArrangeArchiveRunAsync(workspacePath, trackedFiles, onArchiveCommit: () =>
            archivedAtCommit = v1Files.All(file =>
                !File.Exists(FullPath(workspacePath, file.Key))
                && File.ReadAllText(FullPath(workspacePath, $"{BrainLayout.ArchiveV1Directory}/{file.Key}")) == file.Value));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        foreach (var (path, content) in v1Files)
        {
            File.ReadAllText(FullPath(workspacePath, $"{BrainLayout.ArchiveV1Directory}/{path}")).Should().Be(content);
            File.Exists(FullPath(workspacePath, path)).Should().BeFalse($"{path} was moved to the archive");
        }
        File.ReadAllText(FullPath(workspacePath, markedSkillPath)).Should().Be(markedSkill);
        File.Exists(FullPath(workspacePath, $"{BrainLayout.ArchiveV1Directory}/{markedSkillPath}")).Should().BeFalse();

        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            (WorkspacePath)workspacePath, BrainLayout.ArchiveCommitMessage, It.IsAny<CancellationToken>()), Times.Once);
        // The agent runs twice: the review itself and its diff summary.
        events.Should().Equal(
            BrainLayout.ArchiveCommitMessage, AgentCall, AgentCall, BrainLayout.ReviewCommitMessage(job.JobId));
        archivedAtCommit.Should().BeTrue("the archive commit must contain the moves");
    }

    [Fact]
    public async Task ArchiveStep_NothingToArchive_DoesNotMakeTheArchiveCommit()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        var events = await ArrangeArchiveRunAsync(workspacePath, new Dictionary<string, string>
        {
            ["projects/app/SKILL.md"] = $"{BrainLayout.SkillMarker}\n- [2+] For retries, back off (#1, #2).\n",
        });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        // The archive step ran to its end, so the missing commit is its decision and not an early failure.
        File.ReadAllText(FullPath(workspacePath, BrainLayout.ReadmePath)).Should().Be(BrainReadmeTemplate.Text);
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(t => t.Contains("Brain archive step failed")),
            It.IsAny<string>()),
            Times.Never);

        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), BrainLayout.ArchiveCommitMessage, It.IsAny<CancellationToken>()), Times.Never);
        events.Should().Equal(AgentCall, AgentCall, BrainLayout.ReviewCommitMessage(job.JobId));
    }

    [Fact]
    public async Task WhenReviewIsRefused_DoesNotCommitOrPush_AndReturnsFailed()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        // Set up both mocks so validation actually runs (not skipped via NullReferenceException).
        // With an empty changes list and no summary file on disk, CheckSummary returns SummaryMissing.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.SummaryMissing);
        result.ErrorMessage.Should().Contain(BrainReviewRefusalReasons.SummaryMissing);
        _mockBrainProvider.Verify(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockBrainUpdateService.Verify(x => x.PushConsolidationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task WhenReviewIsValid_CommitsAndPushes_WithTheReviewCommitMessage()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();

        // Write a valid brain review summary before executing. In production the main review agent
        // writes this file; in this test we write it directly to simulate a valid review.
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        var summaryFilePath = Path.Combine(workspacePath, ".agent", "brain-review-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(summaryFilePath)!);
        await File.WriteAllTextAsync(summaryFilePath, "{}");

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        // Set up both mocks so validation runs. Empty changes + valid summary → validator passes.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainReviewRefusalReason.Should().BeNull();
        _mockBrainProvider.Verify(
            x => x.CommitAllAsync(
                It.IsAny<WorkspacePath>(),
                It.Is<string>(m => m == BrainLayout.ReviewCommitMessage(job.JobId)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _mockBrainUpdateService.Verify(x => x.PushConsolidationAsync(
            It.IsAny<string>(),
            It.Is<string>(m => m == BrainLayout.ReviewCommitMessage(job.JobId)),
            _mockBrainProvider.Object,
            It.IsAny<CancellationToken>(),
            It.IsAny<int>()),
            Times.Once);
    }

    [Fact]
    public async Task ReviewAccepted_DeletesReviewedInboxFiles_AndKeepsOthers()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        Directory.CreateDirectory(workspacePath);

        var reviewed = new[]
        {
            BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "reviewed-a"),
            BrainLayout.InboxFileName(new DateOnly(2026, 12, 2), "reviewed-b"),
        };
        foreach (var rel in reviewed)
        {
            var full = Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, InboxFileContent(rel));
        }
        var alreadyGone = reviewed[0];
        var pushedAfterClone = BrainLayout.InboxFileName(new DateOnly(2026, 12, 3), "pushed-after-clone");

        var summaryFilePath = Path.Combine(workspacePath, ".agent", "brain-review-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(summaryFilePath)!);
        await File.WriteAllTextAsync(summaryFilePath, "{}");

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var inboxDeletedBeforeCommit = false;
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => inboxDeletedBeforeCommit = reviewed.All(rel =>
                !File.Exists(Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar)))))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback(() =>
            {
                // Called more than once (consolidation + diff summary), so keep this idempotent.
                // A run that pushed after this review cloned: not in the returned list, so it must survive.
                var pushed = Path.Combine(workspacePath, pushedAfterClone.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(pushed)!);
                File.WriteAllText(pushed, InboxFileContent(pushedAfterClone));
                // The review agent removes one inbox file it was given before the pipeline deletes it.
                var gone = Path.Combine(workspacePath, alreadyGone.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(gone)) File.Delete(gone);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)reviewed);
        _mockBrainUpdateService
            .Setup(x => x.GetSkillCommitsSinceLastReview(It.IsAny<string>()))
            .Returns((IReadOnlyList<BrainCommitInfo>)[]);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        foreach (var rel in reviewed)
        {
            File.Exists(Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar)))
                .Should().BeFalse($"the review consumed {rel}, including one the agent removed itself");
        }
        File.Exists(Path.Combine(workspacePath, pushedAfterClone.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeTrue("an inbox file pushed after the clone is not in the review input");
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        inboxDeletedBeforeCommit.Should().BeTrue(
            "the reviewed inbox files must be deleted before the commit so the deletions are staged");
        _mockLogger.Verify(l => l.Information(
            It.Is<string>(t => t.Contains("reviewed inbox files")),
            It.Is<int>(count => count == reviewed.Length),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task ReviewAccepted_UndeletableInboxFile_WarnsDeletesTheRestAndSucceeds()
    {
        // Arrange
        var executor = CreateExecutor();
        var older = BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "deletable");
        var newer = BrainLayout.InboxFileName(new DateOnly(2026, 12, 2), "undeletable");
        var (job, workspacePath, _) = await ArrangeSkillFileReviewAsync([older, newer]);
        // No changes to validate, so the review passes.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());

        // The inbox is deleted newest first, so the newer file fails before the older one has its turn.
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback(() =>
            {
                // A directory in the file's place makes File.Delete throw on every platform and for every user.
                var undeletable = FullPath(workspacePath, newer);
                if (!File.Exists(undeletable)) return; // The agent is called more than once.
                File.Delete(undeletable);
                Directory.CreateDirectory(undeletable);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        Directory.Exists(FullPath(workspacePath, newer)).Should().BeTrue("the newer inbox file could not be deleted");
        File.Exists(FullPath(workspacePath, older)).Should().BeFalse("one failed delete must not stop the others");
        _mockLogger.Verify(l => l.Warning(
            It.Is<Exception>(e => e is UnauthorizedAccessException),
            It.Is<string>(t => t.Contains("Failed to delete reviewed inbox file")),
            newer,
            job.JobId),
            Times.Once);
    }

    [Fact]
    public async Task ReviewRefused_KeepsInboxFiles()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        Directory.CreateDirectory(workspacePath);

        var reviewed = new[]
        {
            BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "refused-a"),
            BrainLayout.InboxFileName(new DateOnly(2026, 12, 2), "refused-b"),
        };
        foreach (var rel in reviewed)
        {
            var full = Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, InboxFileContent(rel));
        }

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        // No summary file on disk with empty changes: the validator refuses with SummaryMissing.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)reviewed);
        _mockBrainUpdateService
            .Setup(x => x.GetSkillCommitsSinceLastReview(It.IsAny<string>()))
            .Returns((IReadOnlyList<BrainCommitInfo>)[]);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.SummaryMissing);
        foreach (var rel in reviewed)
        {
            File.Exists(Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar)))
                .Should().BeTrue("a refused review keeps the inbox for a later run");
        }
        _mockLogger.Verify(l => l.Information(
            It.Is<string>(t => t.Contains("reviewed inbox files")),
            It.IsAny<int>(),
            It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ReviewValidationThrows_KeepsInboxFiles()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        Directory.CreateDirectory(workspacePath);

        var reviewed = new[]
        {
            BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "throws-a"),
        };
        foreach (var rel in reviewed)
        {
            var full = Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, InboxFileContent(rel));
        }

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        // GetWorkingTreeChanges is only called by the validation block, so throwing here leaves
        // reviewValidated false without breaking the archive step or the input writer.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new IOException("working tree unreadable"));
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)reviewed);
        _mockBrainUpdateService
            .Setup(x => x.GetSkillCommitsSinceLastReview(It.IsAny<string>()))
            .Returns((IReadOnlyList<BrainCommitInfo>)[]);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.ValidationError, "an unvalidated review must not be pushed");
        foreach (var rel in reviewed)
        {
            File.Exists(Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar)))
                .Should().BeTrue("an unvalidated review must not consume the inbox");
        }
        _mockBrainUpdateService.Verify(x => x.PushConsolidationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Never);
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), BrainLayout.ReviewCommitMessage(job.JobId), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenSkillLineIsInvalid_RepairRoundFixesIt_AndPushes()
    {
        // Arrange
        var executor = CreateExecutor();
        var reviewedInbox = BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "repair-accepted");
        var (job, workspacePath, prompts) = await ArrangeSkillFileReviewAsync([reviewedInbox]);
        SetupAgentRecordingPrompts(prompts, _ =>
            File.WriteAllText(Path.Combine(workspacePath, "general", "SKILL.md"),
                "<!-- brain:v2 skill -->\n- [2+] For a, b (#1, #2).\n"));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainReviewRefusalReason.Should().BeNull();
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(),
            It.Is<string>(m => m == BrainLayout.ReviewCommitMessage(job.JobId)),
            It.IsAny<CancellationToken>()), Times.Once);
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        File.Exists(Path.Combine(workspacePath, reviewedInbox.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeFalse("an accepted repair consumes the reviewed inbox, as any accepted review does");
    }

    [Fact]
    public async Task WhenRepairDoesNotFixTheLine_ReturnsRefusedWithoutCommit()
    {
        // Arrange
        var executor = CreateExecutor();
        var reviewedInbox = BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "repair-refused");
        var (job, workspacePath, prompts) = await ArrangeSkillFileReviewAsync([reviewedInbox]);
        SetupAgentRecordingPrompts(prompts);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.InvalidLine);
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        prompts.Single(p => p.Contains(RepairHeader)).Should().Contain("general/SKILL.md line 2",
            "the repair prompt must name the refused line from the validator detail");
        File.Exists(Path.Combine(workspacePath, reviewedInbox.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeTrue("a still-refused repair keeps the inbox for a later run");
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenRepairAgentFails_KeepsTheOriginalRefusal()
    {
        // Arrange
        var executor = CreateExecutor();
        var reviewedInbox = BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "repair-agent-failed");
        var (job, workspacePath, prompts) = await ArrangeSkillFileReviewAsync([reviewedInbox]);
        SetupAgentRecordingPrompts(prompts);

        // Last matching setup wins in Moq: a repair request returns a failure. The callback still repairs
        // the file, so removing the non-zero-exit guard would let the second validation accept it.
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains(RepairHeader)),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) =>
            {
                prompts.Add(request.Prompt);
                File.WriteAllText(Path.Combine(workspacePath, "general", "SKILL.md"),
                    "<!-- brain:v2 skill -->\n- [2+] For a, b (#1, #2).\n");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [] });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.InvalidLine);
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        File.Exists(Path.Combine(workspacePath, reviewedInbox.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeTrue("a failed repair keeps the inbox for a later run");
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenRepairAgentThrows_KeepsTheOriginalRefusal()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, _, prompts) = await ArrangeSkillFileReviewAsync();
        SetupAgentRecordingPrompts(prompts);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains(RepairHeader)),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) => prompts.Add(request.Prompt))
            .ThrowsAsync(new IOException("repair failed"));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.InvalidLine);
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenRepairValidationThrows_KeepsTheOriginalRefusal()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, workspacePath, prompts) = await ArrangeSkillFileReviewAsync();
        // The first validation reads the changes; the validation after the repair throws.
        _mockBrainUpdateService
            .SetupSequence(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange> { new("general/SKILL.md", BrainPathChangeKind.Modified) })
            .Throws(new IOException("git failed"));
        SetupAgentRecordingPrompts(prompts, _ =>
            File.WriteAllText(Path.Combine(workspacePath, "general", "SKILL.md"),
                "<!-- brain:v2 skill -->\n- [2+] For a, b (#1, #2).\n"));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.InvalidLine);
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenSummaryIsMissing_DoesNotRunARepairRound()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var prompts = new List<string>();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        SetupAgentRecordingPrompts(prompts);

        // No summary file on disk with empty changes: the validator refuses with SummaryMissing.
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.SummaryMissing);
        prompts.Any(p => p.Contains(RepairHeader)).Should().BeFalse();
    }

    [Fact]
    public async Task WhenPathIsDisallowed_DoesNotRunARepairRound()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob();
        var prompts = new List<string>();

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        SetupAgentRecordingPrompts(prompts);

        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange> { new("notes/x.md", BrainPathChangeKind.Added) });
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.DisallowedPath);
        prompts.Any(p => p.Contains(RepairHeader)).Should().BeFalse();
    }

    [Theory]
    [InlineData("# Pending", 1)]
    [InlineData(BrainLayout.PendingMarker, BrainLayout.PendingMaxLines + 1)]
    public async Task WhenPendingFileIsInvalid_RepairRoundFixesIt_AndPushes(string firstLine, int entries)
    {
        // Arrange
        var executor = CreateExecutor();
        var reviewedInbox = BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "pending-accepted");
        var (job, workspacePath, prompts) = await ArrangePendingFileReviewAsync(firstLine, entries, [reviewedInbox]);
        SetupAgentRecordingPrompts(prompts, _ =>
            WritePendingFile(workspacePath, BrainLayout.PendingMarker, Math.Min(entries, BrainLayout.PendingMaxLines)));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
        result.BrainReviewRefusalReason.Should().BeNull();
        prompts.Where(p => p.Contains(RepairHeader)).Should().ContainSingle()
            .Which.Should().Contain($"Fix only this problem, in `{BrainLayout.PendingPath}`.");
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(),
            It.Is<string>(m => m == BrainLayout.ReviewCommitMessage(job.JobId)),
            It.IsAny<CancellationToken>()), Times.Once);
        File.Exists(Path.Combine(workspacePath, reviewedInbox.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeFalse("an accepted repair consumes the reviewed inbox, as any accepted review does");
    }

    [Fact]
    public async Task WhenRepairDoesNotFixThePendingFile_ReturnsRefusedWithoutCommit()
    {
        // Arrange
        var executor = CreateExecutor();
        var reviewedInbox = BrainLayout.InboxFileName(new DateOnly(2026, 12, 1), "pending-refused");
        var (job, workspacePath, prompts) = await ArrangePendingFileReviewAsync("# Pending", 1, [reviewedInbox]);
        SetupAgentRecordingPrompts(prompts);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.PendingInvalid);
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        File.Exists(Path.Combine(workspacePath, reviewedInbox.Replace('/', Path.DirectorySeparatorChar)))
            .Should().BeTrue("a still-refused repair keeps the inbox for a later run");
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenTheRefinementBreaksThePendingFile_RepairRoundFixesIt_AndPushes()
    {
        // Arrange: the review leaves a valid file, and the refinement rewrites it without the marker.
        var executor = CreateExecutor();
        var (job, workspacePath, prompts) = await ArrangePendingFileReviewAsync(BrainLayout.PendingMarker, 1);
        var refinementPrompt = ConsolidationPromptBuilder.BuildBrainConsolidationRefinementPrompt();
        SetupAgentRecordingPrompts(prompts, _ => WritePendingFile(workspacePath, BrainLayout.PendingMarker, 2));
        SetupAgentStep(prompts, ConsolidationPromptBuilder.BuildBrainConsolidationDiffPrompt(), () =>
            File.WriteAllText(Path.Combine(workspacePath, AgentWorkspacePaths.BrainConsolidationDiffFilePath),
                "- general/SKILL.md: promoted one line about a flaky gate"));
        SetupAgentStep(prompts, ConsolidationPromptBuilder.BuildBrainConsolidationReviewPrompt(), () =>
            File.WriteAllText(Path.Combine(workspacePath, AgentWorkspacePaths.BrainConsolidationReviewFilePath),
                "[CRITICAL] The promoted line has one issue as evidence"));
        SetupAgentStep(prompts, refinementPrompt, () => WritePendingFile(workspacePath, "# Pending", 2));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        prompts.Should().Contain(refinementPrompt, "the refinement has to run for this case");
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        result.Success.Should().BeTrue();
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(),
            It.Is<string>(m => m == BrainLayout.ReviewCommitMessage(job.JobId)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Steering of the project (issue #5136) ──────────────────────────────────────────────────

    private static ConsolidationJobMessage CreateSteeringJob(string? projectSteering, string? repoSteering)
    {
        var job = CreateJob();
        return new ConsolidationJobMessage
        {
            JobId = job.JobId,
            Type = job.Type,
            TemplateId = job.TemplateId,
            TemplateName = job.TemplateName,
            ProviderConfigs = job.ProviderConfigs,
            PipelineConfiguration = job.PipelineConfiguration,
            LastSuccessfulRunUtc = job.LastSuccessfulRunUtc,
            ProjectSteeringContent = projectSteering,
            RepoSteeringContent = repoSteering
        };
    }

    /// <summary>
    /// Runs a review that changes nothing. <paramref name="atFirstAgentCall"/> reads the workspace when the agent is
    /// first called. The clone needs an empty folder, so nothing may be in the workspace before it.
    /// </summary>
    private async Task<(ConsolidationJobResult Result, List<string> Lines)> RunSteeringReviewAsync(
        ConsolidationJobMessage job, AgentProviderType providerType, Action<string> atFirstAgentCall,
        string? claudeRulesDirectory = null, string? openCodeDirectory = null, Action<string>? atClone = null)
    {
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var entriesAtClone = -1;
        var calls = 0;

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Callback<WorkspacePath, CancellationToken>((path, _) =>
            {
                entriesAtClone = Directory.Exists(path) ? Directory.GetFileSystemEntries(path).Length : 0;
                // What the clone brings: the summary lets the review pass.
                var summary = FullPath(path, AgentWorkspacePaths.BrainReviewSummaryFilePath);
                Directory.CreateDirectory(Path.GetDirectoryName(summary)!);
                File.WriteAllText(summary, "{}");
                atClone?.Invoke(path);
            })
            .Returns(Task.CompletedTask);
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());
        _mockAgentProvider.Setup(x => x.ProviderType).Returns(providerType);
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback(() =>
            {
                if (Interlocked.Increment(ref calls) == 1) atFirstAgentCall(workspacePath);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        try
        {
            var executor = new BrainConsolidationExecutor(
                _mockLogger.Object, _mockBrainUpdateService.Object, null, claudeRulesDirectory, openCodeDirectory);
            var result = await executor.ExecuteAsync(
                job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, lines.Enqueue);
            calls.Should().BePositive("the review has to reach the agent");
            entriesAtClone.Should().Be(0, "the clone needs an empty folder");
            return (result, [.. lines]);
        }
        finally
        {
            Directory.Delete(workspacePath, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_KiroCli_WritesTheSteeringFilesAfterTheCloneAndBeforeTheAgent()
    {
        (string? Project, string? Repo) seen = default;

        var (result, lines) = await RunSteeringReviewAsync(
            CreateSteeringJob("project steering", "repository steering"), AgentProviderType.KiroCli,
            workspace => seen = SteeringTestFiles.Read(Path.Combine(workspace, ".kiro", "steering")));

        result.Success.Should().BeTrue();
        seen.Project.Should().Contain("project steering").And.NotContain("repository steering");
        seen.Repo.Should().Contain("repository steering").And.NotContain("project steering");
        lines.Should().ContainSingle(l => l.Contains("pipeline steering"))
            .Which.Should().Be("📋 Wrote pipeline steering (project+repo) to .kiro/steering/");
    }

    [Fact]
    public async Task ExecuteAsync_KiroCliWithoutSteering_CreatesNoKiroFolder()
    {
        var kiroFolderSeen = true;

        var (result, lines) = await RunSteeringReviewAsync(
            CreateSteeringJob(null, null), AgentProviderType.KiroCli,
            workspace => kiroFolderSeen = Directory.Exists(Path.Combine(workspace, ".kiro")));

        result.Success.Should().BeTrue();
        kiroFolderSeen.Should().BeFalse();
        lines.Should().NotContain(l => l.Contains("pipeline steering"));
    }

    [Theory]
    [InlineData(AgentProviderType.ClaudeCode, "claude-rules")]
    [InlineData(AgentProviderType.OpenCode, "opencode")]
    public async Task ExecuteAsync_SteeringOutsideTheWorkspace_IsWrittenIntoThePassedDirectory(
        AgentProviderType providerType, string directoryName)
    {
        var root = Directory.CreateTempSubdirectory("brain-steering-").FullName;
        try
        {
            var expectedDirectory = Path.Combine(root, directoryName);
            (string? Project, string? Repo) seen = default;
            var kiroFolderSeen = true;

            // A brain review carries no repository steering.
            var (result, lines) = await RunSteeringReviewAsync(
                CreateSteeringJob("project steering", null), providerType,
                workspace =>
                {
                    seen = SteeringTestFiles.Read(expectedDirectory);
                    kiroFolderSeen = Directory.Exists(Path.Combine(workspace, ".kiro"));
                },
                claudeRulesDirectory: Path.Combine(root, "claude-rules"),
                openCodeDirectory: Path.Combine(root, "opencode"));

            result.Success.Should().BeTrue();
            seen.Project.Should().Contain("project steering");
            seen.Repo.Should().BeNull();
            kiroFolderSeen.Should().BeFalse();
            lines.Should().ContainSingle(l => l.Contains("pipeline steering"))
                .Which.Should().Be($"📋 Wrote pipeline steering (project) to {expectedDirectory}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A long-lived agent runs many jobs: a global brain review must not see another project's steering.</summary>
    [Theory]
    [InlineData(AgentProviderType.ClaudeCode)]
    [InlineData(AgentProviderType.OpenCode)]
    public async Task ExecuteAsync_WithoutSteering_RemovesTheSteeringOfAnEarlierJob(AgentProviderType providerType)
    {
        var directory = Directory.CreateTempSubdirectory("brain-steering-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "pipeline-project.md"), "of another project");
            File.WriteAllText(Path.Combine(directory, "pipeline-repo.md"), "of another repository");
            (string? Project, string? Repo) seen = ("not read", "not read");

            var (result, lines) = await RunSteeringReviewAsync(
                CreateSteeringJob(null, null), providerType,
                _ => seen = SteeringTestFiles.Read(directory),
                claudeRulesDirectory: directory, openCodeDirectory: directory);

            result.Success.Should().BeTrue();
            seen.Project.Should().BeNull();
            seen.Repo.Should().BeNull();
            lines.Should().NotContain(l => l.Contains("pipeline steering"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SteeringCannotBeWritten_LogsAWarningAndGoesOn()
    {
        var job = CreateSteeringJob("project steering", null);

        var (result, lines) = await RunSteeringReviewAsync(
            job, AgentProviderType.KiroCli, _ => { },
            // A file where the steering directory belongs makes the write fail.
            atClone: workspace => File.WriteAllText(Path.Combine(workspace, ".kiro"), ""));

        result.Success.Should().BeTrue();
        lines.Should().NotContain(l => l.Contains("pipeline steering"));
        _mockLogger.Verify(l => l.Warning(
            It.Is<Exception>(e => e is IOException),
            It.Is<string>(t => t.Contains("failed to write steering files")),
            "Brain consolidation",
            job.JobId), Times.Once);
    }

    [Fact]
    public async Task WhenSkillFileShrank_RepairRoundRestoresLines_AndPushes()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, workspacePath, prompts) = await ArrangeShrunkSkillReviewAsync();
        SetupAgentRecordingPrompts(prompts, _ => WriteGeneralSkill(workspacePath,
            "- [2+] For a, b (#1).", "- [2+] For c, d (#2).", "- [2+] For e, f (#3)."));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue(result.ErrorMessage);
        prompts.Where(p => p.Contains(RepairHeader)).Should().ContainSingle()
            .Which.Should().Contain("git show abc123:");
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), BrainLayout.ReviewCommitMessage(job.JobId), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenRepairDoesNotRestoreLines_ReturnsShrankWithTheFile()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, _, prompts) = await ArrangeShrunkSkillReviewAsync();
        SetupAgentRecordingPrompts(prompts);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.Success.Should().BeFalse();
        result.BrainReviewRefusalReason.Should().Be(BrainReviewRefusalReasons.Shrank);
        result.ErrorMessage.Should().Be(
            "Brain review refused: shrank (general/SKILL.md: 3 of 4 lines removed or reworded, at most 2 allowed)");
        prompts.Count(p => p.Contains(RepairHeader)).Should().Be(1);
        _mockBrainProvider.Verify(x => x.CommitAllAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        // Both validations, before and after the repair, compare with the commit the run started from.
        _mockBrainUpdateService.Verify(x => x.ReadFilesAtCommit(It.IsAny<string>(), "abc123"), Times.Exactly(2));
    }

    [Fact]
    public async Task WhenLineIsInvalid_MessageDoesNotShowTheLine()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, _, prompts) = await ArrangeSkillFileReviewAsync();
        SetupAgentRecordingPrompts(prompts);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.ErrorMessage.Should().Be("Brain review refused: invalid_line");
    }

    [Fact]
    public async Task WhenPendingFileStaysInvalid_MessageNamesTheFile()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, _, prompts) = await ArrangePendingFileReviewAsync("# Pending", 1);
        SetupAgentRecordingPrompts(prompts);

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.ErrorMessage.Should().Be("Brain review refused: pending_invalid (review/pending.md)");
    }

    [Fact]
    public async Task WhenValidationThrows_MessageDoesNotShowTheException()
    {
        // Arrange
        var executor = CreateExecutor();
        var (job, _, prompts) = await ArrangeSkillFileReviewAsync();
        SetupAgentRecordingPrompts(prompts);
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new IOException("working tree unreadable"));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None);

        // Assert
        result.ErrorMessage.Should().Be("Brain review refused: validation_error");
    }

    private const string RepairHeader = "## Brain Review Repair";

    private const string AgentCall = "agent";

    private static string FullPath(string workspacePath, string relativePath) =>
        Path.Combine(workspacePath, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// Writes <paramref name="trackedFiles"/> into the workspace as the content of the cloned brain and arranges a
    /// review that passes. Returns the commit messages and agent calls in the order they happen.
    /// </summary>
    private async Task<List<string>> ArrangeArchiveRunAsync(
        string workspacePath, Dictionary<string, string> trackedFiles, Action? onArchiveCommit = null)
    {
        var allFiles = new Dictionary<string, string>(trackedFiles)
        {
            [AgentWorkspacePaths.BrainReviewSummaryFilePath] = "{}",
        };
        foreach (var (relativePath, content) in allFiles)
        {
            var full = FullPath(workspacePath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }

        var events = new List<string>();
        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<WorkspacePath, string, CancellationToken>((_, message, _) =>
            {
                events.Add(message);
                if (message == BrainLayout.ArchiveCommitMessage) onArchiveCommit?.Invoke();
            })
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback(() => events.Add(AgentCall))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(trackedFiles.Keys.ToList());
        _mockBrainUpdateService
            .Setup(x => x.GetSkillCommitsSinceLastReview(It.IsAny<string>()))
            .Returns((IReadOnlyList<BrainCommitInfo>)[]);

        return events;
    }

    private async Task<(ConsolidationJobMessage job, string workspacePath, List<string> prompts)>
        ArrangeSkillFileReviewAsync(IReadOnlyList<string>? reviewedInbox = null)
    {
        var job = CreateJob();
        var workspacePath = Path.Combine(Path.GetTempPath(), job.JobId);
        Directory.CreateDirectory(Path.Combine(workspacePath, "general"));
        await File.WriteAllTextAsync(Path.Combine(workspacePath, "general", "SKILL.md"),
            "<!-- brain:v2 skill -->\n- [1] For a, b (#1).\n");
        var summaryFilePath = Path.Combine(workspacePath, ".agent", "brain-review-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(summaryFilePath)!);
        await File.WriteAllTextAsync(summaryFilePath, "{}");

        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange> { new("general/SKILL.md", BrainPathChangeKind.Modified) });
        _mockBrainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());

        if (reviewedInbox is { Count: > 0 })
        {
            foreach (var rel in reviewedInbox)
            {
                var full = Path.Combine(workspacePath, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, InboxFileContent(rel));
            }
            _mockBrainUpdateService
                .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(reviewedInbox);
            _mockBrainUpdateService
                .Setup(x => x.GetSkillCommitsSinceLastReview(It.IsAny<string>()))
                .Returns((IReadOnlyList<BrainCommitInfo>)[]);
        }

        return (job, workspacePath, new List<string>());
    }

    private async Task<(ConsolidationJobMessage job, string workspacePath, List<string> prompts)>
        ArrangePendingFileReviewAsync(string firstLine, int entries, IReadOnlyList<string>? reviewedInbox = null)
    {
        var arranged = await ArrangeSkillFileReviewAsync(reviewedInbox);
        WritePendingFile(arranged.workspacePath, firstLine, entries);
        _mockBrainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange> { new(BrainLayout.PendingPath, BrainPathChangeKind.Modified) });
        return arranged;
    }

    /// <summary>
    /// A review that left one of the four lines <c>general/SKILL.md</c> had at the base commit <c>abc123</c>.
    /// </summary>
    private async Task<(ConsolidationJobMessage job, string workspacePath, List<string> prompts)> ArrangeShrunkSkillReviewAsync()
    {
        var arranged = await ArrangeSkillFileReviewAsync();
        WriteGeneralSkill(arranged.workspacePath, "- [2+] For a, b (#1).");
        _mockBrainUpdateService.Setup(x => x.GetHeadCommitSha(It.IsAny<string>())).Returns("abc123");
        _mockBrainUpdateService
            .Setup(x => x.ReadFilesAtCommit(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Dictionary<string, string?>
            {
                ["general/SKILL.md"] = "<!-- brain:v2 skill -->\n- [2+] For a, b (#1).\n- [2+] For c, d (#2).\n- [2+] For e, f (#3).\n- [2+] For g, h (#4).\n",
            });
        return arranged;
    }

    private static void WriteGeneralSkill(string workspacePath, params string[] lines) =>
        File.WriteAllText(FullPath(workspacePath, BrainLayout.GeneralSkillPath),
            $"{BrainLayout.SkillMarker}\n{string.Join('\n', lines)}\n");

    private static void WritePendingFile(string workspacePath, string firstLine, int entries)
    {
        var path = Path.Combine(workspacePath, BrainLayout.PendingPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, [firstLine, .. Enumerable.Range(1, entries).Select(n => $"- cause {n} (#{n})")]);
    }

    /// <summary>Runs <paramref name="step"/> when the agent gets exactly this prompt. Call after <see cref="SetupAgentRecordingPrompts"/>.</summary>
    private void SetupAgentStep(List<string> prompts, string prompt, Action step)
    {
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.Is<AgentRequest>(r => r.Prompt == prompt), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) =>
            {
                prompts.Add(request.Prompt);
                step();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
    }

    private void SetupAgentRecordingPrompts(List<string> prompts, Action<string>? onRepairPrompt = null)
    {
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) =>
            {
                prompts.Add(request.Prompt);
                if (request.Prompt.Contains(RepairHeader))
                    onRepairPrompt?.Invoke(request.Prompt);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
    }

    private static string InboxFileContent(string runId) =>
        $"{BrainLayout.InboxMarker}\n# Run {runId}\n"
        + "- run type: implementation\n- outcome: succeeded\n"
        + "- repository: org/repo\n- stack labels: none\n- issue: #1\n"
        + "- skills injected from: none\n"
        + "\n## Candidates\n- [1] For a situation, do something (#1).\n";
}
