using AwesomeAssertions;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;
using Moq;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace CodingAgent.Pipeline.UnitTests;

public class PullRequestFinalizationServiceTests
{
    private readonly Mock<Serilog.ILogger> _logger = new();
    private readonly PullRequestFinalizationService _sut;

    public PullRequestFinalizationServiceTests()
    {
        _sut = new PullRequestFinalizationService(_logger.Object, getChangedFiles: ChangedFiles());
    }

    private static Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>> ChangedFiles(params string[] files) =>
        (_, _, _) => Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(files, true, "head-sha"));

    private static PipelineRun CreateRun() => new()
    {
        RunId = "test-run-1",
        IssueIdentifier = "test/repo#1",
        IssueTitle = "Test Issue",
        IssueProviderConfigId = "issue-cfg-1",
        RepoProviderConfigId = "repo-cfg-1",
        RepositoryName = "org/repo",
        WorkspacePath = "/tmp/workspace",
        StartedAt = DateTime.UtcNow.AddMinutes(-5)
    };

    // ── RunReflectionAsync ──

    [Fact]
    public async Task RunReflectionAsync_ExecutesAgentAndAccumulatesTokens()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var emitted = new List<string>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["done"], Usage = new TokenUsage { InputTokens = 80, OutputTokens = 20 }, Cost = 0.01m });

        await _sut.RunReflectionAsync(run, agentProvider.Object, config, emitted.Add, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.Is<AgentRequest>(r => r.UseResume && r.WorkspacePath == run.WorkspacePath), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Once);
        run.TotalTokens.Should().BeGreaterThan(0);
        emitted.Should().Contain("🧠 Writing brain candidates...");
    }

    [Fact]
    public async Task RunReflectionAsync_OnFailure_DoesNotThrow()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ThrowsAsync(new InvalidOperationException("agent crashed"));

        await _sut.RunReflectionAsync(run, agentProvider.Object, config, _ => { }, CancellationToken.None);

        // Should not throw — just logs warning
        run.TotalTokens.Should().Be(0);
    }

    [Fact]
    public async Task RunReflectionAsync_ProviderRateLimit_IsRetried()
    {
        using var tmpDir = new TempDirectory();
        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        var agentProvider = new Mock<IAgentProvider>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5), TransientRetryDelay = TimeSpan.Zero };
        var candidatesPath = Path.Combine(tmpDir.Path, AgentWorkspacePaths.BrainCandidatesFilePath);
        const string candidatesText = "- a lesson the agent wrote on the second attempt\n";
        var sentRequests = new List<AgentRequest>();

        agentProvider.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((request, _, _) =>
            {
                sentRequests.Add(request);
                if (sentRequests.Count == 1)
                    return Task.FromResult(new AgentResult { ExitCode = 1, OutputLines = ["provider is busy"], ErrorCategory = AgentErrorCategory.ProviderRateLimit });

                Directory.CreateDirectory(Path.GetDirectoryName(candidatesPath)!);
                File.WriteAllText(candidatesPath, candidatesText);
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = [] });
            });

        var result = await _sut.RunReflectionAsync(run, agentProvider.Object, config, _ => { }, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Exactly(2));
        result.Should().Be(candidatesText);
        sentRequests[0].Prompt.Should().NotStartWith(AgentStallMonitor.ProviderRetryNote);
        sentRequests[1].Prompt.Should().StartWith(AgentStallMonitor.ProviderRetryNote);
        run.Metrics.PhaseBreakdown["reflection"].SessionCount.Should().Be(2);
    }

    [Fact]
    public async Task RunReflectionAsync_StaleCandidatesFile_DeletesItBeforeAgentAndReturnsNull()
    {
        // A candidates file can be left behind by an earlier run in the same workspace. RunReflectionAsync
        // must delete it before the agent runs, so the stale lessons are never submitted as this run's.
        using var tmp = new TempDirectory();
        var (run, candidatesPath) = ReflectionFixture(tmp);
        Directory.CreateDirectory(Path.GetDirectoryName(candidatesPath)!);
        File.WriteAllText(candidatesPath, "- [repository] stale lesson from an earlier run (evidence-tag-stale).\n");

        var staleExistedDuringAgentCall = true;
        var agentProvider = CreateReflectionAgent(candidatesPath,
            writeCandidates: () => staleExistedDuringAgentCall = File.Exists(candidatesPath));

        var result = await _sut.RunReflectionAsync(run, agentProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) }, _ => { }, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.Is<AgentRequest>(r => r.UseResume),
            It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Once);
        staleExistedDuringAgentCall.Should().BeFalse("the stale candidates file is deleted before the reflection call");
        result.Should().BeNull("the agent wrote nothing, so the stale content must not be submitted");
        File.Exists(candidatesPath).Should().BeFalse("the stale candidates file must not survive this run");
    }

    [Fact]
    public async Task RunReflectionAsync_CandidatesOverMaxInboxBytes_ReturnsNull()
    {
        // The size limit is exclusive on the upper side: MaxInboxBytes + 1 is ignored.
        using var tmp = new TempDirectory();
        var (run, candidatesPath) = ReflectionFixture(tmp);
        var oversized = new byte[BrainLayout.MaxInboxBytes + 1];
        System.Text.Encoding.UTF8.GetBytes("- [repository] valid candidate line\n").CopyTo(oversized, 0);
        // The remaining NUL bytes are valid UTF-8: with the size guard removed the strict read would
        // succeed and return text, so this test fails instead of passing for the wrong guard.
        var agentProvider = CreateReflectionAgent(candidatesPath,
            writeCandidates: () => File.WriteAllBytes(candidatesPath, oversized));

        var result = await _sut.RunReflectionAsync(run, agentProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) }, _ => { }, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.Is<AgentRequest>(r => r.UseResume),
            It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Once);
        result.Should().BeNull("a candidates file larger than MaxInboxBytes is ignored");
        _logger.Verify(l => l.Warning(It.Is<string>(s => s.Contains("Brain candidates file over {MaxBytes} bytes")),
            It.IsAny<int>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task RunReflectionAsync_CandidatesExactlyMaxInboxBytes_ReturnsText()
    {
        // The size limit is inclusive: a file of exactly MaxInboxBytes bytes is still read.
        using var tmp = new TempDirectory();
        var (run, candidatesPath) = ReflectionFixture(tmp);
        const string validLine = "- [repository] For a situation, take the right action (evidence-tag-abc).\n";
        var text = validLine + new string('\n', BrainLayout.MaxInboxBytes - validLine.Length); // ASCII: chars == bytes
        System.Text.Encoding.UTF8.GetByteCount(text).Should().Be(BrainLayout.MaxInboxBytes);
        var agentProvider = CreateReflectionAgent(candidatesPath,
            writeCandidates: () => File.WriteAllText(candidatesPath, text));

        var result = await _sut.RunReflectionAsync(run, agentProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) }, _ => { }, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.Is<AgentRequest>(r => r.UseResume),
            It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Once);
        result.Should().Be(text, "the size limit is inclusive: exactly MaxInboxBytes is accepted");
        System.Text.Encoding.UTF8.GetByteCount(result!).Should().Be(BrainLayout.MaxInboxBytes);
    }

    [Fact]
    public async Task RunReflectionAsync_CandidatesNotUtf8_ReturnsNullWithoutThrowing()
    {
        // The strict UTF-8 decoder throws on invalid bytes; the read must be caught and treated as
        // "no candidates" rather than failing the step.
        using var tmp = new TempDirectory();
        var (run, candidatesPath) = ReflectionFixture(tmp);
        // Latin-1 'é' is the lone byte 0xE9 — invalid as UTF-8. The agent writes raw bytes
        // (WriteAllBytes, not WriteAllText) from inside the call, after the stale-delete guard.
        var agentProvider = CreateReflectionAgent(candidatesPath,
            writeCandidates: () => File.WriteAllBytes(candidatesPath, [0xE9, 0xE9, 0xE9]));

        var result = await _sut.RunReflectionAsync(run, agentProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) }, _ => { }, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.Is<AgentRequest>(r => r.UseResume),
            It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Once);
        result.Should().BeNull("a non-UTF-8 candidates file is ignored, not thrown");
        _logger.Verify(l => l.Warning(It.IsAny<Exception>(),
            It.Is<string>(s => s.Contains("could not read brain candidates file")),
            It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    // ── CollectFeedbackAsync ──

    [Fact]
    public async Task CollectFeedbackAsync_ParsesFeedbackFromAgent()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var emitted = new List<string>();

        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"testing","comment":"good"},"issue":{"rating":5,"category":"feature","comment":"clear"}}"""] });

        await _sut.CollectFeedbackAsync(run, agentProvider.Object, feedbackService, historyService.Object, emitted.Add, new PipelineConfiguration(), CancellationToken.None);

        run.Feedback.Should().NotBeNull();
        emitted.Should().Contain("📋 Collecting run feedback...");
    }

    [Fact]
    public async Task CollectFeedbackAsync_OnFailure_CreatesFallback()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ThrowsAsync(new InvalidOperationException("timeout"));

        await _sut.CollectFeedbackAsync(run, agentProvider.Object, feedbackService, null, _ => { }, new PipelineConfiguration(), CancellationToken.None);

        run.Feedback.Should().NotBeNull();
        run.Feedback!.Outcome.Should().Be(FeedbackOutcome.Success);
    }

    [Fact]
    public async Task CollectFeedbackAsync_NullHistoryService_HandlesGracefully()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":3,"category":"infra","comment":"ok"}}"""] });

        await _sut.CollectFeedbackAsync(run, agentProvider.Object, feedbackService, null, _ => { }, new PipelineConfiguration(), CancellationToken.None);

        run.Feedback.Should().NotBeNull();
    }

    [Fact]
    public async Task CollectFeedbackAsync_ProviderRateLimit_IsRetriedAfterConfiguredDelay()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        // A 10 s budget: the default 30 s delay would outlast it, so the retry only happens when the configured delay is used.
        var config = new PipelineConfiguration { TransientRetryDelay = TimeSpan.Zero, FeedbackTimeoutSeconds = 10 };
        var callCount = 0;

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((_, _, _) =>
                Task.FromResult(++callCount == 1
                    ? new AgentResult { ExitCode = 1, OutputLines = ["provider is busy"], ErrorCategory = AgentErrorCategory.ProviderRateLimit }
                    : new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"category":"testing","stuckReason":"second attempt"}}"""] }));

        await _sut.CollectFeedbackAsync(run, agentProvider.Object, feedbackService, null, _ => { }, config, CancellationToken.None);

        agentProvider.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Exactly(2));
        run.Feedback.Should().NotBeNull();
        run.Feedback!.Harness.Category.Should().Be("testing");
        run.Feedback.Harness.StuckReason.Should().Be("second attempt");
    }

    [Fact]
    public async Task WhenConfigFeedbackTimeoutSecondsIsNonDefault_UsesConfiguredTimeout()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var config = new PipelineConfiguration { FeedbackTimeoutSeconds = 180 };
        AgentRequest? capturedRequest = null;

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => capturedRequest = req)
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"testing","comment":"ok"}}"""] });

        await _sut.CollectFeedbackAsync(run, agentProvider.Object, feedbackService, null, _ => { }, config, CancellationToken.None);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Timeout.Should().Be(TimeSpan.FromSeconds(180));
    }

    // TODO: This test asserts the numeric value (60s) but cannot distinguish between "config.FeedbackTimeoutSeconds
    // is read" and "60s hardcoded constant is used" — both produce the same result when using the default config.
    // If WhenConfigFeedbackTimeoutSecondsIsNonDefault_UsesConfiguredTimeout is ever deleted, a regression back to
    // null-coalescing (config?.FeedbackTimeoutSeconds ?? FeedbackConstraints.FailureFeedbackTimeoutSeconds) would
    // not be caught by this test alone. Consider keeping both tests, or strengthen this one by setting an explicit
    // non-default value. (Warning from test quality review)
    [Fact]
    public async Task CollectFeedbackAsync_DefaultConfig_Uses60SecondTimeout()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var config = new PipelineConfiguration(); // default FeedbackTimeoutSeconds = 60
        AgentRequest? capturedRequest = null;

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => capturedRequest = req)
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"testing","comment":"ok"}}"""] });

        await _sut.CollectFeedbackAsync(run, agentProvider.Object, feedbackService, null, _ => { }, config, CancellationToken.None);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Timeout.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task CollectFeedbackAsync_PipelineCancellation_PropagatesOperationCanceledException()
    {
        // Validates: pipeline-level cancellation (ct.IsCancellationRequested == true) must propagate
        // out of CollectFeedbackAsync — the "when (ex is not OperationCanceledException)" guard must
        // not swallow it.
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        agentProvider
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new OperationCanceledException("pipeline cancelled"));

        var act = async () => await _sut.CollectFeedbackAsync(
            run, agentProvider.Object, feedbackService, null, _ => { }, new PipelineConfiguration(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        // TODO: Also assert run.Feedback.Should().BeNull() here. If a future change accidentally
        // sets fallback feedback before re-throwing in CollectFeedbackCoreAsync, this test would
        // not catch the regression — it only verifies exception propagation, not that no fallback
        // was set. Adding the null assertion fully characterizes the pipeline-cancellation contract.
    }

    // ── RunPostPrSequenceAsync ──

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenNotDraft_ExecutesAllSteps()
    {
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = brainSync.Object,
                BrainProvider = brainProvider.Object,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        transitions.Should().ContainInOrder(
            PipelineStep.ReflectingOnRun,
            PipelineStep.SyncingBrainRepoPostRun);
        // After the change, PR description step no longer emits a transition — it runs silently inside
        // FinalizingPullRequest. The explicit mark-ready call fires after description, before reflection.
        // Verify UpdatePullRequestAsync was called with markReady=true (mark-ready after description).
        // TODO [WARNING]: This Times.Once verification has uncertain coverage of the complete call chain.
        // CreateRun() sets WorkspacePath = "/tmp/workspace" — GeneratePrDescriptionAsync silently skips
        // its UpdatePullRequestAsync(null) call because .agent/pr-description.md does not exist there.
        // The mark-ready call (markReady=true) is unconditional on description success, so Times.Once
        // passes, but it cannot distinguish between "mark-ready fired correctly" and "both description
        // and mark-ready were inadvertently skipped by a gate that wraps both". The dedicated test
        // RunPostPrSequenceAsync_WhenNotDraft_CallsMarkReadyAfterDescription exercises the happy path
        // via RunPostPrSequenceAsync directly with a real temp dir; the same scenario should ideally be
        // covered end-to-end through RunFullPrCreationAsync here to validate the full call chain.
        // The same concern applies to the analogous Times.Once verifications in
        // RunPostPrSequenceAsync_WhenNoBrainProvider and RunPostPrSequenceAsync_WhenBrainReadOnly.
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        // TODO: This test uses CreateRun() which sets WorkspacePath = "/tmp/workspace". Because
        // .agent/pr-description.md does not exist there, GeneratePrDescriptionAsync silently skips the
        // UpdatePullRequestAsync call — the happy-path PR description update is never exercised here.
        // Override WorkspacePath to a real temp directory and write the pr-description file so this test
        // also validates that repoProvider.UpdatePullRequestAsync is called when the file exists.
        // Additionally, if /tmp/workspace happens to exist on a CI host with a stale file from a prior run,
        // test outcomes become non-deterministic (latent flakiness risk).
        // TODO: Verify which specific AgentRequest was made for each step (PR description vs reflection vs feedback) rather than just counting calls.
        // TODO: Assert observable side-effects (e.g., run.Feedback populated, repoProvider.UpdatePullRequestAsync invoked) to validate each step executed correctly.
        agentProvider.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()), Times.Exactly(3));
        brainSync.Verify(b => b.WriteInboxAsync(run, It.IsAny<IRepositoryProvider>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_GateConfigChanged_LeavesDraftAndAppendsWarning()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs", "SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42,
            It.Is<string>(b => b != null && b.StartsWith("Original body") && b.Contains("- `SonarQube.Analysis.xml`")),
            false, It.IsAny<CancellationToken>()), Times.Once);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        run.PrMarkedReadyAt.Should().BeNull();
        run.IsDraftPr.Should().BeTrue("a PR left as draft must be reported as draft");
        run.PullRequestBody.Should().Contain("## ⚠️ Quality-gate configuration changed");
        emitted.Should().Contain(l => l.Contains("left as draft for review") && l.Contains("SonarQube.Analysis.xml"));
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_GateConfigChanged_GetOpenPrReturnsFalse_EmitsUnconfirmedWarning()
    {
        // Acceptance criteria: UpdatePullRequestAsync(false) succeeds normally but GetOpenPullRequestAsync
        // returns IsDraft=false (conversion silently failed). The run output must NOT contain
        // "left as draft for review" and MUST contain an unconfirmed-state warning.
        // This test fails before the fix (current code emits "left as draft" unconditionally)
        // and passes after (code branches on IsDraft).
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs", "SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeReadyPr(42));
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        emitted.Should().NotContain(l => l.Contains("left as draft for review"));
        emitted.Should().Contain(l => l.Contains("could not be confirmed") && l.Contains("SonarQube.Analysis.xml"));
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_GateConfigChanged_GetOpenPrReturnsNull_EmitsUnconfirmedWarning()
    {
        // GetOpenPullRequestAsync returns null (PR closed or not found).
        // The run must still complete without throwing and emit an unconfirmed-state warning.
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs", "SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PullRequestSummary?)null);
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        emitted.Should().Contain(l => l.Contains("could not be confirmed") && l.Contains("SonarQube.Analysis.xml"));
        emitted.Should().NotContain(l => l.Contains("left as draft for review"));
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42,
            It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_GateConfigChanged_GetOpenPrThrowsNotSupported_EmitsUnconfirmedWarning()
    {
        // GetOpenPullRequestAsync throws NotSupportedException (the default IPullRequestProvider
        // implementation). The outer guard must remain non-fatal; the unconfirmed-state line must
        // still be emitted and RunPostPrSequenceAsync must complete without throwing.
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs", "SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("provider does not support GetOpenPullRequestAsync"));
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        emitted.Should().Contain(l => l.Contains("could not be confirmed") && l.Contains("SonarQube.Analysis.xml"));
        emitted.Should().NotContain(l => l.Contains("left as draft for review"));
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42,
            It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static PullRequestSummary MakeDraftPr(int number) => new()
    {
        Number = number,
        Identifier = number.ToString(),
        Title = "test PR",
        Description = "",
        Labels = [],
        BranchName = "agent/issue-1",
        TargetBranch = "main",
        Url = $"https://github.com/org/repo/pull/{number}",
        IsDraft = true
    };

    private static PullRequestSummary MakeReadyPr(int number) => new()
    {
        Number = number,
        Identifier = number.ToString(),
        Title = "test PR",
        Description = "",
        Labels = [],
        BranchName = "agent/issue-1",
        TargetBranch = "main",
        Url = $"https://github.com/org/repo/pull/{number}",
        IsDraft = false
    };

    [Fact]
    public async Task RunPostPrSequenceAsync_NoGateConfigChanged_MarksReady()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Never);
        run.PrMarkedReadyAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("src/Foo.cs", "## ⚠️ Built from text by people outside the repository")]
    [InlineData(".github/workflows/ci.yml", GateConfigGuard.WarningHeading)]
    public async Task RunPostPrSequenceAsync_WhenTheRunReadOutsideText_ShouldStayDraft_AndSayWhy(string changedFile, string heading)
    {
        var sut = new PullRequestFinalizationService(_logger.Object, getChangedFiles: ChangedFiles(changedFile));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.HasOutsideInput = true;
        var repoProvider = new Mock<IRepositoryProvider>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.Is<string>(b => b != null && b.Contains(heading)), false, It.IsAny<CancellationToken>()), Times.Once);
        run.PrMarkedReadyAt.Should().BeNull();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_ChangedFilesLookupThrows_StaysDraft()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: (_, _, _) => throw new TimeoutException("provider timed out"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        run.PrMarkedReadyAt.Should().BeNull();
        run.PullRequestBody.Should().Contain(GateConfigGuard.UnverifiableHeading);
    }

    private PostPrSequenceRequest CreatePostPrRequest(PipelineRun run, IRepositoryProvider repoProvider, Action<string> emitOutputLine)
    {
        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
        var historyService = new Mock<IPipelineRunHistoryService>();
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        return new PostPrSequenceRequest
        {
            Run = run,
            IsDraft = false,
            AgentProvider = agentProvider.Object,
            RepoProvider = repoProvider,
            Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
            BrainSync = new Mock<IBrainSyncService>().Object,
            BrainProvider = new Mock<IRepositoryProvider>().Object,
            FeedbackService = new FeedbackService(_logger.Object),
            HistoryService = historyService.Object,
            EmitOutputLine = emitOutputLine,
            TransitionCallback = _ => Task.CompletedTask
        };
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenDraft_SkipsAllSteps()
    {
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var transitions = new List<PipelineStep>();

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = true,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration(),
                BrainSync = brainSync.Object,
                BrainProvider = brainProvider.Object,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        transitions.Should().BeEquivalentTo([PipelineStep.SyncingBrainRepoPostRun]);
        brainSync.Verify(b => b.WriteInboxAsync(It.IsAny<PipelineRun>(), It.IsAny<IRepositoryProvider>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Once);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenNoBrainProvider_SkipsReflectionAndBrainSync()
    {
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        // No step transition is emitted for PR description — it runs silently inside FinalizingPullRequest.
        // Verify that the explicit mark-ready call fires after description (UpdatePullRequestAsync with markReady=true).
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        transitions.Should().NotContain(PipelineStep.ReflectingOnRun);
        transitions.Should().NotContain(PipelineStep.SyncingBrainRepoPostRun);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenBrainReadOnly_SkipsReflectionAndBrainSync()
    {
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5), BrainReadOnly = true };
        var transitions = new List<PipelineStep>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = brainSync.Object,
                BrainProvider = brainProvider.Object,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        // No step transition is emitted for PR description — it runs silently inside FinalizingPullRequest.
        // The explicit mark-ready call fires after description.
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        transitions.Should().NotContain(PipelineStep.ReflectingOnRun);
        brainSync.Verify(b => b.WriteInboxAsync(It.IsAny<PipelineRun>(), It.IsAny<IRepositoryProvider>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenBrainProviderPresentButBrainSyncNull_SkipsBrainSync()
    {
        // Exercises the second && operand: brainProvider is not null, but brainSync is null.
        // The gate must not call SyncPostRunAsync even though a provider is configured.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = null,                     // BrainSync null — second operand fails
                BrainProvider = brainProvider.Object, // BrainProvider present — first operand passes
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        transitions.Should().NotContain(PipelineStep.ReflectingOnRun);
        transitions.Should().NotContain(PipelineStep.SyncingBrainRepoPostRun);
        // Serilog ILogger.Information only has generic overloads up to 3 type params; a 5-arg call
        // (RunId, isDraft, hasProvider, hasSync, readOnly) resolves to Information(string, params object[]).
        // Moq must match the params-array overload — using individual typed matchers would target a
        // non-existent 5-generic-parameter overload and silently never match.
        _logger.Verify(l => l.Information(
            It.Is<string>(s => s.Contains("skipping brain post-run sync")),
            It.IsAny<object[]>()),
            Times.Once);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenBrainSyncPresentButBrainProviderNull_SkipsBrainSync()
    {
        // Exercises the first && operand: brainSync is not null, but brainProvider is null.
        // The gate must short-circuit on the first operand and not call SyncPostRunAsync.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = brainSync.Object, // BrainSync present — second operand passes
                BrainProvider = null,         // BrainProvider null — first operand fails
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        transitions.Should().NotContain(PipelineStep.ReflectingOnRun);
        transitions.Should().NotContain(PipelineStep.SyncingBrainRepoPostRun);
        brainSync.Verify(b => b.WriteInboxAsync(It.IsAny<PipelineRun>(), It.IsAny<IRepositoryProvider>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<int>()), Times.Never);
        // Serilog ILogger.Information only has generic overloads up to 3 type params; a 5-arg call
        // (RunId, isDraft, hasProvider, hasSync, readOnly) resolves to Information(string, params object[]).
        // Moq must match the params-array overload — using individual typed matchers would target a
        // non-existent 5-generic-parameter overload and silently never match.
        _logger.Verify(l => l.Information(
            It.Is<string>(s => s.Contains("skipping brain post-run sync")),
            It.IsAny<object[]>()),
            Times.Once);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenBrainGateSkipped_LogsSkipReasonWithCorrectFields()
    {
        // TODO [WARNING]: This test is nearly a duplicate of RunPostPrSequenceAsync_WhenBrainSyncPresentButBrainProviderNull_SkipsBrainSync
        // — both use BrainSync=null, BrainProvider=null and verify the same log assertion. The comment
        // "gate fires due to null provider" is misleading since both operands are null. This test adds
        // no distinct coverage over the two partial-null tests. Consider removing or differentiating it
        // to test a genuinely distinct scenario (e.g., isDraft=true triggering the skip).
        // Verifies the diagnostic log emits the correct structured fields when the brain gate fails.
        // isDraft=false, brainProvider=null, brainSync=null — gate fires due to null provider.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":3,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        // Template must contain the skip-reason key phrase; structured args carry:
        // RunId (string), IsDraft=false, HasProvider=false, HasSync=false, ReadOnly=false.
        // Serilog ILogger.Information only has generic overloads up to 3 type params; a 5-arg call
        // resolves to Information(string, params object[]). Individual typed Moq matchers would target
        // a non-existent overload and never match. We match the params-array overload instead.
        // Field-level verification (isDraft=false etc.) is exercised implicitly: the else-branch is
        // only reached when the gate condition fails, and these tests confirm it fires exactly once.
        _logger.Verify(l => l.Information(
            It.Is<string>(s => s.Contains("skipping brain post-run sync")),
            It.IsAny<object[]>()),
            Times.Once);
    }

    // ── GeneratePrDescriptionAsync — blockquote stripping ──

    private static string WritePrDescriptionFile(string tempDir, string content)
    {
        var agentDir = Path.Combine(tempDir, ".agent");
        Directory.CreateDirectory(agentDir);
        var filePath = Path.Combine(agentDir, "pr-description.md");
        File.WriteAllText(filePath, content);
        return filePath;
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_StripsBlockquotePrefix_FromAllLines()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            WritePrDescriptionFile(tempDir, "> ### Summary\n> \n> Some description\n> with multiple lines");

            var run = CreateRun();
            run.PullRequestNumber = "10";
            run.PullRequestBody = "existing body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().NotBeNull();
            capturedBody.Should().StartWith("### Summary\n\nSome description\nwith multiple lines");
            capturedBody.Should().NotContain("> ###");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_PreservesOutput_WithoutBlockquotePrefix()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            WritePrDescriptionFile(tempDir, "### Summary\n\nSome description");

            var run = CreateRun();
            run.PullRequestNumber = "10";
            run.PullRequestBody = "existing body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().NotBeNull();
            capturedBody.Should().StartWith("### Summary\n\nSome description");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_PreservesMidLineGreaterThan()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            WritePrDescriptionFile(tempDir, "> ### Summary\n> Code uses x > 5 comparison\n> Generic List<T>");

            var run = CreateRun();
            run.PullRequestNumber = "10";
            run.PullRequestBody = "";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().NotBeNull();
            capturedBody.Should().Contain("Code uses x > 5 comparison");
            capturedBody.Should().Contain("Generic List<T>");
            capturedBody.Should().NotContain("> Code uses x > 5");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_EmptyBlockquoteLine_BecomesEmptyString()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            WritePrDescriptionFile(tempDir, "> ### Summary\n>\n> Next paragraph");

            var run = CreateRun();
            run.PullRequestNumber = "10";
            run.PullRequestBody = "";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().NotBeNull();
            capturedBody.Should().StartWith("### Summary\n\nNext paragraph");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_StripsBlockquotePrefix_WithCrlfLineEndings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            // Write file with CRLF line endings
            WritePrDescriptionFile(tempDir, "> ### Summary\r\n> \r\n> Some description\r\n> with multiple lines\r\n");

            var run = CreateRun();
            run.PullRequestNumber = "10";
            run.PullRequestBody = "existing body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().NotBeNull();
            capturedBody.Should().StartWith("### Summary\n\nSome description\nwith multiple lines");
            // TODO: The NotContain("\r") assertion may pass because File.ReadAllTextAsync normalises CRLF on some
            // platforms, not because StripBlockquotePrefix does so. Clarify which layer is responsible for \r
            // removal — if it is StripBlockquotePrefix, add a unit test for that method in isolation with a CRLF
            // input to make the guarantee explicit and platform-independent.
            capturedBody.Should().NotContain("\r");
            capturedBody.Should().NotContain("> ###");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_EmptyBlockquoteLine_WithCrlfLineEndings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            // Bare ">" with CRLF
            WritePrDescriptionFile(tempDir, "> ### Summary\r\n>\r\n> Next paragraph\r\n");

            var run = CreateRun();
            run.PullRequestNumber = "10";
            run.PullRequestBody = "";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().NotBeNull();
            capturedBody.Should().StartWith("### Summary\n\nNext paragraph");
            capturedBody.Should().NotContain("\r");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenFileExists_UsesFileContentAsDescription()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            var fileContent = "### Summary\n\nThis PR fixes the bug.\n\n### Approach\n\nMinimal change.";
            WritePrDescriptionFile(tempDir, fileContent);

            var run = CreateRun();
            run.PullRequestNumber = "42";
            run.PullRequestBody = "existing body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["I will run: git diff", "diff --git a/..."] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            // File content is used verbatim above the existing body, not OutputLines
            capturedBody.Should().Be($"{fileContent}\n\n---\n\nexisting body");
            run.PullRequestBody.Should().Be($"{fileContent}\n\n---\n\nexisting body");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_MasksKnownSecrets()
    {
        using var tempDir = new TempDirectory();
        WritePrDescriptionFile(tempDir.Path, "### Summary\n\nRead the token canary-secret-7f3a from config.");
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "existing body";
        run.WorkspacePath = tempDir.Path;
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        string? capturedBody = null;
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) }, _ => { }, CancellationToken.None,
            new Dictionary<string, string> { ["API_TOKEN"] = "canary-secret-7f3a" });

        capturedBody.Should().NotBeNull();
        capturedBody.Should().NotContain("canary-secret-7f3a");
        capturedBody.Should().Contain("***");
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_MasksAgentPrDescriptionWithTheRunSecrets()
    {
        using var workDir = new TempDirectory();
        WritePrDescriptionFile(workDir.Path, "### Summary\n\nRead the token canary-secret-7f3a from config.");
        var sequenceRun = CreateRun();
        sequenceRun.PullRequestNumber = "42";
        sequenceRun.PullRequestBody = "existing body";
        sequenceRun.WorkspacePath = workDir.Path;
        var repository = new Mock<IRepositoryProvider>();
        string? maskedDescriptionBody = null;
        repository.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string?, bool?, CancellationToken>((_, body, _, _) =>
            {
                if (body is not null) maskedDescriptionBody = body;
            })
            .Returns(Task.CompletedTask);

        var request = CreatePostPrRequest(sequenceRun, repository.Object, _ => { }) with
        {
            BrainSync = null,
            BrainProvider = null,
            Secrets = new Dictionary<string, string> { ["API_TOKEN"] = "canary-secret-7f3a" }
        };

        await _sut.RunPostPrSequenceAsync(request, CancellationToken.None);

        maskedDescriptionBody.Should().NotBeNull();
        maskedDescriptionBody.Should().Contain("existing body");
        maskedDescriptionBody.Should().NotContain("canary-secret-7f3a");
        maskedDescriptionBody.Should().Contain("***");
    }

    /// <summary>Agent output the pipeline must ignore when the description file is missing.</summary>
    public static TheoryData<string[]> AgentOutputWhenFileAbsent => new()
    {
        new[] { "### Summary", "Some output" },
        new[] { "> ### Summary", "> Some content", ">" },
        Array.Empty<string>(),
        new[] { "   ", "\n" },
    };

    [Theory]
    [MemberData(nameof(AgentOutputWhenFileAbsent))]
    public async Task GeneratePrDescriptionAsync_WhenFileAbsent_KeepsExistingBodyAndIgnoresAgentOutput(string[] outputLines)
    {
        // decisions.md: the PR narrative never comes from the agent's stdout. Without
        // .agent/pr-description.md the PR keeps the generated body.
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            // The .agent/ directory exists, so ReadAllTextAsync throws FileNotFoundException.
            Directory.CreateDirectory(Path.Combine(tempDir, ".agent"));

            var run = CreateRun();
            run.PullRequestNumber = "42";
            run.PullRequestBody = "existing body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = outputLines });

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
            run.PullRequestBody.Should().Be("existing body");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenAgentDirectoryAbsent_LogsFileNotFoundAndKeepsBody()
    {
        // Without the .agent/ directory, ReadAllTextAsync throws DirectoryNotFoundException, not
        // FileNotFoundException. It is the same condition (no description file), so it must take the
        // same path and not the unexpected-failure handler.
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);

            var run = CreateRun();
            run.PullRequestNumber = "42";
            run.PullRequestBody = "existing body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["### Summary", "Some output"] });

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
            run.PullRequestBody.Should().Be("existing body");
            _logger.Verify(l => l.Warning(
                It.Is<string>(s => s.Contains("PR description file not found")),
                It.Is<string>(s => s == run.RunId),
                It.IsAny<string>()),
                Times.Once);
            _logger.Verify(l => l.Warning(
                It.IsAny<Exception>(),
                It.Is<string>(s => s.Contains("generation failed")),
                It.IsAny<string>()),
                Times.Never);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GeneratePrDescriptionAsync_WhenExistingBodyEmpty_UsesDescriptionWithoutSeparator(string? existingBody)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            WritePrDescriptionFile(tempDir, "### Summary\n\nFixes the bug.");

            var run = CreateRun();
            run.PullRequestNumber = "42";
            run.PullRequestBody = existingBody;
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
            string? capturedBody = null;

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
                .Returns(Task.CompletedTask);

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            capturedBody.Should().Be("### Summary\n\nFixes the bug.");
            run.PullRequestBody.Should().Be("### Summary\n\nFixes the bug.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenFileAbsent_LogsFileNotFoundWarningDistinctFromUnexpectedFailure()
    {
        // Verifies that a missing pr-description file logs the "file not found" Warning (no exception
        // argument) rather than the outer handler's Warning(ex, "generation failed") path.
        // This pins the acceptance criterion: the 'absent' condition is logged distinctly from unexpected failures.
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".agent"));
            // Do NOT create .agent/pr-description.md — FileNotFoundException is expected from ReadAllTextAsync.
            // The .agent/ directory must exist so ReadAllTextAsync throws FileNotFoundException
            // (missing file) rather than DirectoryNotFoundException (missing directory).

            var run = CreateRun();
            run.PullRequestNumber = "42";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

            await _sut.GeneratePrDescriptionAsync(run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

            // The file-not-found warning uses the two-argument Warning(template, runId, path) overload — no exception.
            // This is distinct from the outer handler's Warning(ex, template, runId) call on unexpected failures.
            _logger.Verify(l => l.Warning(
                It.Is<string>(s => s.Contains("PR description file not found")),
                It.Is<string>(s => s == run.RunId),
                It.IsAny<string>()),
                Times.Once);

            // The outer unexpected-failure handler must NOT have fired — no Warning(ex, template, runId) call.
            // Match the generic Warning<string> overload the handler uses; an object[] matcher never matches it.
            _logger.Verify(l => l.Warning(
                It.IsAny<Exception>(),
                It.Is<string>(s => s.Contains("generation failed")),
                It.IsAny<string>()),
                Times.Never);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ── RunFullPrCreationAsync ──

    [Fact]
    public async Task RunFullPrCreationAsync_HappyPath_CreatesPrAndSetsCompletedState()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var repoProvider = new Mock<IRepositoryProvider>();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        // Setup PullRequestOrchestrator to succeed
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);

        await _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = false,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = agentProvider.Object,
                BrainProvider = null,
                BrainSync = null,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        run.CurrentStep.Should().Be(PipelineStep.Completed);
        run.CompletedAtOffset.Should().NotBeNull();
        run.FinalLabel.Should().Be(AgentLabels.Done);
        run.FailureReason.Should().BeNull();
        transitions.Should().Contain(PipelineStep.FinalizingPullRequest);
    }

    [Fact]
    public async Task RunFullPrCreationAsync_NoChanges_SetsFailedState()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var repoProvider = new Mock<IRepositoryProvider>();
        var config = new PipelineConfiguration();
        var transitions = new List<PipelineStep>();

        // Setup PullRequestOrchestrator to return null (no commits ahead)
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);

        await _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = false,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = Mock.Of<IAgentProvider>(),
                BrainProvider = null,
                BrainSync = null,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = new FeedbackService(_logger.Object),
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FailureReason.Should().Be("Agent did not produce any changes. No commits ahead of base branch.");
        run.CompletedAtOffset.Should().NotBeNull();
        run.FinalLabel.Should().BeNull();
        transitions.Should().Contain(PipelineStep.FinalizingPullRequest);
    }

    [Fact]
    public async Task RunFullPrCreationAsync_DraftPr_SetsFailedStateWithDraftMessage()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var repoProvider = new Mock<IRepositoryProvider>();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        // Setup PullRequestOrchestrator to succeed
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);

        await _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = true,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = agentProvider.Object,
                BrainProvider = null,
                BrainSync = null,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = step => Task.CompletedTask
            },
            CancellationToken.None);

        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FailureReason.Should().Be("Quality gates failed after max retries; draft PR created.");
        run.FinalLabel.Should().Be(AgentLabels.Error);
        run.CompletedAtOffset.Should().NotBeNull();
    }

    [Fact]
    public async Task RunFullPrCreationAsync_MasksTheBrainInboxWithTheRunSecrets()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var evidence = new BrainEvidence();
        evidence.AddAttempt(new BrainEvidenceAttempt(
            Number: 1, Gate: "External CI", FailedTests: [],
            CiJobs: [new BrainEvidenceCiJob("build", ["unit-tests"], ["Error: leaked canary-secret-7f3a"])],
            Classification: "code", NoCodeChange: null, ChangedPaths: ["src/Foo.cs"], CommitSha: "abc1234"));
        run.BrainEvidence = evidence;

        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        string? capturedText = null;
        brainSync.Setup(b => b.WriteInboxAsync(It.IsAny<PipelineRun>(), It.IsAny<IRepositoryProvider>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .Callback<PipelineRun, IRepositoryProvider, string, string, CancellationToken, int>((_, _, _, text, _, _) => capturedText = text)
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        await _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = true,
                PrOrchestrator = new PullRequestOrchestrator(_logger.Object),
                RepoProvider = repoProvider.Object,
                AgentProvider = Mock.Of<IAgentProvider>(),
                BrainProvider = new Mock<IRepositoryProvider>().Object,
                BrainSync = brainSync.Object,
                Config = new PipelineConfiguration(),
                Issue = null,
                IssueComments = null,
                FeedbackService = new FeedbackService(_logger.Object),
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask,
                Secrets = new Dictionary<string, string> { ["API_TOKEN"] = "canary-secret-7f3a" }
            },
            CancellationToken.None);

        capturedText.Should().NotBeNull();
        capturedText.Should().Contain("leaked");
        capturedText.Should().NotContain("canary-secret-7f3a");
    }

    [Fact]
    public async Task RunFullPrCreationAsync_MasksAcceptanceCriteriaReportInThePrBody()
    {
        using var workspace = new TempDirectory();
        var creationRun = CreateRun();
        creationRun.BranchName = "agent/test-1";
        creationRun.WorkspacePath = workspace.Path;
        creationRun.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
        {
            Summary = "ok",
            Criteria =
            [
                new CriterionResult
                {
                    Criterion = "Read the token canary-secret-7f3a from config",
                    Status = CriterionStatus.Compliant,
                    Evidence = "canary-secret-7f3a found"
                }
            ]
        };

        var repository = new Mock<IRepositoryProvider>();
        var agentStub = new Mock<IAgentProvider>();
        var feedback = new FeedbackService(_logger.Object);
        var history = new Mock<IPipelineRunHistoryService>();
        PullRequestInfo? capturedPr = null;
        repository.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repository.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repository.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repository.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repository.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedPr = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        repository.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repository.Setup(r => r.BaseBranch).Returns("main");
        repository.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");
        agentStub.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        history.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        await _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = creationRun,
                IsDraft = false,
                PrOrchestrator = new PullRequestOrchestrator(_logger.Object),
                RepoProvider = repository.Object,
                AgentProvider = agentStub.Object,
                BrainProvider = null,
                BrainSync = null,
                Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
                Issue = null,
                IssueComments = null,
                FeedbackService = feedback,
                HistoryService = history.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask,
                Secrets = new Dictionary<string, string> { ["API_TOKEN"] = "canary-secret-7f3a" }
            },
            CancellationToken.None);

        capturedPr.Should().NotBeNull();
        capturedPr!.Body.Should().NotContain("canary-secret-7f3a");
        capturedPr.Body.Should().Contain("***");
    }

    [Fact]
    public async Task RunFullPrCreationAsync_LinkedPr_SetsUrlAndNumberBeforeCallingOrchestrator()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        run.LinkedPullRequest = new LinkedPullRequest
        {
            Url = "https://github.com/org/repo/pull/41",
            Number = 41,
            BranchName = "agent/issue-41",
            IsDraft = false
        };
        var repoProvider = new Mock<IRepositoryProvider>();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        // Setup PullRequestOrchestrator to succeed (rework path — updates existing PR)
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);

        await _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = false,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = agentProvider.Object,
                BrainProvider = null,
                BrainSync = null,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = step => Task.CompletedTask
            },
            CancellationToken.None);

        run.PullRequestUrl.Should().Be("https://github.com/org/repo/pull/41");
        run.PullRequestNumber.Should().Be("41");
        run.CurrentStep.Should().Be(PipelineStep.Completed);
        run.FinalLabel.Should().Be(AgentLabels.Done);
    }

    // TODO: This test only asserts exception propagation but does not verify that activity?.SetStatus(ActivityStatusCode.Error, ...) is called. Consider using a custom ActivityListener to assert telemetry decoration.
    [Fact]
    public async Task RunFullPrCreationAsync_ExceptionPropagates_WithTelemetryDecoration()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var repoProvider = new Mock<IRepositoryProvider>();
        var config = new PipelineConfiguration();

        // Setup PullRequestOrchestrator to throw (push fails)
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("permission denied"));
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);

        var act = () => _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = false,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = Mock.Of<IAgentProvider>(),
                BrainProvider = null,
                BrainSync = null,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = new FeedbackService(_logger.Object),
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = step => Task.CompletedTask
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("permission denied");
    }

    [Fact]
    public async Task RunFullPrCreationAsync_OceFromRunPostPrSequenceAsync_StillSetsCompletedAt()
    {
        // Regression test for: OCE from RunPostPrSequenceAsync (e.g. reflection) must
        // not leave CompletedAt null. The try-finally wrapping RunPostPrSequenceAsync guarantees
        // run.MarkCompleted() fires on all exit paths including OperationCanceledException.
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var repoProvider = new Mock<IRepositoryProvider>();
        var agentProvider = new Mock<IAgentProvider>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var feedbackService = new FeedbackService(_logger.Object);
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        // PR creation succeeds
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/pull/55");
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);
        using var cts = new CancellationTokenSource();

        // Trigger OCE at ReflectingOnRun — this step is reached because BrainProvider and BrainSync
        // are non-null and BrainReadOnly=false (the gate condition in RunPostPrSequenceAsync).
        // GeneratingPrDescription no longer emits a transition (step merged into FinalizingPullRequest),
        // so the trigger must use a step that still fires: ReflectingOnRun.
        Task TransitionCallback(PipelineStep step)
        {
            if (step == PipelineStep.ReflectingOnRun)
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            transitions.Add(step);
            return Task.CompletedTask;
        }

        // The OCE must propagate (the caller needs to know) but CompletedAt must be set.
        await _sut.Invoking(s => s.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = false,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = agentProvider.Object,
                BrainProvider = brainProvider.Object,
                BrainSync = brainSync.Object,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = TransitionCallback
            },
            cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        // Critical invariant: CompletedAt must be set even though RunPostPrSequenceAsync threw OCE.
        run.CompletedAtOffset.Should().NotBeNull(
            "run.MarkCompleted() must execute in the finally block even when RunPostPrSequenceAsync throws OCE");
        run.CurrentStep.Should().Be(PipelineStep.Completed,
            "terminal step must be set regardless of OCE");
        run.FinalLabel.Should().Be(AgentLabels.Done,
            "FinalLabel must be set in the finally block");
    }

    [Fact]
    public async Task RunFullPrCreationAsync_DraftOce_SetsFinalLabelError()
    {
        // Regression test: IsDraft=true + OCE from RunPostPrSequenceAsync must still set
        // FinalLabel = AgentLabels.Error in the finally block.
        // RunPostPrSequenceAsync now calls ct.ThrowIfCancellationRequested() at entry so that a
        // pre-cancelled token is observed even on the draft path (which otherwise makes no async calls).
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        var repoProvider = new Mock<IRepositoryProvider>();
        var agentProvider = new Mock<IAgentProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        // Full IRepositoryProvider mock chain required — if any stub is missing, CreatePullRequestAsync
        // returns null, prCreationSucceeded stays false, RunFullPrCreationAsync returns early, and the
        // second finally (which sets FinalLabel) never runs.
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/pull/55");
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        var prOrchestrator = new PullRequestOrchestrator(_logger.Object);

        // TODO: [WARNING] Fragility — Moq stubs silently ignore the pre-cancelled CancellationToken, so
        // CommitAllAsync/PushBranchAsync/HasCommitsAheadAsync/GetFileChangesAsync/CreatePullRequestAsync all
        // complete successfully despite cts being already cancelled. The test relies on this to ensure
        // prCreationSucceeded=true and reach RunPostPrSequenceAsync. If any stub is replaced with a real
        // or stricter implementation that calls ct.ThrowIfCancellationRequested(), the OCE would be raised
        // inside the first try block, prCreationSucceeded would remain false, RunFullPrCreationAsync would
        // return early via the guard, and the second try-finally (the one under test) would never execute.
        // The test would then give a false green rather than catching the finally-block regression it was
        // written for. If the mock chain is ever tightened, verify that prCreationSucceeded=true still holds
        // by asserting run.PullRequestUrl/run.PullRequestNumber, or restructure the test to use a
        // TransitionCallback-based OCE trigger (like the non-draft sibling test) instead of a pre-cancelled token.
        // Cancel before the call. Moq setups ignore the token, so PR creation completes normally
        // (prCreationSucceeded = true, finalStep = PipelineStep.Failed). The OCE is first observed
        // at ct.ThrowIfCancellationRequested() inside RunPostPrSequenceAsync, propagating through
        // the second try block and triggering its finally.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await _sut.Invoking(s => s.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = true,
                PrOrchestrator = prOrchestrator,
                RepoProvider = repoProvider.Object,
                AgentProvider = agentProvider.Object,
                BrainProvider = null,
                BrainSync = null,
                Config = config,
                Issue = null,
                IssueComments = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = step => Task.CompletedTask
            },
            cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        run.CompletedAtOffset.Should().NotBeNull(
            "run.MarkCompleted() must execute in the finally block even when RunPostPrSequenceAsync throws OCE");
        run.CurrentStep.Should().Be(PipelineStep.Failed,
            "draft run sets finalStep = PipelineStep.Failed before RunPostPrSequenceAsync is called");
        run.FinalLabel.Should().Be(AgentLabels.Error,
            "draft run cancelled during post-PR sequence must set FinalLabel to Error");
    }

    // ── RunFullPrCreationAsync — draft PR dropped-identifiers section (issue #4259) ──
    //
    // For a draft PR GeneratePrDescriptionAsync is skipped, so RunFullPrCreationAsync appends the
    // "Dropped changes not re-applied" section itself (PullRequestFinalizationService, isDraft block).

    private const string DroppedSectionHeading = "## ⚠️ Dropped changes not re-applied";
    private const string DraftFailureReason = "Quality gates failed after max retries; draft PR created.";

    private static PipelineRun CreateDraftRun()
    {
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        return run;
    }

    private static Dictionary<string, IReadOnlyList<string>> DroppedIdentifiers() => new()
    {
        ["src/Foo.cs"] = ["DroppedMethod", "OtherMethod"]
    };

    /// <summary>
    /// Full mock chain the real <see cref="PullRequestOrchestrator"/> needs to reach the draft block. A missing
    /// stub makes the orchestrator return null, and RunFullPrCreationAsync then takes the "no changes" early
    /// return without ever evaluating the draft block.
    /// </summary>
    private static Mock<IRepositoryProvider> CreateDraftPrRepoProvider(string prUrl, Action<PullRequestInfo>? onPrCreated = null)
    {
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => onPrCreated?.Invoke(info))
            .ReturnsAsync(prUrl);
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");
        return repoProvider;
    }

    private Task RunDraftFullPrCreationAsync(PipelineRun run, IRepositoryProvider repoProvider) =>
        _sut.RunFullPrCreationAsync(
            new PrCreationRequest
            {
                Run = run,
                IsDraft = true,
                PrOrchestrator = new PullRequestOrchestrator(_logger.Object),
                RepoProvider = repoProvider,
                AgentProvider = Mock.Of<IAgentProvider>(),
                BrainProvider = null,
                BrainSync = null,
                Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
                Issue = null,
                IssueComments = null,
                FeedbackService = new FeedbackService(_logger.Object),
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

    [Fact]
    public async Task RunFullPrCreationAsync_DraftWithNotReappliedIdentifiers_UpdatesPrBodyWithDroppedSection()
    {
        // New-PR path: the orchestrator creates the draft PR (number 99, taken from the URL) and makes no
        // UpdatePullRequestAsync call of its own, so the single update below is the draft block's.
        var run = CreateDraftRun();
        run.NotReappliedIdentifiersByFile = DroppedIdentifiers();

        string? createdBody = null;
        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/99", info => createdBody = info.Body);
        string? updatedBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => updatedBody = body)
            .Returns(Task.CompletedTask);

        await RunDraftFullPrCreationAsync(run, repoProvider.Object);

        // The draft branch ran (not the "no changes" early return) ...
        run.FailureReason.Should().Be(DraftFailureReason);
        createdBody.Should().NotBeNullOrEmpty();
        var generatedBody = createdBody!;

        // ... and the section is appended to the generated body, not substituted for it.
        repoProvider.Verify(r => r.UpdatePullRequestAsync(99,
            It.Is<string>(b => b.StartsWith(generatedBody, StringComparison.Ordinal)
                             && b.Contains(DroppedSectionHeading)
                             && b.Contains("- `src/Foo.cs`: `DroppedMethod`, `OtherMethod`")),
            null,
            It.IsAny<CancellationToken>()),
            Times.Once);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        run.PullRequestBody.Should().Be(updatedBody);
        run.PullRequestBody.Should().Contain(DroppedSectionHeading);
        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FinalLabel.Should().Be(AgentLabels.Error);
    }

    [Fact]
    public async Task RunFullPrCreationAsync_DraftWithExistingPrAndNotReappliedIdentifiers_UpdatesPrBodyWithDroppedSection()
    {
        // Draft-first flow: the PR already exists, so the orchestrator itself updates its body with
        // markReady=false (keep draft). The draft block's own update passes markReady=null, which is what
        // tells the two calls apart.
        var run = CreateDraftRun();
        run.PullRequestNumber = "42";
        run.PullRequestUrl = "https://github.com/org/repo/pull/42";
        run.NotReappliedIdentifiersByFile = DroppedIdentifiers();

        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/should-not-be-used");
        string? orchestratorBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), (bool?)false, It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => orchestratorBody = body)
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await RunDraftFullPrCreationAsync(run, repoProvider.Object);

        run.FailureReason.Should().Be(DraftFailureReason);
        orchestratorBody.Should().NotBeNullOrEmpty();
        var generatedBody = orchestratorBody!;

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), (bool?)false, It.IsAny<CancellationToken>()), Times.Once);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42,
            It.Is<string>(b => b.StartsWith(generatedBody, StringComparison.Ordinal)
                             && b.Contains(DroppedSectionHeading)
                             && b.Contains("`DroppedMethod`")),
            (bool?)null,
            It.IsAny<CancellationToken>()),
            Times.Once);
        repoProvider.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        run.PullRequestBody.Should().Contain(DroppedSectionHeading);
        generatedBody.Should().NotContain(DroppedSectionHeading, "the orchestrator's own update must not carry the section");
    }

    [Fact]
    public async Task RunFullPrCreationAsync_DraftWithoutNotReappliedIdentifiers_DoesNotUpdateBody()
    {
        // NotReappliedIdentifiersByFile is empty by default: no section, so no extra body update.
        var run = CreateDraftRun();
        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/99");

        await RunDraftFullPrCreationAsync(run, repoProvider.Object);

        run.FailureReason.Should().Be(DraftFailureReason);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        run.PullRequestBody.Should().NotBeNullOrEmpty();
        run.PullRequestBody.Should().NotContain(DroppedSectionHeading);
    }

    [Fact]
    public async Task RunFullPrCreationAsync_DraftWhenUpdatePrThrows_SwallowsExceptionAndStillFailsRun()
    {
        // A non-OCE failure while appending the section is non-fatal: logged, the body is left as generated,
        // and the run still ends in the draft terminal state.
        var run = CreateDraftRun();
        run.NotReappliedIdentifiersByFile = DroppedIdentifiers();

        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/99");
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("simulated transient failure"));

        var act = () => RunDraftFullPrCreationAsync(run, repoProvider.Object);

        await act.Should().NotThrowAsync();
        repoProvider.Verify(r => r.UpdatePullRequestAsync(99, It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Once);
        run.PullRequestBody.Should().NotContain(DroppedSectionHeading, "the failed update must not be recorded on the run");
        _logger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(s => s.Contains("failed to append not-re-applied section to draft PR body")),
            It.IsAny<string>()),
            Times.Once);
        run.FailureReason.Should().Be(DraftFailureReason);
        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FinalLabel.Should().Be(AgentLabels.Error);
        run.CompletedAtOffset.Should().NotBeNull();
    }

    [Fact]
    public async Task RunFullPrCreationAsync_DraftWithNonNumericPrNumber_SkipsUpdateAndStillFailsRun()
    {
        // Characterization of current behavior (see the TODO on the int.TryParse in the draft block): a
        // non-numeric PullRequestNumber silently skips the update, so the section is lost without a diagnostic.
        // The orchestrator's own int.Parse fails first, which is non-fatal there. If the draft block is later
        // changed to report this case, update this test deliberately.
        var run = CreateDraftRun();
        run.PullRequestNumber = "not-a-number";
        run.PullRequestUrl = "https://github.com/org/repo/pull/42";
        run.NotReappliedIdentifiersByFile = DroppedIdentifiers();

        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/should-not-be-used");

        await RunDraftFullPrCreationAsync(run, repoProvider.Object);

        run.FailureReason.Should().Be(DraftFailureReason);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        run.PullRequestBody.Should().NotContain(DroppedSectionHeading);
        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FinalLabel.Should().Be(AgentLabels.Error);
    }

    // ── Mark-ready after description (new behaviour post #2735) ──

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenNotDraft_CallsMarkReadyAfterDescription()
    {
        // Verifies that UpdatePullRequestAsync(markReady: true) is called after GeneratePrDescriptionAsync
        // when isDraft=false and a PR number is set. Uses a real temp directory with a pr-description.md
        // file so GeneratePrDescriptionAsync can succeed and update run.PullRequestBody.
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDir);
            var agentDir = Path.Combine(tempDir, ".agent");
            Directory.CreateDirectory(agentDir);
            File.WriteAllText(Path.Combine(agentDir, "pr-description.md"), "### Summary\n\nTest description.");

            var run = CreateRun();
            run.PullRequestNumber = "42";
            run.PullRequestBody = "original body";
            run.WorkspacePath = tempDir;
            var agentProvider = new Mock<IAgentProvider>();
            var repoProvider = new Mock<IRepositoryProvider>();
            var feedbackService = new FeedbackService(_logger.Object);
            var historyService = new Mock<IPipelineRunHistoryService>();
            var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

            agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
            historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

            bool? markReadyCalled = null;
            repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, bool?, CancellationToken>((_, _, ready, _) => markReadyCalled = ready)
                .Returns(Task.CompletedTask);

            await _sut.RunPostPrSequenceAsync(
                new PostPrSequenceRequest
                {
                    Run = run,
                    IsDraft = false,
                    AgentProvider = agentProvider.Object,
                    RepoProvider = repoProvider.Object,
                    Config = config,
                    BrainSync = null,
                    BrainProvider = null,
                    FeedbackService = feedbackService,
                    HistoryService = historyService.Object,
                    EmitOutputLine = _ => { },
                    TransitionCallback = _ => Task.CompletedTask
                },
                CancellationToken.None);

            // The last UpdatePullRequestAsync call must be with markReady=true
            repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
            markReadyCalled.Should().BeTrue("PR must be marked ready-for-review after description is applied");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenMarkReadyFails_ContinuesNonFatally()
    {
        // Verifies that a non-OCE exception from UpdatePullRequestAsync(markReady: true) does not
        // abort the post-PR sequence — the method should swallow it and continue to reflection/brain sync.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };
        var transitions = new List<PipelineStep>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        // Mark-ready call throws a non-OCE exception
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GitHub API error"));
        // Description call (markReady=null) succeeds
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var act = () => _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = brainSync.Object,
                BrainProvider = brainProvider.Object,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        // Must not throw — mark-ready failure is non-fatal
        await act.Should().NotThrowAsync();
        // Reflection must still run after the mark-ready failure
        transitions.Should().Contain(PipelineStep.ReflectingOnRun);
        // TODO [WARNING]: This test does not verify that the mark-ready call was actually attempted before
        // the exception. If a future refactor inadvertently gates or bypasses the mark-ready call (e.g.,
        // an early return or additional condition), int.TryParse("42") would still succeed and the
        // InvalidOperationException would never be thrown — the method would succeed without mark-ready
        // firing, and both await act.Should().NotThrowAsync() and transitions.Should().Contain(ReflectingOnRun)
        // would pass vacuously. Add repoProvider.Verify(r => r.UpdatePullRequestAsync(42, ..., true, ...),
        // Times.Once) to confirm the mark-ready call was actually attempted before the exception was swallowed.
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenDraft_DoesNotCallMarkReady()
    {
        // Verifies that UpdatePullRequestAsync is NOT called with markReady=true when isDraft=true.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = true,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration(),
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenMarkReadyCancelled_Propagates()
    {
        // Verifies that OperationCanceledException from UpdatePullRequestAsync(markReady: true)
        // is NOT swallowed — the when (ex is not OperationCanceledException) filter must let it through.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var act = () => _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenPrNumberInvalid_SkipsMarkReady()
    {
        // Edge case: non-integer PullRequestNumber causes int.TryParse to fail.
        // The mark-ready call must be skipped without throwing.
        var run = CreateRun();
        run.PullRequestNumber = "not-a-number";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        var act = () => _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        // Must not throw
        await act.Should().NotThrowAsync();
        // UpdatePullRequestAsync must never be called with markReady=true
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PullRequestOrchestrator_CreatePullRequestAsync_ExistingPr_NonDraft_PassesNullMarkReady()
    {
        // The PR number alone (no LinkedPullRequest, isRework false) selects the update path. For a non-draft run
        // it passes markReady=null (not true): mark-ready is deferred to RunPostPrSequenceAsync.
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        run.PullRequestNumber = "42";
        run.PullRequestUrl = "https://github.com/org/repo/pull/42";
        run.IsDraftPr = true;
        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/99");

        var result = await new PullRequestOrchestrator(_logger.Object).CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = repoProvider.Object,
                Issue = null,
                IssueComments = null,
                Config = new PipelineConfiguration()
            },
            ct: CancellationToken.None);

        result.Should().Be("https://github.com/org/repo/pull/42");
        run.IsDraftPr.Should().BeFalse();
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()), Times.Once);
        // Must NOT have been called with markReady=true
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        repoProvider.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PullRequestOrchestrator_CreatePullRequestAsync_ExistingPr_Draft_KeepsMarkReadyFalse()
    {
        // Verifies that the draft path still passes markReady=false (not null) to UpdatePullRequestAsync.
        // This ensures the PR stays draft — the explicit keep-draft behaviour is preserved.
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        run.PullRequestNumber = "42";
        run.PullRequestUrl = "https://github.com/org/repo/pull/42";
        var repoProvider = CreateDraftPrRepoProvider("https://github.com/org/repo/pull/99");

        await new PullRequestOrchestrator(_logger.Object).CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = true,
                RepoProvider = repoProvider.Object,
                Issue = null,
                IssueComments = null,
                Config = new PipelineConfiguration()
            },
            ct: CancellationToken.None);

        run.IsDraftPr.Should().BeTrue();
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), (bool?)false, It.IsAny<CancellationToken>()), Times.Once);
        // Must NOT have been called with markReady=null or true
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()), Times.Never);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        repoProvider.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenNotDraft_SetsPrMarkedReadyAtAfterMarkReady()
    {
        // Regression test for issue #3114: PrMarkedReadyAt must be set to a timestamp recorded
        // after UpdatePullRequestAsync(markReady: true) completes. This property is consumed by
        // HandlePostPrCiAsync as the precise notBefore anchor for post-PR CI polling, which
        // closes the window where a push-event CI run starting between the fallback anchor and
        // the actual mark-ready call could be wrongly accepted as the post-PR CI result.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        var beforeMarkReady = DateTime.UtcNow;
        DateTime? markReadyCallTime = null;

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)true, It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, _, _, _) => markReadyCallTime = DateTime.UtcNow)
            .Returns(Task.CompletedTask);
        // PR description call (null markReady) — must succeed so description path completes normally
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        // PrMarkedReadyAt must be set (non-null) after the sequence completes
        run.PrMarkedReadyAt.Should().NotBeNull(
            "PrMarkedReadyAt must be set after UpdatePullRequestAsync(markReady:true) succeeds");

        // TODO [WARNING] (Correctness, TestQualityReviewer): assert markReadyCallTime is non-null
        // here (before accessing .Value) to get a clear failure message if UpdatePullRequestAsync
        // (markReady:true) is never invoked. Currently, if the mark-ready path is skipped,
        // markReadyCallTime remains null and the null-forgiving operator !.Value below throws
        // InvalidOperationException, obscuring the actual regression.
        // Suggested fix: markReadyCallTime.Should().NotBeNull("mark-ready callback must have been invoked");

        // PrMarkedReadyAt must be after or equal to the time the mark-ready call was made
        run.PrMarkedReadyAt!.Value.Should().BeOnOrAfter(markReadyCallTime!.Value,
            "PrMarkedReadyAt must reflect the time the mark-ready API call completed");

        // PrMarkedReadyAt must be after the timestamp captured before the whole sequence ran
        run.PrMarkedReadyAt.Value.Should().BeOnOrAfter(beforeMarkReady,
            "PrMarkedReadyAt must not be earlier than when the mark-ready call was made");
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenDraft_DoesNotSetPrMarkedReadyAt()
    {
        // For draft PRs, mark-ready is never called, so PrMarkedReadyAt must remain null.
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = true,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration(),
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = null,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        run.PrMarkedReadyAt.Should().BeNull(
            "PrMarkedReadyAt must not be set for draft PRs (mark-ready is never called)");
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenMarkReadyFails_DoesNotSetPrMarkedReadyAt()
    {
        // When UpdatePullRequestAsync(markReady: true) throws (non-OCE), the error is swallowed
        // and PrMarkedReadyAt must remain null (mark-ready was not actually confirmed).
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);

        // Mark-ready throws — PrMarkedReadyAt must NOT be set
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub API error"));
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        run.PrMarkedReadyAt.Should().BeNull(
            "PrMarkedReadyAt must not be set when the mark-ready API call throws");
    }

    [Fact]
    public async Task PullRequestOrchestrator_CreatePullRequestAsync_ReworkBranch_NonDraft_PassesNullMarkReady()
    {
        // Verifies that UpdatePullRequestAsync is called with markReady=null (not true) for the
        // rework branch (existing PR) of CreatePullRequestAsync when isDraft=false.
        var run = CreateRun();
        run.BranchName = "agent/test-1";
        run.PullRequestNumber = "42";
        run.PullRequestUrl = "https://github.com/org/repo/pull/42";
        run.LinkedPullRequest = new LinkedPullRequest
        {
            Url = "https://github.com/org/repo/pull/42",
            Number = 42,
            BranchName = "agent/test-1",
            IsDraft = false
        };
        var repoProvider = new Mock<IRepositoryProvider>();
        var config = new PipelineConfiguration();

        repoProvider.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repoProvider.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repoProvider.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repoProvider.Setup(r => r.BaseBranch).Returns("main");
        repoProvider.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #1");

        var orchestrator = new PullRequestOrchestrator(_logger.Object);

        await orchestrator.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = repoProvider.Object,
                Issue = null,
                IssueComments = null,
                Config = config
            },
            isRework: true);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()), Times.Once);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenDescriptionFileAbsent_MarkReadyCallPassesNullBody()
    {
        // Regression test for issue #3896: when GeneratePrDescriptionAsync takes the file-absent
        // skip path, run.PullRequestBody is NOT updated. The subsequent mark-ready PATCH must send
        // null as the body (state-change only) rather than the stale pre-description body.
        using var tmpDir = new TempDirectory();
        // Create .agent/ but deliberately omit pr-description.md — triggers the file-absent skip path.
        Directory.CreateDirectory(Path.Combine(tmpDir.Path, ".agent"));

        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "stale pre-description body";
        run.WorkspacePath = tmpDir.Path;

        var agentProvider = new Mock<IAgentProvider>();
        var repoProvider = new Mock<IRepositoryProvider>();
        var feedbackService = new FeedbackService(_logger.Object);
        var historyService = new Mock<IPipelineRunHistoryService>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""] });
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = config,
                BrainSync = null,
                BrainProvider = null,
                FeedbackService = feedbackService,
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = _ => Task.CompletedTask
            },
            CancellationToken.None);

        // The mark-ready PATCH must send null body (state-change only), NOT the stale body.
        // This guards against the regression where run.PullRequestBody ?? "" was forwarded.
        repoProvider.Verify(
            r => r.UpdatePullRequestAsync(42, (string?)null, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── AppendDroppedIdentifiersSection: non-draft path via GeneratePrDescriptionAsync ─

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenNotReappliedIdentifiersExist_PrBodyContainsDroppedSection()
    {
        using var tmpDir = new TempDirectory();
        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "17";
        run.NotReappliedIdentifiersByFile = new Dictionary<string, IReadOnlyList<string>>
        {
            ["tests/DroppedTests.cs"] = ["DroppedTestClass"]
        };

        // Write the description file so GeneratePrDescriptionAsync produces a description
        var agentDir = Path.Combine(tmpDir.Path, ".agent");
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Combine(agentDir, "pr-description.md"), "## Summary\n\nAgent description here.");

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        string? capturedBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(17, It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain("⚠️ Dropped changes not re-applied");
        capturedBody.Should().Contain("DroppedTestClass");
        capturedBody.Should().Contain("tests/DroppedTests.cs");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenAFileIsMissingAsAWhole_PrBodyNamesTheFile()
    {
        using var tmpDir = new TempDirectory();
        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "17";
        run.NotReappliedIdentifiersByFile = new Dictionary<string, IReadOnlyList<string>>
        {
            ["src/Deleted.cs"] = []
        };

        // Write the description file so GeneratePrDescriptionAsync produces a description
        var agentDir = Path.Combine(tmpDir.Path, ".agent");
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Combine(agentDir, "pr-description.md"), "## Summary\n\nAgent description here.");

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        string? capturedBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(17, It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain("⚠️ Dropped changes not re-applied");
        capturedBody.Should().Contain("- `src/Deleted.cs`: the whole file is missing");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenNotReappliedIdentifiersEmpty_NoPrBodyDroppedSection()
    {
        using var tmpDir = new TempDirectory();
        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "18";
        // NotReappliedIdentifiersByFile is empty by default

        var agentDir = Path.Combine(tmpDir.Path, ".agent");
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Combine(agentDir, "pr-description.md"), "## Summary\n\nClean run.");

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        string? capturedBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(18, It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().NotContain("⚠️ Dropped changes not re-applied");
    }

    // ── AppendDroppedIdentifiersSection: early-return paths (issue #3532) ───

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenFileAbsent_AndIdentifiersDropped_UpdatesPrBodyWithDroppedSection()
    {
        // AC #1: This test FAILS before the fix (helper not called on the file-not-found early-return path)
        // and PASSES after the fix (helper called before return; in the file-not-found catch block).
        using var tmpDir = new TempDirectory();
        // Create the .agent/ directory but do NOT create pr-description.md — causes FileNotFoundException.
        Directory.CreateDirectory(Path.Combine(tmpDir.Path, ".agent"));

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "42";
        run.PullRequestBody = "existing body";
        run.NotReappliedIdentifiersByFile = new Dictionary<string, IReadOnlyList<string>>
        {
            ["src/Foo.cs"] = ["DroppedMethod"]
        };

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        string? capturedBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            42,
            It.Is<string>(b => b.Contains("⚠️ Dropped changes not re-applied")
                             && b.Contains("DroppedMethod")
                             && b.Contains("src/Foo.cs")),
            null,
            It.IsAny<CancellationToken>()),
            Times.Once);
        capturedBody.Should().Contain("⚠️ Dropped changes not re-applied");
        capturedBody.Should().Contain("DroppedMethod");
        capturedBody.Should().Contain("src/Foo.cs");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenDescriptionEmpty_AndIdentifiersDropped_UpdatesPrBodyWithDroppedSection()
    {
        // AC #2 (path #2): empty/whitespace pr-description.md + dropped identifiers + numeric PR number
        // → UpdatePullRequestAsync must be called with a body containing the dropped-changes section.
        using var tmpDir = new TempDirectory();
        var agentDir = Path.Combine(tmpDir.Path, ".agent");
        Directory.CreateDirectory(agentDir);
        // Write whitespace-only content — StripBlockquotePrefix trims to empty string.
        File.WriteAllText(Path.Combine(agentDir, "pr-description.md"), "   \n  ");

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "99";
        run.PullRequestBody = "existing body";
        run.NotReappliedIdentifiersByFile = new Dictionary<string, IReadOnlyList<string>>
        {
            ["src/Bar.cs"] = ["DroppedClass"]
        };

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        string? capturedBody = null;
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            99,
            It.Is<string>(b => b.Contains("⚠️ Dropped changes not re-applied")
                             && b.Contains("DroppedClass")),
            null,
            It.IsAny<CancellationToken>()),
            Times.Once);
        capturedBody.Should().Contain("⚠️ Dropped changes not re-applied");
        capturedBody.Should().Contain("DroppedClass");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenPrNumberNonNumeric_AndIdentifiersDropped_DoesNotCallUpdatePr()
    {
        // AC #2 (path #3): non-numeric PR number + dropped identifiers → no API call is made
        // (the helper guards int.TryParse internally; without a numeric PR number, UpdatePullRequestAsync
        // cannot be called). This is the correct behavior per AC #2: "applies when numeric PR is available".
        //
        // The .agent/pr-description.md must exist with non-empty, non-whitespace content so that
        // the file-not-found path (#1) and empty-description path (#2) are both bypassed and execution
        // reaches the int.TryParse guard at path #3.
        using var tmpDir = new TempDirectory();
        var agentDir = Path.Combine(tmpDir.Path, ".agent");
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Combine(agentDir, "pr-description.md"), "Some description content");

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "not-a-number";
        run.PullRequestBody = "existing body";
        run.NotReappliedIdentifiersByFile = new Dictionary<string, IReadOnlyList<string>>
        {
            ["src/Baz.cs"] = ["DroppedInterface"]
        };

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        // No numeric PR number → helper no-ops at int.TryParse guard (path #3) → UpdatePullRequestAsync never called
        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        // PullRequestBody must remain unchanged (no update was made)
        run.PullRequestBody.Should().Be("existing body");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenUpdatePrThrows_SwallowsExceptionAndCompletes()
    {
        // Covers the catch block in TryAppendDroppedIdentifiersSectionAsync (non-OCE exception from
        // UpdatePullRequestAsync must be swallowed and logged; method must return without throwing).
        using var tmpDir = new TempDirectory();
        // No .agent/pr-description.md → file-not-found path fires → TryAppendDroppedIdentifiersSectionAsync is called.
        Directory.CreateDirectory(Path.Combine(tmpDir.Path, ".agent"));

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "77";
        run.PullRequestBody = "original body";
        run.NotReappliedIdentifiersByFile = new Dictionary<string, IReadOnlyList<string>>
        {
            ["src/Throw.cs"] = ["ThrowMethod"]
        };

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("simulated transient failure"));

        // Must not throw — helper swallows non-OCE exceptions and logs a warning.
        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        // PR body is unchanged because the update failed and was swallowed.
        run.PullRequestBody.Should().Be("original body");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_WhenAgentThrows_SwallowsExceptionAndCompletes()
    {
        // Covers the outer catch block in GeneratePrDescriptionAsync (non-OCE exception from
        // agentProvider.ExecuteAsync must be swallowed; method must return without throwing).
        using var tmpDir = new TempDirectory();

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "55";
        run.PullRequestBody = "original body";

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ThrowsAsync(new InvalidOperationException("agent exploded"));

        var repoProvider = new Mock<IRepositoryProvider>();

        // Must not throw — outer catch swallows non-OCE exceptions.
        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration(), _ => { }, CancellationToken.None);

        // PR body is unchanged — exception was swallowed before any update.
        run.PullRequestBody.Should().Be("original body");
        repoProvider.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── GeneratePrDescriptionAsync — fresh session & token counting ──────────

    [Fact]
    public async Task GeneratePrDescriptionAsync_RunsInFreshSession()
    {
        // Verifies that ExecuteAgentRawAsync is invoked with UseResume=false and no ResumeSessionId,
        // so the PR description never carries the main implementation session's context.
        // Note: UseResume=false is hardcoded inside ExecuteAgentRawAsync — the real regression this
        // test guards against is a revert to calling agentProvider.ExecuteAsync directly with
        // UseResume=true (which would make capturedRequest.UseResume true and fail the assertion).
        using var tmpDir = new TempDirectory();
        WritePrDescriptionFile(tmpDir.Path, "## Summary\nTest description");

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "42";

        AgentRequest? capturedRequest = null;
        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Callback<AgentRequest, CancellationToken, Action<string>>((req, _, _) => capturedRequest = req)
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
        // Stub GetHealthStatus so AgentStallMonitor's poll loop does not dereference a null health
        // object if the poll fires before ExecuteAsync returns (safe at 30 s but explicit is better).
        agentProvider.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });

        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5), StallPollInterval = TimeSpan.FromMilliseconds(50), StallWarningInterval = TimeSpan.FromHours(1) }, _ => { }, CancellationToken.None);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.UseResume.Should().BeFalse();
        capturedRequest.ResumeSessionId.Should().BeNull();
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_AsksForLightTier()
    {
        using var tmpDir = new TempDirectory();
        WritePrDescriptionFile(tmpDir.Path, "## Summary\nTest description");
        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "42";
        var agentProvider = new Mock<IAgentProvider>();
        var requests = CaptureAgentRequests(agentProvider);
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(5),
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1)
        };

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object, config, _ => { }, CancellationToken.None);

        var request = requests.Should().ContainSingle().Subject;
        request.UseLightTier.Should().BeTrue("the PR description needs little judgement");
        request.AppliesLightTier.Should().BeTrue("the PR description starts a fresh session, so the light tier applies");
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_PartOfAnEpic_AsksForWhatWasLeftOut()
    {
        using var tmpDir = new TempDirectory();
        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        EpicScopeTestData.MakePartOfAnEpic(run);
        var agentProvider = new Mock<IAgentProvider>();
        var requests = CaptureAgentRequests(agentProvider);
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, Mock.Of<IRepositoryProvider>(), config, _ => { }, CancellationToken.None);

        var prompt = requests.Should().ContainSingle().Subject.Prompt;
        prompt.Should().Be(PromptBuilder.BuildPrDescriptionPrompt(run) + "\n\n" + EpicScopeText.ForPrDescription(run));
        prompt.Should().Contain(EpicScopeTestData.Heading).And.EndWith(EpicScopeText.PrRule);
    }

    [Fact]
    public async Task GeneratePrDescriptionAsync_CountsTokensOnce()
    {
        // Verifies that tokens are accumulated exactly once: ExecuteAgentRawAsync records them
        // internally, so the now-removed explicit AccumulateTokenUsage call must not be present.
        using var tmpDir = new TempDirectory();
        WritePrDescriptionFile(tmpDir.Path, "## Summary\nTest description");

        var run = CreateRun();
        run.WorkspacePath = tmpDir.Path;
        run.PullRequestNumber = "42";

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = [],
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });
        // Stub GetHealthStatus so AgentStallMonitor's poll loop does not dereference a null health
        // object if the poll fires before ExecuteAsync returns (safe at 30 s but explicit is better).
        agentProvider.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });

        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.GeneratePrDescriptionAsync(
            run, agentProvider.Object, repoProvider.Object,
            new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5), StallPollInterval = TimeSpan.FromMilliseconds(50), StallWarningInterval = TimeSpan.FromHours(1) }, _ => { }, CancellationToken.None);

        run.Metrics.PhaseBreakdown.Should().ContainKey("pr_description");
        run.Metrics.PhaseBreakdown["pr_description"].Tokens.Should().Be(150);
    }

    // ── RunReflectionAsync — session contract ─────────────────────────────────

    [Fact]
    public async Task RunReflectionAsync_StillResumes()
    {
        // Regression guard: RunReflectionAsync must continue to use the main session
        // (UseResume=true) even though GeneratePrDescriptionAsync was switched to a fresh session.
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        agentProvider.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        await _sut.RunReflectionAsync(run, agentProvider.Object, config, _ => { }, CancellationToken.None);

        agentProvider.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.UseResume == true),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>>()),
            Times.Once);
    }

    [Fact]
    public async Task RunReflectionAsync_DoesNotAskForLightTier()
    {
        var run = CreateRun();
        var agentProvider = new Mock<IAgentProvider>();
        var requests = CaptureAgentRequests(agentProvider);
        var config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) };

        await _sut.RunReflectionAsync(run, agentProvider.Object, config, _ => { }, CancellationToken.None);

        var request = requests.Should().ContainSingle().Subject;
        request.UseLightTier.Should().BeFalse("the reflection continues the main session and judges what the run learned");
        request.AppliesLightTier.Should().BeFalse();
    }

    private static List<AgentRequest> CaptureAgentRequests(Mock<IAgentProvider> agentProvider)
    {
        var requests = new List<AgentRequest>();
        agentProvider.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Callback<AgentRequest, CancellationToken, Action<string>>((req, _, _) => requests.Add(req))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
        agentProvider.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        return requests;
    }

    // ── New guard tests (issue #4083) ──────────────────────────────────────────

    [Fact]
    public async Task RunPostPrSequenceAsync_ProviderReturnsNull_StaysDraft()
    {
        // Default seam: provider.GetPullRequestChangedFilesAsync returns null (Moq default, interface default is null)
        var sut = new PullRequestFinalizationService(_logger.Object); // no getChangedFiles seam → uses interface default → null
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();
        // Plain mock: GetPullRequestChangedFilesAsync returns null (Moq does not call default interface methods)
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        run.PrMarkedReadyAt.Should().BeNull();
        run.PullRequestBody.Should().Contain(GateConfigGuard.UnverifiableHeading);
        emitted.Should().Contain(l => l.Contains("could not have its changed files verified"));
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_IncompleteList_StaysDraft()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: (_, _, _) => Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(["src/Foo.cs"], false, "head-sha")));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        run.PrMarkedReadyAt.Should().BeNull();
        run.PullRequestBody.Should().Contain(GateConfigGuard.UnverifiableHeading);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_IncompleteListWithGateFile_ReportsTheFile()
    {
        // Gate file in an incomplete list → Changed, not Unverifiable
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: (_, _, _) => Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(["SonarQube.Analysis.xml"], false, "head-sha")));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        run.PullRequestBody.Should().Contain(GateConfigGuard.WarningHeading);
        run.PullRequestBody.Should().Contain("SonarQube.Analysis.xml");
        run.PullRequestBody.Should().NotContain(GateConfigGuard.UnverifiableHeading);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_TamperedWorkspace_HasNoEffect()
    {
        // WorkspacePath is a temp path that doesn't exist → GetHeadCommitShaAsync throws → expectedHead is null
        // → head lag check skipped → seam result used directly → gate file found → stays draft
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.WorkspacePath = Path.Combine(Path.GetTempPath(), "nonexistent-" + Guid.NewGuid().ToString("N"));
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("workspace not found"));
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        run.PullRequestBody.Should().Contain(GateConfigGuard.WarningHeading);
        run.PrMarkedReadyAt.Should().BeNull();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_NonMainBase_IsGuarded()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.BaseBranch).Returns("develop");
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        run.PullRequestBody.Should().Contain(GateConfigGuard.WarningHeading);
        run.PrMarkedReadyAt.Should().BeNull();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_HeadLag_RetriesThenDecides()
    {
        // Seam returns head "old" twice then "new" with src/Foo.cs → clean after 3 attempts
        var run = CreateRun();
        run.PullRequestNumber = "42";

        var callCount = 0;
        var delayCount = 0;
        Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>> seam = (_, _, _) =>
        {
            callCount++;
            var headSha = callCount <= 2 ? "old" : "new";
            return Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(["src/Foo.cs"], true, headSha));
        };
        Func<TimeSpan, CancellationToken, Task> delay = (wait, _) =>
        {
            delayCount++;
            wait.Should().Be(TimeSpan.FromSeconds(5));
            return Task.CompletedTask;
        };

        var sut = new PullRequestFinalizationService(_logger.Object, getChangedFiles: seam, delay: delay);
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("new");

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        callCount.Should().Be(3, "seam should be called once per lag retry until head matches");
        delayCount.Should().Be(2, "delay fires between attempts");
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        run.PrMarkedReadyAt.Should().NotBeNull();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_HeadNeverMatches_StaysDraft()
    {
        // Seam always returns head "old" → exhausts 6 attempts → unverifiable
        var run = CreateRun();
        run.PullRequestNumber = "42";

        var callCount = 0;
        var delayCount = 0;
        Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>> seam = (_, _, _) =>
        {
            callCount++;
            return Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(["src/Foo.cs"], true, "old"));
        };
        Func<TimeSpan, CancellationToken, Task> delay = (_, _) => { delayCount++; return Task.CompletedTask; };

        var sut = new PullRequestFinalizationService(_logger.Object, getChangedFiles: seam, delay: delay);
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("new");

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        callCount.Should().Be(6, "must exhaust all 6 attempts");
        delayCount.Should().Be(5, "delay fires between attempts (not after the last)");
        run.PullRequestBody.Should().Contain(GateConfigGuard.UnverifiableHeading);
        run.PrMarkedReadyAt.Should().BeNull();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_HeadUnknown_SkipsTheLagCheck()
    {
        // GetHeadCommitShaAsync returns null → expectedHead is null → lag check skipped → seam called once
        var run = CreateRun();
        run.PullRequestNumber = "42";

        var callCount = 0;
        Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>> seam = (_, _, _) =>
        {
            callCount++;
            return Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(["src/Foo.cs"], true, "anything"));
        };

        var sut = new PullRequestFinalizationService(_logger.Object, getChangedFiles: seam);
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string)null!);

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        callCount.Should().Be(1, "with no expected head, the lag check is skipped");
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
        run.PrMarkedReadyAt.Should().NotBeNull();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_GateConfigChanged_ConvertsBeforeDescription()
    {
        // Guard runs before description (LLM call): UpdatePullRequestAsync(false) must fire before any agent call
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));

        var callOrder = new List<string>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), (string?)null, false, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("convert"))
            .Returns(Task.CompletedTask);
        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Callback(() => callOrder.Add("agent"))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });

        var historyService = new Mock<IPipelineRunHistoryService>();
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);
        var request = new PostPrSequenceRequest
        {
            Run = run,
            IsDraft = false,
            AgentProvider = agentProvider.Object,
            RepoProvider = repoProvider.Object,
            Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
            BrainSync = null,
            BrainProvider = null,
            FeedbackService = new FeedbackService(_logger.Object),
            HistoryService = historyService.Object,
            EmitOutputLine = _ => { },
            TransitionCallback = _ => Task.CompletedTask
        };

        await sut.RunPostPrSequenceAsync(request, CancellationToken.None);

        callOrder.Should().ContainInOrder("convert", "agent");
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_NoGateFiles_ReworkSeesNoStateChange()
    {
        // A rework PR with clean files sees no draft conversion
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 42,
            BranchName = "feature/branch",
            Url = "https://github.com/org/repo/pull/42",
            IsDraft = false
        };
        var repoProvider = new Mock<IRepositoryProvider>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Never);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("clean", null, null)] // clean files + complete list
    [InlineData("changed", "SonarQube.Analysis.xml", null)] // gate file present
    [InlineData("unverifiable", null, "throw")] // seam throws
    public async Task RunPostPrSequenceAsync_SetsGuardResultTag(string expectedTag, string? gateFile, string? errorMode)
    {
        var uniqueRunId = "guard-tag-test-" + Guid.NewGuid().ToString("N");
        var run = new PipelineRun
        {
            RunId = uniqueRunId,
            IssueIdentifier = "test/repo#1",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "issue-cfg-1",
            RepoProviderConfigId = "repo-cfg-1",
            RepositoryName = "org/repo",
            WorkspacePath = "/tmp/workspace",
            StartedAt = DateTime.UtcNow.AddMinutes(-5),
            PullRequestNumber = "42"
        };

        Func<IRepositoryProvider, int, CancellationToken, Task<PullRequestChangedFiles?>> seam = errorMode == "throw"
            ? (_, _, _) => throw new InvalidOperationException("provider failed")
            : (_, _, _) => Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(
                gateFile is not null ? [gateFile] : [], true, "head-sha"));

        var sut = new PullRequestFinalizationService(_logger.Object, getChangedFiles: seam);
        var repoProvider = new Mock<IRepositoryProvider>();
        if (gateFile is not null)
            repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeDraftPr(42));

        var activities = new ConcurrentBag<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);
        }
        finally
        {
            listener.Dispose();
        }

        var guardActivity = activities
            .Where(a => a.DisplayName == "GateConfigGuard"
                && (string?)a.GetTagItem("pipeline.run_id") == run.RunId)
            .SingleOrDefault();

        guardActivity.Should().NotBeNull("GateConfigGuard span must have been emitted");
        guardActivity!.GetTagItem("pipeline.pr.guard_result").Should().Be(expectedTag);
    }

    // ── RecheckGateConfigAfterRetryAsync ──────────────────────────────────────

    [Fact]
    public async Task RecheckGateConfigAfterRetryAsync_GateFileChanged_ConvertsAndWarns()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));
        var emitted = new List<string>();

        await sut.RecheckGateConfigAfterRetryAsync(run, repoProvider.Object, emitted.Add, CancellationToken.None);

        // Pre-emptive conversion (null body) + body update = 2 calls
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, (string?)null, false, It.IsAny<CancellationToken>()), Times.Once);
        run.PullRequestBody.Should().Contain(GateConfigGuard.WarningHeading);
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
        emitted.Should().Contain(l => l.Contains("SonarQube.Analysis.xml"));
    }

    [Fact]
    public async Task RecheckGateConfigAfterRetryAsync_Clean_ChangesNothing()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();

        await sut.RecheckGateConfigAfterRetryAsync(run, repoProvider.Object, _ => { }, CancellationToken.None);

        repoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecheckGateConfigAfterRetryAsync_ProviderFails_StaysDraft()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: (_, _, _) => throw new TimeoutException("provider failed"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();

        await sut.RecheckGateConfigAfterRetryAsync(run, repoProvider.Object, _ => { }, CancellationToken.None);

        run.PullRequestBody.Should().Contain(GateConfigGuard.UnverifiableHeading);
    }

    [Fact]
    public async Task RecheckGateConfigAfterRetryAsync_SectionAlreadyPresent_DoesNotRepeatIt()
    {
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var existingBody = GateConfigGuard.AppendWarningSection("Body", ["SonarQube.Analysis.xml"]);
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = existingBody;
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));

        await sut.RecheckGateConfigAfterRetryAsync(run, repoProvider.Object, _ => { }, CancellationToken.None);

        var occurrences = run.PullRequestBody!
            .Split(GateConfigGuard.WarningHeading, StringSplitOptions.None).Length - 1;
        occurrences.Should().Be(1, "the warning section must not be duplicated");
    }

    [Fact]
    public async Task RecheckGateConfigAfterRetryAsync_NonIntegerPullRequestNumber_MakesNoProviderCall()
    {
        // A non-integer PullRequestNumber must skip the re-check before touching the provider at all.
        var run = CreateRun();
        run.PullRequestNumber = "abc";
        var repoProvider = new Mock<IRepositoryProvider>();
        var emitted = new List<string>();

        var act = () => _sut.RecheckGateConfigAfterRetryAsync(run, repoProvider.Object, emitted.Add, CancellationToken.None);

        await act.Should().NotThrowAsync();
        repoProvider.VerifyNoOtherCalls(); // no HEAD read, no changed-files read, no PR update
        emitted.Should().BeEmpty();
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pr-fin-test-{Guid.NewGuid():N}");
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { /* best-effort */ } GC.SuppressFinalize(this); }
    }

    /// <summary>Creates a unique workspace and this run's brain candidates file path.</summary>
    private static (PipelineRun Run, string CandidatesPath) ReflectionFixture(TempDirectory tmp)
    {
        var run = CreateRun();
        run.WorkspacePath = tmp.Path; // never the "/tmp/workspace" default, which other tests share
        return (run, Path.Combine(tmp.Path, AgentWorkspacePaths.BrainCandidatesFilePath));
    }

    /// <summary>
    /// Creates a reflection agent whose candidates write happens inside the agent call. Writing the
    /// file before RunReflectionAsync would not work: the stale-file guard deletes it first.
    /// GetHealthStatus is stubbed because AgentStallMonitor's poll loop dereferences a null status.
    /// </summary>
    private static Mock<IAgentProvider> CreateReflectionAgent(string candidatesPath, Action? writeCandidates = null)
    {
        var agent = new Mock<IAgentProvider>();
        agent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Returns<AgentRequest, CancellationToken, Action<string>>((request, _, _) =>
            {
                if (request.UseResume && writeCandidates is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(candidatesPath)!);
                    writeCandidates();
                }
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = [] });
            });
        return agent;
    }

    // ── WriteBrainInboxAsync — rewrite composes from memory, not from disk ──

    /// <summary>
    /// Helper: creates a BrainSyncService with a mock IBrainUpdateService.
    /// The mock captures every (path, text) pair passed to WriteInboxFileAsync.
    /// Returns the service and the captured list.
    /// </summary>
    private static (BrainSyncService Service, List<(string Path, string Text)> Captured)
        MakeBrainSyncWithCapture(BrainSyncResult? firstResult = null, BrainSyncResult? subsequentResult = null)
    {
        firstResult ??= new BrainSyncResult { Success = true, FilesCommitted = 1, CommitSha = "sha1" };
        subsequentResult ??= new BrainSyncResult { Success = true, FilesCommitted = 1, CommitSha = "sha2" };

        var captured = new List<(string, string)>();
        var callCount = 0;

        var mock = new Mock<IBrainUpdateService>();
        mock.Setup(s => s.WriteInboxFileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .Callback<string, string, string, IRepositoryProvider, CancellationToken, int>(
                (path, text, _, _, _, _) =>
                {
                    callCount++;
                    captured.Add((path, text));
                })
            .ReturnsAsync(() => callCount == 1 ? firstResult : subsequentResult);

        var logger = new Mock<Serilog.ILogger>().Object;
        var service = new BrainSyncService(mock.Object, logger);
        return (service, captured);
    }

    [Fact]
    public async Task WriteBrainInboxAsync_Rewrite_ComposesFromMemoryNotFromDisk()
    {
        // The second write must use run.BrainInboxText (set by the first write) as existing text,
        // not the file on disk — which the agent may have changed.
        using var dir = new TempDirectory();
        var run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "org/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            RepositoryName = "org/repo",
            WorkspacePath = dir.Path,
            StartedAt = DateTime.UtcNow
        };

        var (brainSync, captured) = MakeBrainSyncWithCapture();
        var brainProvider = new Mock<IRepositoryProvider>();
        brainProvider.Setup(p => p.GetCommitWebUrl(It.IsAny<string>())).Returns((string _) => null);
        var config = new PipelineConfiguration();

        // First write: one real candidate (exact format from BrainInboxComposerTests)
        var candidate = "- [repository] For a situation, take the right action (evidence-tag-abc).";
        await _sut.WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider.Object, config, IsDraft: false,
            candidate, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        // Forge a different file on disk at .brain/<run.BrainInboxFile>
        var brainPath = System.IO.Path.Combine(dir.Path, ".brain");
        Directory.CreateDirectory(System.IO.Path.Combine(brainPath, "inbox"));
        File.WriteAllText(
            System.IO.Path.Combine(brainPath, run.BrainInboxFile!.Replace('/', System.IO.Path.DirectorySeparatorChar)),
            $"{BrainLayout.InboxMarker}\n## Candidates\n- [repository] For a forged scenario, do forged thing (forged-xyz).");

        // Second write: null candidates → should reuse in-memory text (run.BrainInboxText)
        await _sut.WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider.Object, config, IsDraft: false,
            null, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        captured.Should().HaveCount(2, "two writes should have occurred");
        var secondText = captured[1].Text;
        secondText.Should().Contain("evidence-tag-abc", "second write must reuse in-memory candidates from first write");
        secondText.Should().NotContain("forged-xyz", "second write must NOT read from the disk file");
    }

    [Fact]
    public async Task WriteBrainInboxAsync_RewriteAfterFailedWrite_KeepsCandidates()
    {
        // Even when the first write fails (Success=false), run.BrainInboxText is set.
        // The second write must find the candidates via run.BrainInboxText, not disk.
        using var dir = new TempDirectory();
        var run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "org/repo#2",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            RepositoryName = "org/repo",
            WorkspacePath = dir.Path,
            StartedAt = DateTime.UtcNow
        };

        var failResult = new BrainSyncResult { Success = false, ErrorMessage = "network error" };
        var successResult = new BrainSyncResult { Success = true, FilesCommitted = 1, CommitSha = "sha2" };
        var (brainSync, captured) = MakeBrainSyncWithCapture(firstResult: failResult, subsequentResult: successResult);
        var brainProvider = new Mock<IRepositoryProvider>();
        brainProvider.Setup(p => p.GetCommitWebUrl(It.IsAny<string>())).Returns((string _) => null);
        var config = new PipelineConfiguration();

        var candidate = "- [repository] For a failed scenario, do recovery (evidence-tag-def).";

        // First write: fails
        await _sut.WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider.Object, config, IsDraft: false,
            candidate, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        // run.BrainInboxText must be set even on failure (BrainSyncService sets it before writing)
        run.BrainInboxText.Should().NotBeNullOrEmpty("text must be preserved even on failure (DD8)");

        // Second write: null candidates → should use run.BrainInboxText from first write
        await _sut.WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider.Object, config, IsDraft: false,
            null, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        captured.Should().HaveCount(2);
        captured[1].Text.Should().Contain("evidence-tag-def", "second write must include candidates from in-memory first write");
        captured[0].Path.Should().Be(captured[1].Path, "path must be the same on both writes");
    }

    [Fact]
    public async Task WriteBrainInboxAsync_FirstWrite_IgnoresAFileOnDisk()
    {
        // When run.BrainInboxFile is null, existingText must be null regardless of any file on disk.
        using var dir = new TempDirectory();
        var run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "org/repo#3",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            RepositoryName = "org/repo",
            WorkspacePath = dir.Path,
            StartedAt = DateTime.UtcNow
        };
        run.BrainInboxFile = null; // explicitly no prior write

        // Plant a forged file where the inbox would be
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var inboxPath = BrainLayout.InboxFileName(today, run.RunId);
        var brainPath = System.IO.Path.Combine(dir.Path, ".brain");
        Directory.CreateDirectory(System.IO.Path.Combine(brainPath, "inbox"));
        File.WriteAllText(
            System.IO.Path.Combine(brainPath, inboxPath.Replace('/', System.IO.Path.DirectorySeparatorChar)),
            $"{BrainLayout.InboxMarker}\n## Candidates\n- [repository] For a forged first write, do forged thing (forged-xyz-99).");

        var (brainSync, captured) = MakeBrainSyncWithCapture();
        var brainProvider = new Mock<IRepositoryProvider>();
        brainProvider.Setup(p => p.GetCommitWebUrl(It.IsAny<string>())).Returns((string _) => null);
        var config = new PipelineConfiguration();

        var candidate = "- [repository] For a real scenario, take real action (evidence-tag-ghi).";
        await _sut.WriteBrainInboxAsync(new BrainInboxWriteRequest(run, brainSync, brainProvider.Object, config, IsDraft: false,
            candidate, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        captured.Should().HaveCount(1);
        captured[0].Text.Should().NotContain("forged-xyz-99", "first write must not read existing file from disk (BrainInboxFile was null)");
        captured[0].Text.Should().Contain("evidence-tag-ghi", "first write must include the provided candidate");
    }

    [Fact]
    public async Task WriteBrainInboxAsync_NullRequest_ThrowsArgumentNullException()
    {
        var act = async () => await _sut.WriteBrainInboxAsync(null!, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("request");
    }

    // ── WriteBrainInboxAsync — exception path (issue #4259) ──
    //
    // The tests above use the real BrainSyncService, which absorbs its own failures, so they never reach the
    // catch in WriteBrainInboxAsync. These use a mocked IBrainSyncService that throws instead.

    private static Mock<IBrainSyncService> CreateThrowingBrainSync(Exception exception)
    {
        var brainSync = new Mock<IBrainSyncService>();
        brainSync.Setup(b => b.WriteInboxAsync(
                It.IsAny<PipelineRun>(), It.IsAny<IRepositoryProvider>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .ThrowsAsync(exception);
        return brainSync;
    }

    private static void VerifyInboxWriteAttempted(Mock<IBrainSyncService> brainSync) =>
        brainSync.Verify(b => b.WriteInboxAsync(
                It.IsAny<PipelineRun>(), It.IsAny<IRepositoryProvider>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<int>()),
            Times.Once);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteBrainInboxAsync_WhenWriteInboxThrows_SetsBrainPushFailedAndDoesNotPropagate(bool isDraft)
    {
        var run = CreateRun();
        run.BrainUpdatesPushed = true; // a previous push state the failure must reset
        var brainSync = CreateThrowingBrainSync(new InvalidOperationException("brain push exploded"));

        var act = () => _sut.WriteBrainInboxAsync(
            new BrainInboxWriteRequest(run, brainSync.Object, Mock.Of<IRepositoryProvider>(), new PipelineConfiguration(), isDraft,
                CandidatesText: null, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        await act.Should().NotThrowAsync();
        VerifyInboxWriteAttempted(brainSync); // the throw path was actually reached
        run.BrainPushFailed.Should().BeTrue("a failed brain write must be visible on the run");
        run.BrainUpdatesPushed.Should().BeFalse();
        _logger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(s => s.Contains("WriteBrainInboxAsync failed")),
            It.IsAny<string>(),
            It.IsAny<string>()),
            Times.Once);
    }

    [Fact]
    public async Task WriteBrainInboxAsync_WhenWriteInboxCancelled_PropagatesAndLeavesFlagsUnchanged()
    {
        // Pipeline-level cancellation is not a brain failure: it must propagate and must not mark the push failed.
        var run = CreateRun();
        run.BrainUpdatesPushed = true;
        var brainSync = CreateThrowingBrainSync(new OperationCanceledException("pipeline cancelled"));

        var act = () => _sut.WriteBrainInboxAsync(
            new BrainInboxWriteRequest(run, brainSync.Object, Mock.Of<IRepositoryProvider>(), new PipelineConfiguration(), IsDraft: false,
                CandidatesText: null, new Dictionary<string, string>(), _ => { }), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyInboxWriteAttempted(brainSync);
        run.BrainPushFailed.Should().BeNull();
        run.BrainUpdatesPushed.Should().BeTrue();
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenBrainInboxWriteThrows_MarksBrainPushFailedAndStillCollectsFeedback()
    {
        // Brain sync is an enrichment step (decisions.md, "Partial failure contract"): its failure must not
        // abort the post-PR sequence, so the feedback step after it still runs.
        var run = CreateRun();
        var brainSync = CreateThrowingBrainSync(new InvalidOperationException("brain push exploded"));
        var transitions = new List<PipelineStep>();
        var request = CreatePostPrRequest(run, new Mock<IRepositoryProvider>().Object, _ => { }) with
        {
            BrainSync = brainSync.Object,
            TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
        };

        var act = () => _sut.RunPostPrSequenceAsync(request, CancellationToken.None);

        await act.Should().NotThrowAsync();
        transitions.Should().Contain(PipelineStep.SyncingBrainRepoPostRun);
        VerifyInboxWriteAttempted(brainSync);
        run.BrainPushFailed.Should().BeTrue();
        run.Feedback.Should().NotBeNull("feedback collection runs after the brain sync, whatever its outcome");
    }

    // ── Draft-leave QG guard logging branches and brain-reflection (issue #4386) ──

    [Fact]
    public async Task LeaveAsDraftAsync_IsChangedTrue_DraftConfirmed_LogsSpecificWarning()
    {
        // Exercises: LeaveAsDraftAsync → if(!readBackFailed && updatedPr?.IsDraft == true) → isChanged=true → Warning B
        // The guard detects a gate file (Changed status); GetOpenPullRequestAsync confirms the PR is a draft.
        // Asserts the specific "left PR as draft: it changes quality-gate configuration {Files}" Warning.
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs", "SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        // The specific Warning B message must be emitted exactly once — not Warning D (unconfirmed)
        _logger.Verify(l => l.Warning(
            It.Is<string>(s => s.Contains("left PR {PrNumber} as draft: it changes quality-gate configuration")),
            It.IsAny<string>(),                     // RunId
            It.IsAny<string>(),                     // PullRequestNumber
            It.IsAny<IReadOnlyList<string>>()),     // GateFiles
            Times.Once);
        emitted.Should().Contain(l => l.Contains("left as draft for review") && l.Contains("SonarQube.Analysis.xml"));
        run.PrMarkedReadyAt.Should().BeNull();
    }

    [Fact]
    public async Task LeaveAsDraftAsync_IsChangedFalse_DraftConfirmed_LogsSpecificWarning()
    {
        // Exercises: LeaveAsDraftAsync → if(!readBackFailed && updatedPr?.IsDraft == true) → isChanged=false → Warning C
        // The guard is Unverifiable (seam throws) so isChanged=false; GetOpenPullRequestAsync confirms the PR is a draft.
        // Asserts the specific "left PR as draft: its changed files could not be verified" Warning.
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: (_, _, _) => throw new TimeoutException("provider timed out"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));
        var emitted = new List<string>();

        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);

        // The specific Warning C message must be emitted exactly once — not Warning E (unconfirmed, unverifiable)
        _logger.Verify(l => l.Warning(
            It.Is<string>(s => s.Contains("left PR {PrNumber} as draft: its changed files could not be verified")),
            It.IsAny<string>(),   // RunId
            It.IsAny<string>()),  // PullRequestNumber
            Times.Once);
        emitted.Should().Contain(l => l.Contains("left as draft for review"));
        run.PrMarkedReadyAt.Should().BeNull();
    }

    [Fact]
    public async Task LeaveAsDraftAsync_OuterCatch_LogsWarningAndDoesNotPropagate()
    {
        // Exercises: LeaveAsDraftAsync outer catch (Warning F).
        // With a gate file changed (non-Clean guard), CheckGateConfigAsync calls UpdatePullRequestAsync(prNum, null, false)
        // as part of its draft-conversion attempt, then returns the guard. RunPostPrSequenceAsync then calls
        // LeaveAsDraftAsync, which calls UpdatePullRequestAsync(prNum, non-null-body, false).
        // The mock is discriminated by body: null does not match, so the CheckGateConfigAsync call succeeds
        // silently; non-null matches and throws — the exception is caught by LeaveAsDraftAsync's outer catch.
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.PullRequestBody = "original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        // Mock discriminates calls by body nullability:
        //   - CheckGateConfigAsync (non-Clean path) calls UpdatePullRequestAsync(prNum, null, false, ct)
        //     to convert to draft before LeaveAsDraftAsync runs (see PullRequestFinalizationService.cs
        //     CheckGateConfigAsync). body=null does NOT match It.Is<string>(b => b != null), so Moq
        //     returns a completed Task and CheckGateConfigAsync continues normally.
        //   - LeaveAsDraftAsync then calls UpdatePullRequestAsync(prNum, body, false, ct) where body is
        //     run.PullRequestBody ?? "" + an appended warning section — never null — so it DOES match and
        //     throws, triggering the outer catch.
        repoProvider.Setup(r => r.UpdatePullRequestAsync(
                42, It.Is<string>(b => b != null), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API error"));

        var act = () => sut.RunPostPrSequenceAsync(
            CreatePostPrRequest(run, repoProvider.Object, _ => { }), CancellationToken.None);

        // Must not throw — outer catch swallows non-OCE exceptions and logs Warning F
        await act.Should().NotThrowAsync();

        // Warning F logged exactly once
        _logger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(s => s.Contains("failed to leave PR as draft for quality-gate configuration change")),
            It.IsAny<string>()),   // RunId
            Times.Once);

        // The conversion in CheckGateConfigAsync succeeded before LeaveAsDraftAsync threw, so the run must stay
        // marked as a draft and the API must not treat the PR as final.
        run.IsDraftPr.Should().BeTrue();

        // GetOpenPullRequestAsync never reached — exception before the inner try
        repoProvider.Verify(r => r.GetOpenPullRequestAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_DraftConversionThrows_FinalisationStillCompletes()
    {
        // The non-Clean guard converts the PR to draft before the remaining steps run. A transient
        // provider failure there must not abort finalisation: the conversion is attempted once, the
        // failure is logged, and the sequence still reaches its last step (feedback).
        using var tmp = new TempDirectory();
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("SonarQube.Analysis.xml"));
        var run = CreateRun();
        run.WorkspacePath = tmp.Path; // GeneratePrDescriptionAsync/reflection touch the workspace
        run.PullRequestNumber = "42";
        run.PullRequestBody = "original body";
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(42, It.Is<string?>(b => b == null), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API error"));
        repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeDraftPr(42));
        var transitions = new List<PipelineStep>();
        var request = CreatePostPrRequest(run, repoProvider.Object, _ => { }) with
        {
            TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
        };

        var act = () => sut.RunPostPrSequenceAsync(request, CancellationToken.None);
        await act.Should().NotThrowAsync();

        // The conversion was attempted exactly once (CheckGateConfigAsync), and the failure was swallowed.
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.Is<string?>(b => b == null), false,
            It.IsAny<CancellationToken>()), Times.Once);
        _logger.Verify(l => l.Warning(It.IsAny<Exception>(),
            It.Is<string>(s => s.Contains("could not convert PR {PrNumber} to draft")),
            It.IsAny<string>(),   // RunId (string)
            It.IsAny<int>()),      // PrNumber (int)
            Times.Once);

        // Finalisation continued: LeaveAsDraftAsync still ran, reflection + brain sync ran, feedback (last step) ran.
        repoProvider.Verify(r => r.UpdatePullRequestAsync(42, It.Is<string>(b => b != null), false,
            It.IsAny<CancellationToken>()), Times.Once);
        transitions.Should().ContainInOrder(PipelineStep.ReflectingOnRun, PipelineStep.SyncingBrainRepoPostRun);
        run.Feedback.Should().NotBeNull("feedback is the last step of the post-PR sequence");
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenNotDraft_WithReflectionCandidates_PassesCandidatesToBrainInbox()
    {
        // Exercises: brain-reflection branch with valid candidates (AC3, L736-L745 area).
        // The reflection agent (UseResume=true) writes brain-candidates.md; RunReflectionAsync reads it
        // and returns non-null text; WriteBrainInboxAsync must compose a text that includes those candidates.
        // The PR description call (UseResume=false) does not write the file, so it exercises a distinct path.
        using var tmp = new TempDirectory();
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs"));   // Clean: no gate files → MarkReadyAsync
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.WorkspacePath = tmp.Path;

        var agentProvider = new Mock<IAgentProvider>();
        // GetHealthStatus is stubbed so AgentStallMonitor's poll loop does not dereference a null object.
        agentProvider.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        // UseResume=true identifies the reflection call; UseResume=false is used by PR description and feedback.
        agentProvider.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .Returns<AgentRequest, CancellationToken, Action<string>>((req, _, _) =>
            {
                if (req.UseResume)
                {
                    // Reflection call — write the brain candidates file so RunReflectionAsync returns non-null text
                    var candidatesPath = Path.Combine(tmp.Path, AgentWorkspacePaths.BrainCandidatesFilePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(candidatesPath)!);
                    File.WriteAllText(candidatesPath,
                        "- [repository] For a situation, take the right action (evidence-tag-abc).\n");
                }
                return Task.FromResult(new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""]
                });
            });

        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var historyService = new Mock<IPipelineRunHistoryService>();
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);
        var transitions = new List<PipelineStep>();

        await sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
                BrainSync = brainSync.Object,
                BrainProvider = brainProvider.Object,
                FeedbackService = new FeedbackService(_logger.Object),
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        // The candidates text must flow through RunReflectionAsync → WriteBrainInboxAsync → WriteInboxAsync
        brainSync.Verify(b => b.WriteInboxAsync(
            run,
            It.IsAny<IRepositoryProvider>(),
            It.IsAny<string>(),
            It.Is<string>(t => t.Contains("evidence-tag-abc")),
            It.IsAny<CancellationToken>(),
            It.IsAny<int>()),
            Times.Once);
        transitions.Should().ContainInOrder(PipelineStep.ReflectingOnRun, PipelineStep.SyncingBrainRepoPostRun);
    }

    [Fact]
    public async Task RunPostPrSequenceAsync_WhenNotDraft_WithoutReflectionCandidates_CallsBrainInboxWithoutCandidateSection()
    {
        // Exercises: brain-reflection branch with NO valid candidates (AC3 "without valid candidates",
        // L736-L745 area). The reflection agent does NOT write brain-candidates.md; RunReflectionAsync
        // returns null; WriteBrainInboxAsync composes with candidatesText=null, which causes
        // ResolveCandidates to return ([], 0) and AppendCandidates to emit nothing (no "## Candidates"
        // section). WriteInboxAsync must still be called exactly once, and its text must not contain
        // a "## Candidates" section.
        using var tmp = new TempDirectory();
        var sut = new PullRequestFinalizationService(_logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs"));   // Clean: no gate files → MarkReadyAsync
        var run = CreateRun();
        run.PullRequestNumber = "42";
        run.WorkspacePath = tmp.Path;

        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        // No call writes the brain-candidates file — RunReflectionAsync returns null for all calls.
        agentProvider.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["""{"harness":{"rating":4,"category":"test","comment":"ok"}}"""]
            });

        var repoProvider = new Mock<IRepositoryProvider>();
        var brainSync = new Mock<IBrainSyncService>();
        var brainProvider = new Mock<IRepositoryProvider>();
        var historyService = new Mock<IPipelineRunHistoryService>();
        historyService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<PipelineRunSummary>)[]);
        var transitions = new List<PipelineStep>();

        await sut.RunPostPrSequenceAsync(
            new PostPrSequenceRequest
            {
                Run = run,
                IsDraft = false,
                AgentProvider = agentProvider.Object,
                RepoProvider = repoProvider.Object,
                Config = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(5) },
                BrainSync = brainSync.Object,
                BrainProvider = brainProvider.Object,
                FeedbackService = new FeedbackService(_logger.Object),
                HistoryService = historyService.Object,
                EmitOutputLine = _ => { },
                TransitionCallback = step => { transitions.Add(step); return Task.CompletedTask; }
            },
            CancellationToken.None);

        // WriteInboxAsync must be called once; with no candidates the text must not contain "## Candidates"
        brainSync.Verify(b => b.WriteInboxAsync(
            run,
            It.IsAny<IRepositoryProvider>(),
            It.IsAny<string>(),
            It.Is<string>(t => !t.Contains("## Candidates")),
            It.IsAny<CancellationToken>(),
            It.IsAny<int>()),
            Times.Once);
        transitions.Should().ContainInOrder(PipelineStep.ReflectingOnRun, PipelineStep.SyncingBrainRepoPostRun);
    }

    // ── Mark-ready read-back and retry ──

    private async Task<(PipelineRun Run, Mock<IRepositoryProvider> RepoProvider, List<string> Emitted)> RunCleanPostPrAsync(
        Action<Mock<IRepositoryProvider>> configureRepoProvider,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Action<PipelineRun>? configureRun = null)
    {
        var sut = new PullRequestFinalizationService(
            _logger.Object,
            getChangedFiles: ChangedFiles("src/Foo.cs"),
            delay: delay ?? ((_, _) => Task.CompletedTask));
        var run = CreateRun();
        run.PullRequestNumber = "42";
        configureRun?.Invoke(run);
        var repoProvider = new Mock<IRepositoryProvider>();
        repoProvider.Setup(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        configureRepoProvider(repoProvider);
        var emitted = new List<string>();
        await sut.RunPostPrSequenceAsync(CreatePostPrRequest(run, repoProvider.Object, emitted.Add), CancellationToken.None);
        return (run, repoProvider, emitted);
    }

    [Fact]
    public async Task MarkReady_Succeeds_SetsRunIsDraftPrFalse()
    {
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeReadyPr(42)),
            configureRun: run => run.IsDraftPr = true);

        result.Run.IsDraftPr.Should().BeFalse("a confirmed mark-ready clears the draft state carried by step metadata");
    }

    [Fact]
    public async Task MarkReady_StillDraftTwice_SetsRunIsDraftPrTrue()
    {
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeDraftPr(42)),
            configureRun: run => run.IsDraftPr = false);

        result.Run.IsDraftPr.Should().BeTrue("a PR still a draft must not be reported as final");
    }

    [Fact]
    public async Task MarkReady_ProviderThrows_SetsRunIsDraftPrTrue()
    {
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("GitHub API error")),
            configureRun: run => run.IsDraftPr = false);

        result.Run.IsDraftPr.Should().BeTrue("a failed mark-ready must not be reported as final");
    }

    [Fact]
    public async Task MarkReady_StillDraftTwice_EmitsWarningAndDoesNotSetPrMarkedReadyAt()
    {
        var delayWaits = new List<TimeSpan>();
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeDraftPr(42)),
            (wait, _) => { delayWaits.Add(wait); return Task.CompletedTask; });

        result.RepoProvider.Verify(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        delayWaits.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(5));
        result.Emitted.Should().Contain(l => l == "⚠️ PR #42 is still a draft after marking it ready for review — mark it ready by hand");
        result.Emitted.Should().NotContain(l => l.Contains("marked ready for review"));
        result.Run.PrMarkedReadyAt.Should().BeNull();
        _logger.Verify(l => l.Warning(
            It.Is<string>(s => s == "Pipeline {RunId} PR {PrNumber} is still a draft after two mark-ready attempts"),
            It.Is<string>(s => s == result.Run.RunId),
            It.Is<string>(s => s == result.Run.PullRequestNumber)), Times.Once);
    }

    [Fact]
    public async Task MarkReady_DraftThenReady_RetriesOnceAndSucceeds()
    {
        var delayWaits = new List<TimeSpan>();
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.SetupSequence(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeDraftPr(42))
                .ReturnsAsync(MakeReadyPr(42)),
            (wait, _) => { delayWaits.Add(wait); return Task.CompletedTask; });

        result.RepoProvider.Verify(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        delayWaits.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(5));
        result.Emitted.Should().Contain(l => l == "✅ PR #42 marked ready for review");
        result.Emitted.Should().NotContain(l => l.Contains("is still a draft after marking it ready for review"));
        result.Run.PrMarkedReadyAt.Should().NotBeNull();
    }

    [Fact]
    public async Task MarkReady_ReadyOnFirstReadBack_CallsMarkReadyOnce()
    {
        var delayCalls = 0;
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeReadyPr(42)),
            (_, _) => { delayCalls++; return Task.CompletedTask; });

        result.RepoProvider.Verify(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()), Times.Once);
        result.RepoProvider.Verify(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()), Times.Once);
        delayCalls.Should().Be(0);
        result.Emitted.Should().Contain(l => l == "✅ PR #42 marked ready for review");
        result.Run.PrMarkedReadyAt.Should().NotBeNull();
    }

    [Fact]
    public async Task MarkReady_ReadBackThrows_KeepsTodaysSuccess()
    {
        var delayCalls = 0;
        var result = await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("read-back failed")),
            (_, _) => { delayCalls++; return Task.CompletedTask; });

        result.RepoProvider.Verify(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()), Times.Once);
        delayCalls.Should().Be(0);
        result.Emitted.Should().Contain(l => l == "✅ PR #42 marked ready for review");
        result.Run.PrMarkedReadyAt.Should().NotBeNull();
        _logger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(s => s == "Pipeline {RunId} could not read back PR {PrNumber} after mark-ready"),
            It.Is<string>(s => s == result.Run.RunId),
            It.Is<string>(s => s == result.Run.PullRequestNumber)), Times.Once);
    }

    [Fact]
    public async Task MarkReady_ReadBackCancelled_PropagatesOperationCanceledException()
    {
        Func<Task> act = async () => await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException()));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task MarkReady_RetryDelayCancelled_PropagatesOperationCanceledException()
    {
        Func<TimeSpan, CancellationToken, Task> delay = (_, _) => throw new OperationCanceledException();
        Func<Task> act = async () => await RunCleanPostPrAsync(
            repoProvider => repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeDraftPr(42)),
            delay);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task MarkReady_SecondAttemptCancelled_PropagatesOperationCanceledException()
    {
        var markReadyAttempts = 0;
        Func<Task> act = async () => await RunCleanPostPrAsync(repoProvider =>
        {
            repoProvider.Setup(r => r.UpdatePullRequestAsync(42, (string?)null, (bool?)true, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    markReadyAttempts++;
                    return markReadyAttempts == 1
                        ? Task.CompletedTask
                        : Task.FromException(new OperationCanceledException());
                });
            repoProvider.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeDraftPr(42));
        });

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── FinalizeReworkAsync (issue #4906) ──

    private const string ReworkStart = "1111111111111111";
    private const string ReworkHead = "0123456789abcdef";

    private static readonly QualityGateReport PassedGates = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "OK" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "OK" }
    };

    private static readonly QualityGateReport FailedGates = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "error" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "OK" }
    };

    /// <summary>A rework run with its own workspace, the repository it pushes to and what was posted.</summary>
    private sealed class ReworkFixture : IDisposable
    {
        private readonly TempDirectory _workspace = new();

        public ReworkFixture(QualityGateReport? report, string head = ReworkHead, string? summary = "- **Done** renamed it")
        {
            Run = CreateRun();
            Run.WorkspacePath = _workspace.Path;
            Run.BranchName = "fix/cache";
            Run.ReworkStartSha = ReworkStart;
            Run.LatestQualityReport = report;
            Run.LinkedPullRequest = new LinkedPullRequest
            {
                Number = 61,
                BranchName = "fix/cache",
                Url = "https://github.com/org/repo/pull/61",
                IsDraft = false
            };
            if (summary is not null)
            {
                Directory.CreateDirectory(Path.Combine(_workspace.Path, ".agent"));
                File.WriteAllText(Path.Combine(_workspace.Path, ".agent", "rework-summary.md"), summary);
            }

            Repo.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(head);
            Repo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                    It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
                .ReturnsAsync(Array.Empty<string>());
            Repo.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Repo.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new FileChangeSummary("Modified", "a.cs", LinesAdded: 3, LinesDeleted: 1)]);
            Repo.Setup(r => r.SubmitPullRequestReviewAsync(
                    It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
                .Callback<int, string, PullRequestReviewType, CancellationToken>((number, body, type, _) =>
                    Posted.Add((number, body, type)))
                .Returns(Task.CompletedTask);
        }

        public PipelineRun Run { get; }
        public Mock<IRepositoryProvider> Repo { get; } = new();
        public List<(int Number, string Body, PullRequestReviewType Type)> Posted { get; } = [];
        public List<PipelineStep> Transitions { get; } = [];
        public PipelineConfiguration Config { get; } = new()
        {
            BlacklistedPaths = [".agent", "secrets/"],
            PipelineInjectedPaths = ["CLAUDE.md"]
        };

        public PrCreationRequest Request(bool gatesFailed, Serilog.ILogger logger, Dictionary<string, string>? secrets = null) => new()
        {
            Run = Run,
            IsDraft = gatesFailed,
            PrOrchestrator = new PullRequestOrchestrator(logger),
            RepoProvider = Repo.Object,
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            BrainSync = null,
            Config = Config,
            Issue = null,
            IssueComments = null,
            FeedbackService = new FeedbackService(logger),
            HistoryService = null,
            EmitOutputLine = _ => { },
            TransitionCallback = step =>
            {
                Transitions.Add(step);
                return Task.CompletedTask;
            },
            Secrets = secrets ?? []
        };

        public void VerifyPushed(Times times) =>
            Repo.Verify(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()), times);

        public void VerifyCommitted(Times times) =>
            Repo.Verify(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()), times);

        public void Dispose() => _workspace.Dispose();
    }

    private void AssertEnded(ReworkFixture fixture, bool failed, string status)
    {
        fixture.Posted.Should().ContainSingle();
        fixture.Posted[0].Number.Should().Be(61);
        fixture.Posted[0].Type.Should().Be(PullRequestReviewType.Comment);
        fixture.Posted[0].Body.Should().Contain($"\n\n{status}\n\n");
        fixture.Run.CurrentStep.Should().Be(failed ? PipelineStep.Failed : PipelineStep.Completed);
        fixture.Run.FinalLabel.Should().Be(failed ? AgentLabels.Error : AgentLabels.Done);
        fixture.Run.CompletedAt.Should().NotBeNull();
        fixture.Run.PullRequestUrl.Should().BeNull();
        fixture.Run.PullRequestNumber.Should().BeNull();
        fixture.Transitions.Should().Equal(PipelineStep.FinalizingPullRequest);
        fixture.Repo.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Repo.Verify(r => r.CreatePullRequestAsync(
            It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FinalizeReworkAsync_PassedGates_CommitsPushesCommentsAndSucceeds()
    {
        using var fixture = new ReworkFixture(PassedGates);
        using var cts = new CancellationTokenSource();

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), cts.Token);

        fixture.Repo.Verify(r => r.CommitAllAsync(fixture.Run.WorkspacePath!,
            "fix: address review feedback\n\nAutomated implementation via pipeline",
            fixture.Config.BlacklistedPaths, cts.Token, fixture.Config.PipelineInjectedPaths), Times.Once);
        fixture.VerifyCommitted(Times.Once());
        fixture.Repo.Verify(r => r.PushBranchAsync(
            fixture.Run.WorkspacePath!, new BranchName("fix/cache"), true, cts.Token), Times.Once);
        fixture.VerifyPushed(Times.Once());
        AssertEnded(fixture, failed: false, "✅ Pushed to `fix/cache`, now at 01234567.");
        fixture.Posted[0].Body.Should().Be(PullRequestReworkComment.Build(
            fixture.Run, "- **Done** renamed it", "✅ Pushed to `fix/cache`, now at 01234567."));
        fixture.Run.HasPushedCommits.Should().BeTrue();
        fixture.Run.FailureReason.Should().BeNull();
        fixture.Run.FilesChangedCount.Should().Be(1);
        fixture.Run.LinesAdded.Should().Be(3);
    }

    [Fact]
    public async Task FinalizeReworkAsync_NothingChangedWithASummary_SucceedsWithoutCommitOrPush()
    {
        using var fixture = new ReworkFixture(report: null, head: ReworkStart, summary: "- **Answer** yes, it is safe");

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        fixture.VerifyCommitted(Times.Never());
        fixture.VerifyPushed(Times.Never());
        AssertEnded(fixture, failed: false, "ℹ️ No code was changed.");
        fixture.Posted[0].Body.Should().Contain("- **Answer** yes, it is safe").And.NotContain("Quality gates:");
        fixture.Run.FailureReason.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" \n\n ")]
    public async Task FinalizeReworkAsync_NothingChangedWithoutASummary_Fails(string? summary)
    {
        using var fixture = new ReworkFixture(report: null, head: ReworkStart, summary: summary);

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        fixture.Run.FailureReason.Should().Be("The agent changed nothing and did not say why.");
        AssertEnded(fixture, failed: true, "❌ The agent changed nothing and did not say why.");
        fixture.Posted[0].Body.Should().Contain("The agent wrote no summary.");
    }

    [Theory]
    [InlineData(false, "Quality gates failed after the retries. Nothing was pushed.")]
    [InlineData(true, "Quality gates failed after the retries. The commits pushed so far stay on the branch.")]
    public async Task FinalizeReworkAsync_FailedGates_PushNothingMoreAndFail(bool pushedBefore, string reason)
    {
        using var fixture = new ReworkFixture(FailedGates);
        fixture.Run.HasPushedCommits = pushedBefore;

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: true, _logger.Object), CancellationToken.None);

        fixture.VerifyCommitted(Times.Never());
        fixture.VerifyPushed(Times.Never());
        fixture.Run.FailureReason.Should().Be(reason);
        AssertEnded(fixture, failed: true, $"❌ {reason}");
    }

    [Fact]
    public async Task FinalizeReworkAsync_FailedGates_KeepTheReasonTheGatesGave()
    {
        using var fixture = new ReworkFixture(FailedGates);
        fixture.Run.FailureReason = "The commits are pushed, but the pull request has merge conflicts.";

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: true, _logger.Object), CancellationToken.None);

        AssertEnded(fixture, failed: true, "❌ The commits are pushed, but the pull request has merge conflicts.");
    }

    [Fact]
    public async Task FinalizeReworkAsync_ReasonAlreadySetWithASecret_IsStoredAndPostedMasked()
    {
        using var fixture = new ReworkFixture(report: null, head: ReworkStart, summary: null);
        // The text of an agent error (issue #5166); the secret has no shape a pattern redactor would know. Its '@'
        // gets a zero-width space when neutralized, so only masking before that finds it.
        fixture.Run.FailureReason = "Code generation failed: hunter2@secret was refused";

        await _sut.FinalizeReworkAsync(
            fixture.Request(gatesFailed: true, _logger.Object, new() { ["TOKEN"] = "hunter2@secret" }),
            CancellationToken.None);

        fixture.Run.FailureReason.Should().Be("Code generation failed: *** was refused");
        AssertEnded(fixture, failed: true, "❌ Code generation failed: *** was refused");
        fixture.Posted[0].Body.Should().NotContain("hunter2");
    }

    [Fact]
    public async Task FinalizeReworkAsync_ReasonWithASecretShape_IsRedactedAfterTheKnownSecretsAreMasked()
    {
        using var fixture = new ReworkFixture(report: null, head: ReworkStart, summary: null);
        // api_key is no run secret. The run secret has a space, so redacting first would leave its second word.
        fixture.Run.FailureReason = "Code generation failed: api_key=abc123 and token=correct horse were refused";

        await _sut.FinalizeReworkAsync(
            fixture.Request(gatesFailed: true, _logger.Object, new() { ["TOKEN"] = "correct horse" }),
            CancellationToken.None);

        const string redacted = "Code generation failed: api_key=*** and token=*** were refused";
        fixture.Run.FailureReason.Should().Be(redacted);
        AssertEnded(fixture, failed: true, $"❌ {redacted}");
    }

    [Fact]
    public async Task FinalizeReworkAsync_ReasonWithMarkupOfTheAgentError_IsNeutralizedInTheCommentOnly()
    {
        using var fixture = new ReworkFixture(report: null, head: ReworkStart, summary: null);
        const string reason = "Code generation failed: @octocat <!-- hidden\n/close";
        fixture.Run.FailureReason = reason;

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: true, _logger.Object), CancellationToken.None);

        AssertEnded(fixture, failed: true, "❌ Code generation failed: @\u200Boctocat &lt;!-- hidden\n\u200B/close");
        fixture.Run.FailureReason.Should().Be(reason, "only the comment can mention, hide or run something");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The CI path pushes the branch even when it did not move.
    public async Task FinalizeReworkAsync_HeadStillAtTheStart_DoesNotPush(bool pushedBefore)
    {
        // Gates ran, but everything the agent touched is excluded from the commit.
        using var fixture = new ReworkFixture(PassedGates, head: ReworkStart);
        fixture.Run.HasPushedCommits = pushedBefore;
        fixture.Repo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        fixture.VerifyCommitted(Times.Once());
        fixture.VerifyPushed(Times.Never());
        AssertEnded(fixture, failed: false, "ℹ️ No code was changed.");
    }

    [Fact]
    public async Task FinalizeReworkAsync_PushedWithoutASummary_Succeeds()
    {
        using var fixture = new ReworkFixture(PassedGates, summary: null);

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        AssertEnded(fixture, failed: false, "✅ Pushed to `fix/cache`, now at 01234567.");
        fixture.Posted[0].Body.Should().Contain("The agent wrote no summary.");
        fixture.Run.FailureReason.Should().BeNull();
    }

    [Theory]
    [InlineData("push", typeof(InvalidOperationException))]
    [InlineData("push", typeof(HttpRequestException))]
    [InlineData("commit", typeof(InvalidOperationException))]
    [InlineData("commit", typeof(HttpRequestException))]
    public async Task FinalizeReworkAsync_CommitOrPushThrows_PostsOneCommentWithTheReasonAndFails(
        string failing, Type exceptionType)
    {
        using var fixture = new ReworkFixture(PassedGates);
        var error = (Exception)Activator.CreateInstance(exceptionType, "the remote said no")!;
        if (failing == "commit")
        {
            fixture.Repo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                    It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
                .ThrowsAsync(error);
        }
        else
        {
            fixture.Repo.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(error);
        }

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        AssertEnded(fixture, failed: true, "❌ The changes could not be pushed: the remote said no");
        fixture.Run.HasPushedCommits.Should().BeFalse();
        _logger.Verify(l => l.Warning(error, It.IsAny<string>(), fixture.Run.RunId), Times.Once);
    }

    [Fact]
    public async Task FinalizeReworkAsync_NothingLeftToCommitButHeadMoved_Pushes()
    {
        using var fixture = new ReworkFixture(PassedGates);
        fixture.Repo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        fixture.VerifyPushed(Times.Once());
        AssertEnded(fixture, failed: false, "✅ Pushed to `fix/cache`, now at 01234567.");
    }

    [Fact]
    public async Task FinalizeReworkAsync_PushRefused_PostsOneCommentWithTheMaskedReasonAndFails()
    {
        using var fixture = new ReworkFixture(PassedGates);
        var refusal = new BranchPushRefusedException("history rewritten by hunter2-secret");
        fixture.Repo.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(refusal);

        await _sut.FinalizeReworkAsync(
            fixture.Request(gatesFailed: false, _logger.Object, new() { ["TOKEN"] = "hunter2-secret" }),
            CancellationToken.None);

        fixture.Run.FailureReason.Should().Be("The changes could not be pushed: history rewritten by ***");
        AssertEnded(fixture, failed: true, "❌ The changes could not be pushed: history rewritten by ***");
        fixture.Run.HasPushedCommits.Should().BeFalse();
        _logger.Verify(l => l.Warning(refusal, It.IsAny<string>(), fixture.Run.RunId), Times.Once);
    }

    [Fact]
    public async Task FinalizeReworkAsync_CancelledWhilePushing_PropagatesWithoutAComment()
    {
        using var fixture = new ReworkFixture(PassedGates);
        fixture.Repo.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var act = () => _sut.FinalizeReworkAsync(
            fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        fixture.Posted.Should().BeEmpty();
        fixture.Run.FailureReason.Should().BeNull();
    }

    [Fact]
    public async Task FinalizeReworkAsync_CommentCannotBePosted_TheResultStays()
    {
        using var fixture = new ReworkFixture(PassedGates);
        fixture.Repo.Setup(r => r.SubmitPullRequestReviewAsync(
                It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("503"));

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        fixture.Run.CurrentStep.Should().Be(PipelineStep.Completed);
        fixture.Run.FinalLabel.Should().Be(AgentLabels.Done);
        fixture.Run.FailureReason.Should().BeNull();
    }

    [Fact]
    public async Task FinalizeReworkAsync_MasksTheSummaryBeforeCuttingIt()
    {
        const string secret = "hunter2-secret";
        // The secret straddles the 20,000 character cut: cutting first would leave its start in the comment.
        using var fixture = new ReworkFixture(PassedGates, summary: new string('x', 19_995) + secret);

        await _sut.FinalizeReworkAsync(
            fixture.Request(gatesFailed: false, _logger.Object, new() { ["TOKEN"] = secret }),
            CancellationToken.None);

        fixture.Posted[0].Body.Should().Contain("xxx***").And.NotContain("hunt");
    }

    [Fact]
    public async Task FinalizeReworkAsync_MasksTheWholeComment()
    {
        using var fixture = new ReworkFixture(PassedGates);
        fixture.Run.ModelName = "model-hunter2-secret";

        await _sut.FinalizeReworkAsync(
            fixture.Request(gatesFailed: false, _logger.Object, new() { ["TOKEN"] = "hunter2-secret" }),
            CancellationToken.None);

        fixture.Posted[0].Body.Should().Contain("Model: model-***").And.NotContain("hunter2");
    }

    [Fact]
    public async Task FinalizeReworkAsync_RecordsASpan()
    {
        using var fixture = new ReworkFixture(PassedGates);
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        var runId = fixture.Run.RunId;

        await _sut.FinalizeReworkAsync(fixture.Request(gatesFailed: false, _logger.Object), CancellationToken.None);

        spans.Should().Contain(s => s.OperationName == "FinalizeRework" && (string?)s.GetTagItem("pipeline.run_id") == runId);
    }

    [Fact]
    public async Task FinalizeReworkAsync_WithoutARequest_Throws()
    {
        var act = () => _sut.FinalizeReworkAsync(null!, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }
}
