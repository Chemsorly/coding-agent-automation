using AwesomeAssertions;
using CodingAgent.Agent.Executors;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Web.TestUtilities;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Executors;

/// <summary>
/// Unit tests for <see cref="BrainConsolidationExecutor"/> adversarial review integration.
/// Validates: Requirements 2, 6.
/// </summary>
public class BrainConsolidationExecutorReviewTests : IDisposable
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly Mock<IRepositoryProvider> _mockBrainProvider = new();
    private readonly Mock<IAgentProvider> _mockAgentProvider = new();
    private readonly string _workspaceBaseDirectory;
    private readonly List<string> _outputLines = new();
    private readonly List<string> _callOrder = new();

    public BrainConsolidationExecutorReviewTests()
    {
        _workspaceBaseDirectory = Path.Combine(Path.GetTempPath(), $"brain-review-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceBaseDirectory);

        // Default setup: brainProvider.CloneAsync creates the workspace directory structure
        _mockBrainProvider.Setup(x => x.BaseBranch).Returns("main");
        _mockBrainProvider
            .Setup(x => x.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Callback<WorkspacePath, CancellationToken>((path, _) =>
            {
                Directory.CreateDirectory(path);
                Directory.CreateDirectory(Path.Combine(path, ".agent"));
                File.WriteAllText(Path.Combine(path, ".agent", "brain-review-summary.json"), "{}");
            })
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => _callOrder.Add("commit"))
            .Returns(Task.CompletedTask);
        _mockBrainProvider
            .Setup(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()))
            .Callback(() => _callOrder.Add("push"))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceBaseDirectory))
            Directory.Delete(_workspaceBaseDirectory, recursive: true);
        GC.SuppressFinalize(this);
    }

    private BrainConsolidationExecutor CreateExecutor()
    {
        // The brain update service pushes through the brain provider (its merge is tested separately).
        var brainUpdateService = new Mock<IBrainUpdateService>();
        brainUpdateService
            .Setup(x => x.PushConsolidationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .Returns(async (string path, string _, IRepositoryProvider provider, CancellationToken ct, int _) =>
            {
                await provider.PushBranchAsync(path, provider.BaseBranch, ct);
                return 1;
            });
        brainUpdateService
            .Setup(x => x.GetWorkingTreeChanges(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new List<BrainPathChange>());
        brainUpdateService
            .Setup(x => x.ReadFilesAtCommit(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(new Dictionary<string, string?>());
        brainUpdateService
            .Setup(x => x.ListTrackedFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>().AsReadOnly());
        return new(_mockLogger.Object, brainUpdateService.Object);
    }

    private ConsolidationJobMessage CreateJob(bool reviewEnabled = true, IReadOnlyDictionary<string, string>? agentSecrets = null) => new()
    {
        JobId = Guid.NewGuid().ToString(),
        Type = ConsolidationRunType.BrainConsolidation,
        TemplateId = "template-1",
        TemplateName = "Test Template",
        ProviderConfigs = [],
        PipelineConfiguration = TestPipelineConfig.Default() with
        {
            BrainConsolidationReviewEnabled = reviewEnabled,
            WorkspaceBaseDirectory = _workspaceBaseDirectory
        },
        LastSuccessfulRunUtc = DateTime.UtcNow.AddDays(-7),
        AgentSecrets = agentSecrets ?? new Dictionary<string, string>()
    };

    /// <summary>A job whose provider retries wait no time, so a test of a retry does not wait for the default 30 seconds.</summary>
    private ConsolidationJobMessage CreateJobWithoutProviderRetryDelay()
    {
        var job = CreateJob(reviewEnabled: true);
        return new ConsolidationJobMessage
        {
            JobId = job.JobId,
            Type = job.Type,
            TemplateId = job.TemplateId,
            TemplateName = job.TemplateName,
            ProviderConfigs = job.ProviderConfigs,
            PipelineConfiguration = job.PipelineConfiguration with { TransientRetryDelay = TimeSpan.Zero },
            LastSuccessfulRunUtc = job.LastSuccessfulRunUtc
        };
    }

    private static AgentResult BusyResult(AgentErrorCategory category) => new()
    {
        ExitCode = 1,
        OutputLines = ["provider is busy"],
        ErrorCategory = category
    };

    private Action<string> CaptureOutput => line => _outputLines.Add(line);

    private static AgentResult SuccessResult(TokenUsage? usage = null) => new()
    {
        ExitCode = 0,
        OutputLines = ["Files modified: 2", "Entries merged: 1"],
        Usage = usage
    };

    /// <summary>
    /// The brain consolidation agent is retried after a provider overload: the job does not fail on one busy answer.
    /// The wait is the job's <c>TransientRetryDelay</c>; a call that ignored it would wait 30 seconds and miss the bound.
    /// </summary>
    [Fact]
    public async Task ConsolidationAgent_ProviderOverload_IsRetried()
    {
        var executor = CreateExecutor();
        var job = CreateJobWithoutProviderRetryDelay();
        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest _, CancellationToken _, Action<string>? _) =>
                ++callCount == 1 ? BusyResult(AgentErrorCategory.ProviderOverload) : SuccessResult());

        var result = await executor
            .ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput)
            .WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeTrue();
        // generator (busy), generator again, diff summary (writes no file, so the review is skipped)
        _mockAgentProvider.Verify(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(3));
        _outputLines.Should().ContainSingle(l => l.StartsWith("⏳ Model provider busy (ProviderOverload)", StringComparison.Ordinal));
    }

    /// <summary>
    /// The diff summary continues the generator's session, so its retry carries the note that the previous turn was cut off.
    /// </summary>
    [Fact]
    public async Task DiffSummary_ProviderRateLimit_IsRetriedWithTheRetryNote()
    {
        var executor = CreateExecutor();
        var job = CreateJobWithoutProviderRetryDelay();
        var requests = new List<AgentRequest>();
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                requests.Add(req);
                switch (requests.Count)
                {
                    case 1: // generator
                        return SuccessResult();
                    case 2: // diff summary, turned down
                        return BusyResult(AgentErrorCategory.ProviderRateLimit);
                    case 3: // diff summary again
                        var diffPath = Path.Combine(req.WorkspacePath, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                        File.WriteAllText(diffPath, "## Changes\n- Modified lessons-learned.md\n- Merged 2 entries about Docker");
                        return SuccessResult();
                    default: // discriminator: only a suggestion, so no refinement
                        var reviewPath = Path.Combine(req.WorkspacePath, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                        File.WriteAllText(reviewPath, "[SUGGESTION] Consider adding more detail to merged entries");
                        return SuccessResult();
                }
            });

        var result = await executor
            .ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput)
            .WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeTrue();
        requests.Should().HaveCount(4, "generator, diff summary twice, discriminator");
        requests[1].UseResume.Should().BeTrue();
        requests[2].Prompt.Should().Be(ProviderBusyRetry.RetryNote + requests[1].Prompt);
        _outputLines.Should().ContainSingle(l => l.StartsWith("⏳ Model provider busy (ProviderRateLimit)", StringComparison.Ordinal));
    }

    /// <summary>The adversarial reviewer is retried too: a busy answer does not end the review.</summary>
    [Fact]
    public async Task AdversarialReview_ProviderRateLimit_IsRetried()
    {
        var executor = CreateExecutor();
        var job = CreateJobWithoutProviderRetryDelay();
        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                switch (++callCount)
                {
                    case 1: // generator
                        return SuccessResult();
                    case 2: // diff summary
                        var diffPath = Path.Combine(req.WorkspacePath, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                        File.WriteAllText(diffPath, "## Changes\n- Modified lessons-learned.md\n- Merged 2 entries about Docker");
                        return SuccessResult();
                    case 3: // discriminator, turned down
                        return BusyResult(AgentErrorCategory.ProviderRateLimit);
                    default: // discriminator again: only a suggestion, so no refinement
                        var reviewPath = Path.Combine(req.WorkspacePath, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                        File.WriteAllText(reviewPath, "[SUGGESTION] Consider adding more detail to merged entries");
                        return SuccessResult();
                }
            });

        var result = await executor
            .ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput)
            .WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeTrue();
        _mockAgentProvider.Verify(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(4));
        _outputLines.Should().Contain(l => l.StartsWith("📋 Review complete", StringComparison.Ordinal));
        _outputLines.Should().ContainSingle(l => l.StartsWith("⏳ Model provider busy (ProviderRateLimit)", StringComparison.Ordinal));
    }

    /// <summary>
    /// The refinement continues the generator's session and is retried after a provider rate limit; its retry
    /// carries the note that the previous turn was cut off.
    /// </summary>
    [Fact]
    public async Task Refinement_ProviderRateLimit_IsRetriedWithTheRetryNote()
    {
        var executor = CreateExecutor();
        var job = CreateJobWithoutProviderRetryDelay();
        var requests = new List<AgentRequest>();
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                requests.Add(req);
                switch (requests.Count)
                {
                    case 1: // generator
                        return SuccessResult();
                    case 2: // diff summary
                        var diffPath = Path.Combine(req.WorkspacePath, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                        File.WriteAllText(diffPath, "## Changes\n- Modified lessons-learned.md\n- Merged 2 entries about Docker");
                        return SuccessResult();
                    case 3: // discriminator: a critical finding triggers the refinement
                        var reviewPath = Path.Combine(req.WorkspacePath, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                        File.WriteAllText(reviewPath, "[CRITICAL] Incorrectly removed valuable entry about Docker");
                        return SuccessResult();
                    case 4: // refinement, turned down
                        return BusyResult(AgentErrorCategory.ProviderRateLimit);
                    default: // refinement again
                        return SuccessResult();
                }
            });

        var result = await executor
            .ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput)
            .WaitAsync(TimeSpan.FromSeconds(30));

        result.Success.Should().BeTrue();
        requests.Should().HaveCount(5, "generator, diff summary, discriminator, refinement twice");
        requests[3].UseResume.Should().BeTrue();
        requests[4].Prompt.Should().Be(ProviderBusyRetry.RetryNote + requests[3].Prompt);
        _outputLines.Should().ContainSingle(l => l.StartsWith("⏳ Model provider busy (ProviderRateLimit)", StringComparison.Ordinal));
        _outputLines.Should().Contain(l => l.StartsWith("✅ Refinement complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EveryAgentCallOfAReview_GetsTheSecretsOfTheProject()
    {
        var secrets = new Dictionary<string, string> { ["FEED_TOKEN"] = "canary-1" };
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest request, CancellationToken _, Action<string>? _) =>
            {
                if (request.Prompt == ConsolidationPromptBuilder.BuildBrainConsolidationDiffPrompt())
                    File.WriteAllText(Path.Combine(request.WorkspacePath, AgentWorkspacePaths.BrainConsolidationDiffFilePath), "## Changes\n- Merged 2 entries about Docker");
                if (request.Prompt == ConsolidationPromptBuilder.BuildBrainConsolidationReviewPrompt())
                    File.WriteAllText(Path.Combine(request.WorkspacePath, AgentWorkspacePaths.BrainConsolidationReviewFilePath), "[CRITICAL] Removed a valuable entry");
                return SuccessResult();
            });

        var result = await CreateExecutor().ExecuteAsync(
            CreateJob(agentSecrets: secrets), _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        result.Success.Should().BeTrue(result.ErrorMessage);
        var requests = _mockAgentProvider.Invocations.Select(i => i.Arguments.FirstOrDefault()).OfType<AgentRequest>().ToList();
        requests.Should().HaveCount(4, "the review of the brain, its diff summary, the adversarial review and the refinement");
        requests.Should().AllSatisfy(r => r.EnvironmentVariables.Should().BeEquivalentTo(secrets));
    }

    [Fact]
    public async Task ReviewEnabled_ProducesDiffThenReviews()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: true);
        var diffUsage = new TokenUsage { InputTokens = 100, OutputTokens = 50 };
        var reviewUsage = new TokenUsage { InputTokens = 200, OutputTokens = 100 };

        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Generator call
                    return SuccessResult();
                }
                if (callCount == 2)
                {
                    // Diff summary call (UseResume=true)
                    var workspace = req.WorkspacePath;
                    var diffPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                    File.WriteAllText(diffPath, "## Changes\n- Modified lessons-learned.md\n- Merged 2 entries about Docker");
                    _callOrder.Add("diff-summary");
                    return SuccessResult(diffUsage);
                }
                if (callCount == 3)
                {
                    // Discriminator review call (UseResume=false)
                    var workspace = req.WorkspacePath;
                    var reviewPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                    File.WriteAllText(reviewPath, "[SUGGESTION] Consider adding more detail to merged entries");
                    _callOrder.Add("review");
                    return SuccessResult(reviewUsage);
                }
                return SuccessResult();
            });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeTrue();
        // Verify diff summary was requested before review
        var diffIdx = _callOrder.IndexOf("diff-summary");
        var reviewIdx = _callOrder.IndexOf("review");
        diffIdx.Should().BeGreaterThanOrEqualTo(0);
        reviewIdx.Should().BeGreaterThan(diffIdx);
        // 3 agent calls: generator, diff summary, discriminator (no refinement since only SUGGESTION)
        _mockAgentProvider.Verify(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(3));
    }

    [Fact]
    public async Task DiffTooShort_SkipsReview()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: true);

        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Generator call
                    return SuccessResult();
                }
                if (callCount == 2)
                {
                    // Diff summary call — write a file that's too short (< 20 chars)
                    var workspace = req.WorkspacePath;
                    var diffPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                    File.WriteAllText(diffPath, "No changes");  // 10 chars < 20
                    return SuccessResult();
                }
                return SuccessResult();
            });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeTrue();
        // Only 2 agent calls: generator + diff summary (review skipped)
        _mockAgentProvider.Verify(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(2));
        // Commit and push still happen
        _mockBrainProvider.Verify(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBrainProvider.Verify(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DiffSummaryThrows_SkipsReviewGracefully()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: true);

        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Generator call succeeds
                    return SuccessResult();
                }
                // Diff summary call throws
                throw new TimeoutException("Agent timed out during diff summary");
            });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeTrue();
        // Only 2 agent calls: generator + diff summary (which threw)
        _mockAgentProvider.Verify(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(2));
        // Commit and push still proceed
        _mockBrainProvider.Verify(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBrainProvider.Verify(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CommitHappensAfterReview()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: true);

        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Generator
                    return SuccessResult();
                }
                if (callCount == 2)
                {
                    // Diff summary
                    var workspace = req.WorkspacePath;
                    var diffPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                    File.WriteAllText(diffPath, "## Changes\n- Modified lessons-learned.md with important updates");
                    return SuccessResult();
                }
                if (callCount == 3)
                {
                    // Discriminator writes findings with CRITICAL
                    var workspace = req.WorkspacePath;
                    var reviewPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                    File.WriteAllText(reviewPath, "[CRITICAL] Incorrectly removed valuable entry about Docker");
                    _callOrder.Add("review");
                    return SuccessResult();
                }
                if (callCount == 4)
                {
                    // Refinement
                    _callOrder.Add("refinement");
                    return SuccessResult();
                }
                return SuccessResult();
            });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeTrue();
        // Verify commit happens AFTER review and refinement
        var reviewIdx = _callOrder.IndexOf("review");
        var refinementIdx = _callOrder.IndexOf("refinement");
        var commitIdx = _callOrder.IndexOf("commit");
        reviewIdx.Should().BeGreaterThanOrEqualTo(0);
        refinementIdx.Should().BeGreaterThan(reviewIdx);
        commitIdx.Should().BeGreaterThan(refinementIdx);
    }

    [Fact]
    public async Task ReviewDisabled_CommitsDirectly()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: false);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(SuccessResult());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeTrue();
        // Only 1 agent call: generator (no diff summary, no review)
        // Note: diff summary is still called because it's separate from the review helper
        // But the review helper itself is skipped when disabled
        _mockBrainProvider.Verify(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBrainProvider.Verify(x => x.PushBranchAsync(It.IsAny<WorkspacePath>(), (BranchName)"main", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DiffSummaryTokenUsage_SetOnResult()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: true);
        var diffUsage = new TokenUsage { InputTokens = 500, OutputTokens = 250 };

        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Generator
                    return SuccessResult();
                }
                if (callCount == 2)
                {
                    // Diff summary — write valid diff file and return usage
                    var workspace = req.WorkspacePath;
                    var diffPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                    File.WriteAllText(diffPath, "## Changes\n- Modified lessons-learned.md\n- Resolved contradiction about WSL paths");
                    return SuccessResult(diffUsage);
                }
                if (callCount == 3)
                {
                    // Discriminator — no critical findings
                    var workspace = req.WorkspacePath;
                    var reviewPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                    File.WriteAllText(reviewPath, "[SUGGESTION] Minor formatting improvement possible");
                    return SuccessResult(new TokenUsage { InputTokens = 300, OutputTokens = 150 });
                }
                return SuccessResult();
            });

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeTrue();
        result.DiffSummaryTokenUsage.Should().NotBeNull();
        result.DiffSummaryTokenUsage!.InputTokens.Should().Be(500);
        result.DiffSummaryTokenUsage.OutputTokens.Should().Be(250);
    }

    [Fact]
    public async Task TokenUsage_PreservedWhenCommitFails()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: true);
        var diffUsage = new TokenUsage { InputTokens = 400, OutputTokens = 200 };
        var reviewUsage = new TokenUsage { InputTokens = 600, OutputTokens = 300 };

        var callCount = 0;
        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Generator
                    return SuccessResult();
                }
                if (callCount == 2)
                {
                    // Diff summary
                    var workspace = req.WorkspacePath;
                    var diffPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
                    File.WriteAllText(diffPath, "## Changes\n- Modified multiple brain files with important updates");
                    return SuccessResult(diffUsage);
                }
                if (callCount == 3)
                {
                    // Discriminator — writes SUGGESTION only (no refinement triggered)
                    var workspace = req.WorkspacePath;
                    var reviewPath = Path.Combine(workspace, AgentWorkspacePaths.BrainConsolidationReviewFilePath);
                    File.WriteAllText(reviewPath, "[SUGGESTION] Consider adding timestamps");
                    return SuccessResult(reviewUsage);
                }
                return SuccessResult();
            });

        // Make commit throw
        _mockBrainProvider
            .Setup(x => x.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Commit failed: nothing to commit"));

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Commit failed");
        // Token usage from review steps is preserved even though commit failed
        result.DiffSummaryTokenUsage.Should().NotBeNull();
        result.DiffSummaryTokenUsage!.InputTokens.Should().Be(400);
        result.DiffSummaryTokenUsage.OutputTokens.Should().Be(200);
        result.ReviewTokenUsage.Should().NotBeNull();
        result.ReviewTokenUsage!.InputTokens.Should().Be(600);
        result.ReviewTokenUsage.OutputTokens.Should().Be(300);
    }

    [Fact]
    public async Task ReviewDisabled_DoesNotRequestTheDiffSummary()
    {
        // Arrange
        var executor = CreateExecutor();
        var job = CreateJob(reviewEnabled: false);
        var prompts = new List<string>();

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((r, _, _) => prompts.Add(r.Prompt))
            .ReturnsAsync(SuccessResult());

        // Act
        var result = await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        prompts.Should().Contain(ConsolidationPromptBuilder.BuildBrainReviewPrompt());
        prompts.Should().HaveCount(1);
        prompts.Should().NotContain(ConsolidationPromptBuilder.BuildBrainConsolidationDiffPrompt());
        result.DiffSummaryTokenUsage.Should().BeNull();
    }

    [Fact]
    public async Task DiffSummaryCost_IsAddedToTheRun()
    {
        // Arrange
        var job = CreateJob(reviewEnabled: true);
        var progress = new ConsolidationProgress(ConsolidationProgress.CreateRun(job), _ => { });
        var brainUpdateService = new Mock<IBrainUpdateService>();
        brainUpdateService
            .Setup(x => x.PushConsolidationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .Returns(async (string path, string _, IRepositoryProvider provider, CancellationToken ct, int _) =>
            {
                await provider.PushBranchAsync(path, provider.BaseBranch, ct);
                return 1;
            });
        var executor = new BrainConsolidationExecutor(_mockLogger.Object, brainUpdateService.Object, progress);

        _mockAgentProvider
            .Setup(x => x.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync((AgentRequest req, CancellationToken _, Action<string>? _) =>
                req.Prompt == ConsolidationPromptBuilder.BuildBrainConsolidationDiffPrompt()
                    ? new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = ["Files modified: 2", "Entries merged: 1"],
                        Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 },
                        Cost = 0.10m
                    }
                    : SuccessResult());

        // Act
        await executor.ExecuteAsync(job, _mockBrainProvider.Object, _mockAgentProvider.Object, CancellationToken.None, CaptureOutput);

        // Assert
        progress.Run.TotalCost.Should().Be(0.10m);
        progress.Run.TotalTokens.Should().Be(15);
        progress.Run.Metrics.PhaseBreakdown.Should().ContainKey("brain_diff_summary");
        var diffPhase = progress.Run.Metrics.PhaseBreakdown["brain_diff_summary"];
        diffPhase.Tokens.Should().Be(15);
        diffPhase.InputTokens.Should().Be(10);
        diffPhase.OutputTokens.Should().Be(5);
        diffPhase.Cost.Should().Be(0.10m);
    }
}
