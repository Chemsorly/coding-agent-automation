using AwesomeAssertions;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.UnitTests.Helpers;
using KiroCliLib.Core;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Isolated unit tests for <see cref="AgentPhaseExecutor.ExecuteCodeGenerationAsync"/>.
/// Tests success path, timeout, exception handling, prompt override, and session capture.
/// </summary>
public class AgentPhaseExecutorCodeGenTests
{
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly PipelineConfiguration _config;
    private readonly AgentPhaseExecutor _executor;

    public AgentPhaseExecutorCodeGenTests()
    {
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _run = new PipelineRun
        {
            RunId = "test-run-codegen",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = "/tmp/workspace-codegen"
        };

        _config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1),
            TransientRetryDelay = TimeSpan.Zero
        };

        _executor = new AgentPhaseExecutor(_mockLogger.Object);

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.UpdateFileChangeStats(It.IsAny<PipelineRun>()))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task CodeGen_SuccessExitCode_ReturnsTrueAndTransitions()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Success, OutputLines = new[] { "Done" } });

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeTrue();
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.GeneratingCode), Times.Once);
    }

    [Fact]
    public async Task CodeGen_NonZeroNonTimeoutExitCode_ContinuesToQualityGates()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.GeneralFailure, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeTrue();
    }

    [Theory]
    [InlineData(AgentErrorCategory.PermanentAuthFailure)]
    [InlineData(AgentErrorCategory.ProviderMisconfigured)]
    public async Task CodeGen_PermanentProviderFailure_FailsAsInfrastructureInsteadOfRunningQualityGates(AgentErrorCategory category)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 4,
                OutputLines = ["Error: failed to set agent 'default': Mode 'default' not found"],
                ErrorCategory = category
            });

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeFalse("every fix attempt would fail the same way");
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.FailureReason.Should().Contain("Mode 'default' not found");
        _run.FinalLabel.Should().BeNull("the API applies agent:state:error; the phase swaps no label");
        _mockIssueOps.Verify(
            o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockCallbacks.Verify(
            c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
    }

    [Fact]
    public async Task CodeGen_TransientProviderFailure_ContinuesToQualityGates()
    {
        // The agent call retries a rate limit itself; when those retries are used up, the quality gate
        // loop waits it out without spending its own retries.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderRateLimit });

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeTrue();
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(AgentStallMonitor.MaxProviderRetries + 1));
    }

    [Fact]
    public async Task CodeGen_TimeoutExitCode_FailsPhase()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Timeout, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("timed out");
    }

    [Fact]
    public async Task CodeGen_OperationCancelledWithoutOrchestratorCts_FailsPhase()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new OperationCanceledException());

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("timed out");
    }

    [Fact]
    public async Task CodeGen_OperationCancelledWithoutOrchestratorCts_WhenHistoryWriteThrows_Propagates()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new OperationCanceledException());
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .ThrowsAsync(new InvalidOperationException("history down"));

        var act = () => _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        // The OCE handler is not wrapped by the method's broader catch, so no catch around the
        // shared helper's history write can swallow this.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("history down");
        _run.CompletedAt.Should().NotBeNull("the run is finalized before the history write");
    }

    [Fact]
    public async Task CodeGen_OperationCancelledWithOrchestratorCts_Rethrows()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new OperationCanceledException());

        var context = BuildContext(orchestratorCts: cts);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task CodeGen_ExceptionWithNoFileChanges_FailsPhase()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new IOException("disk full"));

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("no file changes");
    }

    [Fact]
    public async Task CodeGen_ExceptionWithFileChanges_ContinuesToQualityGates()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new IOException("connection reset"));
        _mockCallbacks.Setup(c => c.UpdateFileChangeStats(It.IsAny<PipelineRun>()))
            .Callback<PipelineRun>(r => r.FilesChangedCount = 3)
            .Returns(Task.CompletedTask);

        var result = await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        result.Should().BeTrue();
    }

    // ── ReportAgentFailure (issue #5166) ──

    [Fact]
    public async Task CodeGen_ExceptionWithFileChanges_ReportsTheErrorWithoutFailingTheRun()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new IOException("connection reset"));
        SetupFileChanges(3);

        var (result, reported) = await RunWithFailureListenerAsync();

        result.Should().BeTrue();
        reported.Should().Equal(("Code generation failed: connection reset", FailureReason.InfrastructureFailure));
        _run.FailureReason.Should().BeNull("the listener decides whether the run fails");
        _run.FailureCategory.Should().BeNull();
    }

    [Theory]
    [InlineData(AgentErrorCategory.None, "Agent exited with code 7")]
    [InlineData(AgentErrorCategory.ProviderRateLimit, "Agent exited with code 7 (ProviderRateLimit)")]
    public async Task CodeGen_NonZeroNonTimeoutExitCode_ReportsItOnceWithoutFailingTheRun(
        AgentErrorCategory errorCategory, string reason)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 7, OutputLines = [], ErrorCategory = errorCategory });

        var (result, reported) = await RunWithFailureListenerAsync();

        result.Should().BeTrue();
        reported.Should().Equal((reason, FailureReason.ExitCodeFailure));
        _run.FailureReason.Should().BeNull("the listener decides whether the run fails");
        _run.FailureCategory.Should().BeNull();
    }

    [Theory]
    [InlineData(0, AgentErrorCategory.None)]
    [InlineData(ExitCodes.Timeout, AgentErrorCategory.None)]
    [InlineData(7, AgentErrorCategory.PermanentAuthFailure)]
    public async Task CodeGen_SuccessTimeoutOrPermanentFailure_ReportsNothing(int exitCode, AgentErrorCategory errorCategory)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = exitCode, OutputLines = [], ErrorCategory = errorCategory });

        var (_, reported) = await RunWithFailureListenerAsync();

        reported.Should().BeEmpty();
    }

    [Fact]
    public async Task CodeGen_CancelledAgentCall_ReportsNothing()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new OperationCanceledException());
        SetupFileChanges(3);

        var (result, reported) = await RunWithFailureListenerAsync();

        result.Should().BeFalse();
        reported.Should().BeEmpty();
    }

    [Fact]
    public async Task CodeGen_ExceptionWithNoFileChanges_ReportsNothing()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new IOException("disk full"));

        var (result, reported) = await RunWithFailureListenerAsync();

        result.Should().BeFalse("the phase fails the run itself");
        reported.Should().BeEmpty();
    }

    private void SetupFileChanges(int count) =>
        _mockCallbacks.Setup(c => c.UpdateFileChangeStats(It.IsAny<PipelineRun>()))
            .Callback<PipelineRun>(r => r.FilesChangedCount = count)
            .Returns(Task.CompletedTask);

    private async Task<(bool Result, List<(string, FailureReason)> Reported)> RunWithFailureListenerAsync()
    {
        var reported = new List<(string, FailureReason)>();
        var context = BuildContext() with { ReportAgentFailure = (reason, category) => reported.Add((reason, category)) };

        var result = await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None);

        return (result, reported);
    }

    [Fact]
    public async Task CodeGen_PromptOverride_UsedInsteadOfDefault()
    {
        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => capturedPrompt = req.Prompt)
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Success, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None, promptOverride: "custom prompt");

        capturedPrompt.Should().Be("custom prompt");
    }

    [Fact]
    public async Task CodeGen_SessionIdCaptured_FromProvider()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Success, OutputLines = Array.Empty<string>() });
        _mockAgent.Setup(a => a.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("session-abc");

        await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        _run.CodegenSessionId.Should().Be("session-abc");
    }

    [Fact]
    public async Task CodeGen_EnableNativeImagePartsTrue_ImagePathsPassedToAgent()
    {
        // Arrange: non-null DownloadedImages + EnableNativeImageParts = true → ImagePaths must be forwarded
        var testImage = new DownloadedImage
        {
            LocalPath = "/tmp/img.png",
            LocalFilename = "img.png",
            Reference = new ImageReference
            {
                Url = "https://example.com/img.png",
                AltText = "test",
                SourceType = ImageSourceType.Body,
                SourceIndex = 0
            },
            FileSizeBytes = 1024,
            MimeType = "image/png"
        };

        AgentRequest? capturedRequest = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => capturedRequest = req)
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Success, OutputLines = Array.Empty<string>() });

        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = _config with { EnableNativeImageParts = true },
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } },
            DownloadedImages = new[] { testImage }
        };

        // Act
        await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None);

        // Assert: flag true → images forwarded
        capturedRequest.Should().NotBeNull();
        capturedRequest!.ImagePaths.Should().NotBeNull();
        capturedRequest.ImagePaths.Should().Contain("/tmp/img.png");
    }

    [Fact]
    public async Task CodeGen_EnableNativeImagePartsFalse_ImagePathsIsNull()
    {
        // Arrange: non-null DownloadedImages + EnableNativeImageParts = false → ImagePaths must be null
        var testImage = new DownloadedImage
        {
            LocalPath = "/tmp/img.png",
            LocalFilename = "img.png",
            Reference = new ImageReference
            {
                Url = "https://example.com/img.png",
                AltText = "test",
                SourceType = ImageSourceType.Body,
                SourceIndex = 0
            },
            FileSizeBytes = 1024,
            MimeType = "image/png"
        };

        AgentRequest? capturedRequest = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => capturedRequest = req)
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Success, OutputLines = Array.Empty<string>() });

        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = _config with { EnableNativeImageParts = false },
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } },
            DownloadedImages = new[] { testImage }
        };

        // Act
        await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None);

        // Assert: flag false → ImagePaths suppressed, but context.DownloadedImages untouched
        capturedRequest.Should().NotBeNull();
        capturedRequest!.ImagePaths.Should().BeNull();
        context.DownloadedImages.Should().NotBeNull("context.DownloadedImages must remain populated when EnableNativeImageParts = false");
        context.DownloadedImages!.Should().Contain(testImage);
    }

    [Fact]
    public async Task CodeGeneration_BaselineFailed_PromptContainsTheSection()
    {
        _run.BaselineFailureDetails = ["    ❌ Tests: Tests failed: 1 failed"];
        var context = BuildContext();
        var expectedBase = PromptBuilder.BuildPrompt(
            context.Config.ImplementationPrompt, context.Issue, context.ParsedIssue);
        string? capturedPrompt = null;
        CapturePrompt(p => capturedPrompt = p);

        await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None);

        capturedPrompt.Should().NotBeNull();
        capturedPrompt!.Should().Be(expectedBase + "\n\n" + PromptBuilder.BuildBaselineFailureSection(_run.BaselineFailureDetails));
        capturedPrompt.Should().Contain("## Checks that fail before your change");
        capturedPrompt.Should().Contain("    ❌ Tests: Tests failed: 1 failed");
    }

    [Fact]
    public async Task CodeGeneration_BaselinePassed_PromptUnchanged()
    {
        var context = BuildContext();
        var expected = PromptBuilder.BuildPrompt(
            context.Config.ImplementationPrompt, context.Issue, context.ParsedIssue);
        string? capturedPrompt = null;
        CapturePrompt(p => capturedPrompt = p);

        // Passing baseline with an empty details list (one false operand of Count > 0).
        _run.BaselineHealthPassed = true;
        _run.BaselineFailureDetails = [];
        await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None);

        capturedPrompt.Should().NotBeNull();
        capturedPrompt!.Should().Be(expected);
        capturedPrompt.Should().NotContain("## Checks that fail before your change");

        // Null details (the other false operand of the guard).
        capturedPrompt = null;
        _run.BaselineFailureDetails = null;
        await _executor.ExecuteCodeGenerationAsync(BuildContext(), CancellationToken.None);

        capturedPrompt.Should().NotBeNull();
        capturedPrompt!.Should().Be(expected);
    }

    [Fact]
    public async Task CodeGeneration_Rework_BaselineFailed_SectionAppended()
    {
        _run.BaselineFailureDetails = ["  ❌ Tests: Rework baseline test failure"];
        string? capturedPrompt = null;
        CapturePrompt(p => capturedPrompt = p);

        await _executor.ExecuteCodeGenerationAsync(
            BuildContext(), CancellationToken.None, promptOverride: "custom prompt");

        capturedPrompt.Should().NotBeNull();
        capturedPrompt!.Should().Be("custom prompt\n\n" + PromptBuilder.BuildBaselineFailureSection(_run.BaselineFailureDetails));
        capturedPrompt.Should().Contain("## Checks that fail before your change");
        capturedPrompt.Should().Contain("  ❌ Tests: Rework baseline test failure");
    }

    [Fact]
    public async Task CodeGeneration_PartOfAnEpic_CarriesTheScopeBoundary_AlsoInRework()
    {
        EpicScopeTestData.MakePartOfAnEpic(_run);
        // With a failed baseline, so that the section has to come after that section.
        _run.BaselineFailureDetails = ["  ❌ Tests: Tests failed: 1 failed"];
        var context = BuildContext();
        var implementationPrompt = PromptBuilder.BuildPrompt(
            context.Config.ImplementationPrompt, context.Issue, context.ParsedIssue);
        var afterThePrompt = "\n\n" + PromptBuilder.BuildBaselineFailureSection(_run.BaselineFailureDetails)
            + "\n\n" + EpicScopeText.ForWork(_run);
        var prompts = new List<string?>();
        CapturePrompt(prompts.Add);

        await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None);
        await _executor.ExecuteCodeGenerationAsync(context, CancellationToken.None, promptOverride: "rework prompt");

        prompts.Should().Equal(implementationPrompt + afterThePrompt, "rework prompt" + afterThePrompt);
        prompts.Should().AllSatisfy(p => p.Should().Contain(EpicScopeTestData.Heading).And.EndWith(EpicScopeText.WorkRule));
    }

    private void CapturePrompt(Action<string?> onPrompt)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => onPrompt(req.Prompt))
            .ReturnsAsync(new AgentResult { ExitCode = ExitCodes.Success, OutputLines = Array.Empty<string>() });
    }

    private AgentPhaseContext BuildContext(CancellationTokenSource? orchestratorCts = null)
    {
        return new AgentPhaseContext
        {
            Run = _run,
            Config = _config,
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = orchestratorCts,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } }
        };
    }
}
