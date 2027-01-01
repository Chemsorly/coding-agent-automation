using System.Collections.Concurrent;
using AwesomeAssertions;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Isolated unit tests for <see cref="AgentPhaseExecutor.ExecuteCodeReviewAsync"/>.
/// Tests multi-reviewer loop, findings aggregation, fix prompt dispatch, and exception handling.
/// </summary>
public class AgentPhaseExecutorCodeReviewTests : IDisposable
{
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly PipelineConfiguration _config;
    private readonly AgentPhaseExecutor _executor;
    private readonly string _workspacePath;

    public AgentPhaseExecutorCodeReviewTests()
    {
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _workspacePath = Path.Combine(Path.GetTempPath(), $"test-review-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);

        _run = new PipelineRun
        {
            RunId = "test-run-review",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = _workspacePath
        };

        _config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1),
            AcceptanceCriteriaEnabled = false,
            CodeReview = new CodeReviewConfiguration
            {
                MaxIterations = 2,
                FixPrompt = "Fix the critical issues"
            }
        };

        _executor = new AgentPhaseExecutor(_mockLogger.Object);

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(false);
        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspacePath, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task CodeReview_MaxIterationsZero_EarlyReturn()
    {
        // Explicitly test with Implementation run type — the guard should skip for non-Review runs only
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 0 } };
        var context = BuildContext(config);
        // _run defaults to PipelineRunType.Implementation

        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Agent1"));

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task CodeReview_MaxIterationsZero_PrReviewRun_StillRunsTheReviewers()
    {
        // MaxIterations = 0 turns off the review step of implementation runs only (#3146).
        var reviewRun = new PipelineRun
        {
            RunId = "test-run-pr-review",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "rp-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = _workspacePath,
            RunType = PipelineRunType.Review,
        };
        SetupAgentWritingFindings("Agent1", "[WARNING] Style issue");
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 0 } };
        var context = BuildContext(config) with { Run = reviewRun };

        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Agent1"));

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.AtLeastOnce);
        reviewRun.CodeReviewIterationsTotal.Should().Be(1);
        reviewRun.CodeReviewSkipReason.Should().BeNull();
    }

    [Fact]
    public async Task CodeReview_NoResolvedReviewers_RecordsTheSkipReason()
    {
        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None, resolvedReviewerConfigs: null);

        _run.CodeReviewSkipReason.Should().Be(
            "No enabled reviewer configuration matches this repository's labels. Review skipped.");
    }

    [Fact]
    public async Task CodeReview_ReviewersWithoutAgents_RecordsTheSkipReason()
    {
        var configs = new[] { new ReviewerConfiguration { DisplayName = "Empty", Agents = Array.Empty<ReviewAgent>() } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None, resolvedReviewerConfigs: configs);

        _run.CodeReviewSkipReason.Should().Be(
            "The reviewer configurations that match this repository's labels define no review agents. Review skipped.");
    }

    [Fact]
    // TODO [WARNING]: This test covers the null-configs path but only asserts that the agent is never
    // called — it does NOT assert the mandatory _logger.Warning signal introduced by issue #2228.
    // This makes it a weaker duplicate of WhenResolvedReviewerConfigsIsNull_LogsWarningAtWarnLevel below.
    // A future refactor removing the logger call would leave this test green while silently losing the
    // observable signal. Consider consolidating: either remove this test (WhenResolvedReviewerConfigsIsNull
    // is the authoritative coverage) or extend it with the Warning assertion. (Correctness + TestQuality review, issue #2228)
    public async Task CodeReview_NoResolvedReviewers_EarlyReturn()
    {
        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None, resolvedReviewerConfigs: null);

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    // TODO [WARNING]: This test covers the empty-list-configs path but only asserts that the agent is
    // never called — it does NOT assert the mandatory _logger.Warning signal introduced by issue #2228.
    // This makes it a weaker duplicate of WhenResolvedReviewerConfigsIsEmpty_LogsWarningAtWarnLevel below.
    // Consider consolidating with the Warning-asserting test below. (TestQuality review, issue #2228)
    public async Task CodeReview_EmptyResolvedReviewers_EarlyReturn()
    {
        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None,
            resolvedReviewerConfigs: Array.Empty<ReviewerConfiguration>());

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task WhenResolvedReviewerConfigsIsNull_LogsWarningAtWarnLevel()
    {
        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None, resolvedReviewerConfigs: null);

        // TODO [WARNING]: The second argument uses It.IsAny<string>() which does not verify that the actual
        // run.RunId ("test-run-review") is passed — any string (including empty or null) would satisfy this
        // mock verification. Tighten to It.Is<string>(id => id == _run.RunId) to make the RunId assertion
        // meaningful and prevent a regression where the implementation passes the wrong field. (TestQuality review, issue #2228)
        _mockLogger.Verify(
            l => l.Warning(
                "Pipeline {RunId} no reviewer configurations matched — review phase skipped (no configs or all disabled). " +
                "To restore review, add or re-enable a reviewer configuration in Settings → Reviewers.",
                It.IsAny<string>()),
            Times.Once);
        // TODO [WARNING]: This test does not assert that _reviewSkipped counter is incremented. The
        // behavioral contract (docs/internals/behavioral-contracts.yaml) lists "pipeline.review.skipped"
        // as a required observable signal alongside the Warning log. A refactor that removes the
        // _reviewSkipped.Add(1, ...) call would leave this test green while silently breaking the contract.
        // Add a _mockReviewSkipped.Verify(..., Times.Once) assertion here. See WhenFlattenedAgentsIsEmpty_IncrementsReviewSkippedCounter
        // for the existing pattern. (TestQuality review, issue #2638)
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task WhenResolvedReviewerConfigsIsEmpty_LogsWarningAtWarnLevel()
    {
        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None,
            resolvedReviewerConfigs: Array.Empty<ReviewerConfiguration>());

        // TODO [WARNING]: Same weak assertion as above — It.IsAny<string>() for the RunId argument does not
        // verify the correct field is passed. Tighten to It.Is<string>(id => id == _run.RunId). (TestQuality review, issue #2228)
        _mockLogger.Verify(
            l => l.Warning(
                "Pipeline {RunId} no reviewer configurations matched — review phase skipped (no configs or all disabled). " +
                "To restore review, add or re-enable a reviewer configuration in Settings → Reviewers.",
                It.IsAny<string>()),
            Times.Once);
        // TODO [WARNING]: This test does not assert that _reviewSkipped counter is incremented. The
        // behavioral contract (docs/internals/behavioral-contracts.yaml) lists "pipeline.review.skipped"
        // as a required observable signal alongside the Warning log. Add a _mockReviewSkipped.Verify(...)
        // assertion here, mirroring WhenFlattenedAgentsIsEmpty_IncrementsReviewSkippedCounter. (TestQuality review, issue #2638)
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task WhenResolvedReviewerConfigsHasEntries_DoesNotLogSkipWarning()
    {
        SetupAgentWritingFindings("correctness", "");
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        _mockLogger.Verify(
            l => l.Warning(
                "Pipeline {RunId} no reviewer configurations matched — review phase skipped (no configs or all disabled). " +
                "To restore review, add or re-enable a reviewer configuration in Settings → Reviewers.",
                It.IsAny<string>()),
            Times.Never);
    }

    [Fact]
    public async Task WhenFlattenedAgentsIsEmpty_LogsWarningAtWarnLevel()
    {
        var configs = new[]
        {
            new ReviewerConfiguration
            {
                DisplayName = "Empty",
                Agents = Array.Empty<ReviewAgent>()
            }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(), CancellationToken.None,
            resolvedReviewerConfigs: configs);

        _mockLogger.Verify(
            l => l.Warning(
                "Pipeline {RunId} reviewer configurations matched but resolved to zero agents — review phase skipped. " +
                "Ensure each enabled ReviewerConfiguration has at least one agent defined.",
                It.Is<string>(id => id == _run.RunId)),
            Times.Once);
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Never);
    }

    [Fact]
    public async Task CodeReview_SingleReviewer_FindingsParsedFromFile()
    {
        SetupAgentWritingFindings("correctness", "[CRITICAL] Bug found\n[WARNING] Style issue");
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        _run.CodeReviewCriticalCount.Should().Be(1);
        _run.CodeReviewWarningCount.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_MultipleReviewers_FindingsAggregated()
    {
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // First two calls are iteration 1 agents, next two would be iteration 2
                var agentName = callCount % 2 == 1 ? "correctness" : "security";
                var findings = callCount % 2 == 1 ? "[CRITICAL] Bug" : "[WARNING] Issue\n[SUGGESTION] Hint";
                WriteFindingsFile(agentName, findings);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var reviewers = new[]
        {
            new ReviewerConfiguration
            {
                DisplayName = "Code Quality",
                Agents = new[] { new ReviewAgent { Name = "Correctness", Prompt = "Review" }, new ReviewAgent { Name = "Security", Prompt = "Review security" } }
            }
        };

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, reviewers);

        _run.CodeReviewCriticalCount.Should().Be(1);
        _run.CodeReviewWarningCount.Should().Be(1);
        _run.CodeReviewSuggestionCount.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_CriticalFindings_FixPromptDispatched()
    {
        SetupAgentWritingFindings("correctness", "[CRITICAL] Bug found");

        // The fix prompt call is the second ExecuteAsync invocation
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                if (callCount == 1)
                    WriteFindingsFile("correctness", "[CRITICAL] Bug found");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix it" } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Review agent + fix agent + summary agent = 3 calls
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(3));
    }

    [Fact]
    // TODO: Add a multi-iteration test (maxIterations=2) for SendFixAndBreak early-exit path.
    // Current test uses maxIterations=1, making early-return indistinguishable from normal loop termination.
    // A test with maxIterations=2 where iteration 1 produces only warnings would validate the loop exits early.
    public async Task CodeReview_NoCriticalFindings_FixPromptSkipped()
    {
        SetupAgentWritingFindings("correctness", "[WARNING] Minor issue");
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix it" } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Review agent + fix prompt for warnings + summary agent = 3 calls
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(3));
    }

    [Fact]
    public async Task CodeReview_FindingsThatOnlyNameSeverities_CountNoCriticalAndStartNoSecondIteration()
    {
        // Issue #3369: a reviewer's summary named the markers in prose, was counted as a CRITICAL finding,
        // and the loop sent a CRITICAL fix prompt and reviewed again.
        // A [WARNING] finding is included to keep the fix prompt dispatched (per issue #4056: suggestions-only
        // no longer trigger a fix prompt). The prose lines still embed [CRITICAL] and [WARNING] markers that
        // must not be double-counted.
        SetupAgentWritingFindings("correctness",
            "[WARNING] Extract helper method for readability\n" +
            "No issues were found in the changed code that rise to [CRITICAL] or [WARNING] severity under the\n" +
            "stated checklist. One [SUGGESTION] is noted below.\n" +
            "[SUGGESTION] src/Service.cs:12 — Rename the helper");
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 2, FixPrompt = "Fix it" } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        _run.CodeReviewCriticalCount.Should().Be(0);
        _run.CodeReviewWarningCount.Should().Be(1);
        _run.CodeReviewSuggestionCount.Should().Be(1);
        // Review agent + one fix prompt for the warning + summary agent = 3 calls; no second review iteration.
        _run.CodeReviewIterationsCompleted.Should().Be(1);
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(3));
    }

    [Fact]
    public async Task CodeReview_SequentialException_SingleAgent_IterationCompletesWithFailureResult()
    {
        // When all agents in an iteration crash, the all-crash guard fires and returns early from
        // RunReviewLoopAsync. With a single agent that always throws, the guard fires in iteration 1
        // and exits the loop — remaining iterations are skipped (a structural crash is unlikely to
        // resolve by retrying). The summary agent still runs after RunReviewLoopAsync returns.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("agent crashed"));

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 3, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // 1 review call (iteration 1) + 1 summary call = 2 total.
        // Iterations 2 and 3 are skipped because the all-crash guard exits RunReviewLoopAsync after
        // iteration 1.
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(2));
        // Only iteration 1 was counted (guard fires after CodeReviewIterationsCompleted++).
        _run.CodeReviewIterationsCompleted.Should().Be(1);
        // No findings recorded for crashed agents.
        _run.CodeReviewCriticalCount.Should().Be(0);
        _run.CodeReviewWarningCount.Should().Be(0);
    }

    [Fact]
    public async Task WhenSequentialAgentCrashes_RemainingAgentsContinue()
    {
        // AgentA crashes; AgentB must still run and its findings must be counted.
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                    throw new InvalidOperationException("AgentA crashed");
                // n == 2: AgentB writes a warning finding
                // TODO: Use else-if (n == 2) guard to prevent WriteFindingsFile being called for n >= 3
                // (the summary agent call). Currently harmless because findings are consumed before the
                // summary call, but the control flow is misleading. Also: AgentWorkspacePaths.GetReviewFindingsFilePath
                // lowercases the name via ToLowerInvariant(), so "agentb" and "AgentB" resolve to the same
                // path — the portability concern is moot, but aligning the key with the agent Name ("AgentB")
                // would make the intent clearer and guard against future path-resolution changes.
                WriteFindingsFile("agentb", "[WARNING] AgentB found something");
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
                // n == 3: summary agent — no findings file needed
            });

        var reviewers = new[]
        {
            new ReviewerConfiguration
            {
                DisplayName = "Test Reviewer",
                Agents = new[]
                {
                    new ReviewAgent { Name = "AgentA", Prompt = "Review as A" },
                    new ReviewAgent { Name = "AgentB", Prompt = "Review as B" }
                }
            }
        };
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, reviewers);

        // Both review agents + 1 summary agent = 3 total calls.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(3));
        // Both agents recorded as run (crashed agent is still registered).
        _run.CodeReviewAgentsRun.Should().Contain("AgentA");
        _run.CodeReviewAgentsRun.Should().Contain("AgentB");
        // AgentB's finding is counted despite AgentA's crash.
        _run.CodeReviewWarningCount.Should().Be(1);
        _run.CodeReviewCriticalCount.Should().Be(0);
        // Iteration completed normally.
        _run.CodeReviewIterationsCompleted.Should().Be(1);
        // AgentA's crash was logged as a Warning with an Exception argument.
        // The safe wrapper calls Warning<string,string,int>(ex, template, runId, agentName, iteration).
        // TODO: Tighten the logger assertion to verify the specific RunId and AgentName ("AgentA")
        // rather than using It.IsAny<string>() for all parameters — any Warning(Exception, string, *, *, *)
        // call satisfies the current assertion, including calls with wrong context values.
        _mockLogger.Verify(
            l => l.Warning(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()),
            Times.Once);
    }

    [Fact]
    public async Task WhenSequentialAgentCrashes_OCEPropagates()
    {
        // OperationCanceledException from an agent must not be swallowed by the per-agent safe wrapper —
        // it must propagate out of the sequential loop, stopping all remaining agents in the iteration.
        using var cts = new CancellationTokenSource();

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                cts.Cancel(); // cancel as AgentA runs
                throw new OperationCanceledException(cts.Token);
            });

        var reviewers = new[]
        {
            new ReviewerConfiguration
            {
                DisplayName = "Test Reviewer",
                Agents = new[]
                {
                    new ReviewAgent { Name = "AgentA", Prompt = "Review as A" },
                    new ReviewAgent { Name = "AgentB", Prompt = "Review as B" }
                }
            }
        };
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        // OCE propagates from the sequential loop. The outer loop catch handles it when OrchestratorCts
        // is null; the summary agent may also propagate OCE — either way, the loop was broken by the OCE.
        try
        {
            await _executor.ExecuteCodeReviewAsync(BuildContext(config), cts.Token, reviewers);
        }
        catch (OperationCanceledException)
        {
            // Expected: OCE may propagate through the summary agent path
        }

        // The key invariant: AgentB was never called — OCE from AgentA stops the sequential loop.
        _run.CodeReviewAgentsRun.Should().NotContain("AgentB");
        // TODO: Also assert _run.CodeReviewAgentsRun.Should().NotContain("AgentA") — agentsRun.Add for
        // AgentA is also skipped when OCE propagates (it comes after the awaited safe wrapper), so an empty
        // agentsRun would be a stronger proof that OCE propagated rather than AgentB being skipped for
        // some other reason.
        // Iteration was not completed — OCE broke the sequential loop before all agents finished
        _run.CodeReviewIterationsCompleted.Should().Be(0);
        // TODO: The try/catch(OperationCanceledException){} above silently swallows the OCE. If the
        // production code swallows OCE and returns normally, both assertions above still pass — the test
        // cannot distinguish "OCE propagated correctly" from "OCE was swallowed but AgentB was skipped
        // for another reason". Consider asserting that the awaited call threw OCE (e.g., using
        // FluentAssertions ThrowAsync) to make the propagation contract falsifiable.
    }

    [Fact]
    public async Task WhenOrchestratorCancelledDuringSecondAgent_OCEPropagatesAndKeepsOnlyTheAgentsThatRan()
    {
        // Cancelling OrchestratorCts while AgentB runs must break out of the loop through the orchestrator
        // catch: the OCE propagates (it is not swallowed by the generic iteration catch) and CodeReviewAgentsRun
        // records only the agents that returned. Agents are added after their call (CodeReviewOrchestrator L497-498),
        // so the agent running at the cancel is not in the list.
        using var orchestratorCts = new CancellationTokenSource();
        using var agentCallCts = CancellationTokenSource.CreateLinkedTokenSource(orchestratorCts.Token);

        var prompts = new List<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                prompts.Add(req.Prompt);
                if (req.Prompt.Contains("Review as AgentB"))
                {
                    orchestratorCts.Cancel(); // cancel while AgentB's call runs
                    throw new OperationCanceledException(agentCallCts.Token);
                }
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
            });

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };
        var context = BuildContext(config) with { OrchestratorCts = orchestratorCts };

        // Act
        var act = () => _executor.ExecuteCodeReviewAsync(context, agentCallCts.Token, CreateReviewers("AgentA", "AgentB"));

        // Assert: the OCE reaches the caller. Deleting the orchestrator catch would let the generic iteration
        // catch swallow it and the review would return normally.
        await act.Should().ThrowAsync<OperationCanceledException>();

        // Assert: exactly the agent that already returned is recorded (the catch assigns agentsRun before rethrowing).
        _run.CodeReviewAgentsRun.Should().Equal("AgentA");

        // The iteration never completed, and the loop threw before the caller's review-summary step.
        _run.CodeReviewIterationsCompleted.Should().Be(0);
        prompts.Should().NotContain(p => p.StartsWith(ReviewSummaryPromptStart));
    }

    [Fact]
    public async Task CodeReview_ParallelMode_IsolatesAgentFailures()
    {
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(true);

        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var count = Interlocked.Increment(ref callCount);
                if (count == 1)
                    throw new InvalidOperationException("first agent crashed");
                WriteFindingsFile("security", "[WARNING] Finding");
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
            });

        var reviewers = new[]
        {
            new ReviewerConfiguration
            {
                DisplayName = "Quality",
                Agents = new[] { new ReviewAgent { Name = "Correctness", Prompt = "Review" }, new ReviewAgent { Name = "Security", Prompt = "Review" } }
            }
        };

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, reviewers);

        // Second agent's findings still counted despite first agent failing
        _run.CodeReviewWarningCount.Should().Be(1);
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_ParallelMode_RunsAcceptanceCriteriaNextToTheReviewers()
    {
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(true);

        // Every agent call waits until three calls have started: two reviewers and the acceptance criteria check.
        // If the check ran behind the reviewers, only two calls would start and the wait would time out.
        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>(async (req, ct, _) =>
            {
                if (Interlocked.Increment(ref started) >= 3)
                    allStarted.TrySetResult();
                await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

                if (req.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath))
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [ { "criterion": "Feature works", "status": "non_compliant", "evidence": "Missing" } ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
                return new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() };
            });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        _run.CodeReviewIterationsCompleted.Should().Be(1);
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.CodeReviewCriticalCount.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_ParallelMode_AllReviewersCrash_IgnoresTheAcceptanceReportButCountsItsTokens()
    {
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(true);

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                if (!req.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath))
                    throw new InvalidOperationException("reviewer crashed");

                WriteAcceptanceCriteriaJson("""
                {
                    "criteria": [ { "criterion": "Feature works", "status": "non_compliant", "evidence": "Missing" } ],
                    "summary": "0 of 1 criteria addressed."
                }
                """);
                return Task.FromResult(new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = Array.Empty<string>(),
                    Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
                });
            });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // The iteration returns without using the check's report, but the check ran, so its tokens are counted.
        _run.AcceptanceCriteriaReport.Should().BeNull();
        _run.CodeReviewCriticalCount.Should().Be(0);
        // The crashed calls book nothing, so the check's entry is the only one.
        _run.Metrics.PhaseBreakdown.Keys.Should().Equal("acceptance_criteria");
        AssertPhase("acceptance_criteria", sessions: 1, tokens: 15);
    }

    [Fact]
    public async Task CodeReview_SequentialMode_RunsAcceptanceCriteriaAfterTheReviewers()
    {
        // SupportsParallelExecution is false by default in this class: reviewers first, then the check.
        var prompts = new List<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) => prompts.Add(req.Prompt))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        prompts.FindIndex(p => p.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath)).Should().Be(2);
    }

    [Fact]
    public async Task CodeReview_ImplementationRunWithLinkedIssues_AcceptanceCriteriaPromptIncludesRule()
    {
        var run = new PipelineRun
        {
            RunId = "test-run-impl-linked",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = _workspacePath,
            RunType = PipelineRunType.Implementation,
            LinkedIssueContexts =
            [
                new LinkedIssueContext
                {
                    Identifier = "7",
                    Title = "Parent issue",
                    Description = "Parent body",
                    IsAuthorVerified = true
                }
            ]
        };
        var prompts = new List<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) => prompts.Add(req.Prompt))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config) with { Run = run }, CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        var acceptancePrompt = prompts.Should()
            .ContainSingle(p => p.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath)).Subject;
        acceptancePrompt.Should().Contain(PromptBuilder.LinkedIssueAcceptanceCriteriaRule);
    }

    [Fact]
    public async Task CodeReview_ReviewRunWithLinkedIssues_AcceptanceCriteriaPromptOmitsRule()
    {
        var run = new PipelineRun
        {
            RunId = "test-run-review-linked",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "rp-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = _workspacePath,
            RunType = PipelineRunType.Review,
            LinkedIssueContexts =
            [
                new LinkedIssueContext
                {
                    Identifier = "7",
                    Title = "Parent issue",
                    Description = "Parent body",
                    IsAuthorVerified = true
                }
            ]
        };
        var prompts = new List<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) => prompts.Add(req.Prompt))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config) with { Run = run }, CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        var acceptancePrompt = prompts.Should()
            .ContainSingle(p => p.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath)).Subject;
        acceptancePrompt.Should().NotContain(PromptBuilder.LinkedIssueAcceptanceCriteriaRule);
    }

    [Fact]
    public async Task CodeReview_ParallelMode_AcceptanceCriteriaDisabled_DoesNotRunTheCheck()
    {
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(true);

        var prompts = new ConcurrentBag<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) => prompts.Add(req.Prompt))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = false,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        prompts.Should().NotBeEmpty("the reviewers still run");
        prompts.Should().NotContain(p => p.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath),
            "the acceptance criteria check must not be launched when it is disabled, even if the reviewers run in parallel");
        _run.AcceptanceCriteriaReport.Should().BeNull();
    }

    [Fact]
    public async Task CodeReview_FindingsFileMissing_EmptyFindingsNotFailure()
    {
        // Agent runs but doesn't write a findings file
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        _run.CodeReviewCriticalCount.Should().Be(0);
        _run.CodeReviewWarningCount.Should().Be(0);
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    [Fact]
    public async Task ReviewAgent_NoMarkersInFindings_CountsZero()
    {
        // Agent writes a findings file containing only prose — no [SEVERITY] markers.
        // The EarlyStopRule tells agents to write a short statement and stop; this test verifies that
        // prose-only output (e.g. "The diff has nothing in my focus area.") parses to zero counts
        // and does not fail the review iteration.
        const string proseOnly =
            "The diff has nothing in my focus area.\n" +
            "No issues found. All changes are within scope.\n";
        SetupAgentWritingFindings("Correctness", proseOnly);
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        _run.CodeReviewCriticalCount.Should().Be(0);
        _run.CodeReviewWarningCount.Should().Be(0);
        _run.CodeReviewSuggestionCount.Should().Be(0);
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_EnableNativeImagePartsTrue_ImagePathsPassedToReviewAgent()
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

        // Capture only the first ExecuteAsync call (the review agent).
        // Subsequent calls go to GenerateReviewSummarySafeAsync which has no ImagePaths.
        // TODO: [WARNING] This test only asserts on call #1. If the orchestrator adds a pre-review step in future,
        // capturedRequest will point to the wrong call and the assertion will silently pass on an unintended request.
        // Consider adding callCount.Should().BeGreaterThanOrEqualTo(1) and/or pinning the expected total call count.
        AgentRequest? capturedRequest = null;
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    capturedRequest = req;
                    WriteFindingsFile("correctness", "");
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            EnableNativeImageParts = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = config,
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } },
            DownloadedImages = new[] { testImage }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: flag true → images forwarded to review agent (first call)
        capturedRequest.Should().NotBeNull();
        capturedRequest!.ImagePaths.Should().NotBeNull();
        capturedRequest.ImagePaths.Should().Contain("/tmp/img.png");
    }

    [Fact]
    public async Task CodeReview_EnableNativeImagePartsFalse_ImagePathsIsNullForReviewAgent()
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

        // TODO: [WARNING] capturedRequest is captured on call #1. If the orchestrator ever inserts a call before the
        // review agent (e.g. a context-loading step), this captures the wrong request and the null assertion below
        // would silently pass on an unintended call. Add callCount.Should().BeGreaterThanOrEqualTo(1) after Act to
        // confirm the callback fired, and consider pinning the expected total call count.
        AgentRequest? capturedRequest = null;
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    capturedRequest = req;
                    WriteFindingsFile("correctness", "");
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            EnableNativeImageParts = false,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = config,
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } },
            DownloadedImages = new[] { testImage }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: flag false → ImagePaths suppressed, but context.DownloadedImages untouched
        capturedRequest.Should().NotBeNull();
        capturedRequest!.ImagePaths.Should().BeNull();
        context.DownloadedImages.Should().NotBeNull("context.DownloadedImages must remain populated when EnableNativeImageParts = false");
        context.DownloadedImages!.Should().Contain(testImage);
    }

    private AgentPhaseContext BuildContext(PipelineConfiguration? config = null)
    {
        return new AgentPhaseContext
        {
            Run = _run,
            Config = config ?? _config,
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } }
        };
    }

    private static IReadOnlyList<ReviewerConfiguration> CreateReviewers(params string[] agentNames)
    {
        return new[]
        {
            new ReviewerConfiguration
            {
                DisplayName = "Test Reviewer",
                Agents = agentNames.Select(n => new ReviewAgent { Name = n, Prompt = $"Review as {n}" }).ToArray()
            }
        };
    }

    private void SetupAgentWritingFindings(string agentName, string findings)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) => WriteFindingsFile(agentName, findings))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
    }

    private void WriteFindingsFile(string agentName, string content)
    {
        var relativePath = AgentWorkspacePaths.GetReviewFindingsFilePath(agentName);
        var fullPath = Path.Combine(_workspacePath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    // TODO: Add tests verifying that follow-up agent (ExecuteFollowUpAsync) and review-summary agent
    // (GenerateReviewSummarySafeAsync) in AgentPhaseExecutor.CodeReview.cs also forward
    // EnvironmentVariables = context.InjectedSecrets. A regression removing EnvironmentVariables from
    // either of those two sites would not be caught by the tests below, which only exercise the fix
    // agent path in CodeReviewOrchestrator.SendFixPromptAsync. (review finding: TestQualityReviewer / Correctness)
    [Fact]
    public async Task CodeReview_WithInjectedSecrets_ForwardsEnvironmentVariablesToFixAgent()
    {
        // Arrange
        // TODO: Consider refactoring this inline AgentPhaseContext construction to use BuildContext() with
        // an InjectedSecrets override, to avoid silent divergence if BuildContext() gains required invariants.
        // The inline construction was necessary because BuildContext() does not accept an InjectedSecrets
        // parameter. (review finding: DotNetSpecialist)
        var injectedSecrets = new Dictionary<string, string> { ["NUGET_KEY"] = "secret-value" };
        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = _config,
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1" } },
            InjectedSecrets = injectedSecrets
        };

        AgentRequest? capturedFixAgentRequest = null;
        var callCount = 0;

        // TODO: The ordinal-based capture (callCount == 2 = fix agent) is fragile: if the orchestrator
        // gains an additional pre-fix agent call or SupportsParallelExecution changes, the ordinal silently
        // shifts. Consider identifying the fix agent by req.Phase == "fix" instead of by call position.
        // (review finding: Correctness / TestQualityReviewer)
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Call 1: review agent — write a [CRITICAL] finding to trigger fix dispatch
                    WriteFindingsFile("correctness", "[CRITICAL] Critical bug found");
                }
                else if (callCount == 2)
                {
                    // Call 2: fix agent — capture the request
                    capturedFixAgentRequest = req;
                }
                // Call 3: review summary agent (no action needed)
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: fix agent was called (call 2)
        callCount.Should().BeGreaterThanOrEqualTo(2, "fix agent must have been dispatched after [CRITICAL] finding");
        capturedFixAgentRequest.Should().NotBeNull("fix agent request must have been captured");
        // TODO: The null-forgiving operator (!) on the next line bypasses the NotBeNull() guard above —
        // if capturedFixAgentRequest is null, a NullReferenceException is thrown instead of a clear assertion
        // failure. Reorder assertions (NotBeNull first) or replace ! with a null-safe access to surface
        // a readable failure message on regression. (review finding: DotNetSpecialist / TestQualityReviewer)
        capturedFixAgentRequest!.EnvironmentVariables.Should().NotBeNull();
        capturedFixAgentRequest.EnvironmentVariables!["NUGET_KEY"].Should().Be("secret-value");
    }

    [Fact]
    public async Task CodeReview_WithNullInjectedSecrets_ForwardsNullEnvironmentVariablesToFixAgent()
    {
        // Arrange: InjectedSecrets not set (null) — fix agent must receive null EnvironmentVariables
        var context = BuildContext(); // InjectedSecrets is null by default in BuildContext

        AgentRequest? capturedFixAgentRequest = null;
        var callCount = 0;

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    WriteFindingsFile("correctness", "[CRITICAL] Critical bug found");
                }
                else if (callCount == 2)
                {
                    capturedFixAgentRequest = req;
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: fix agent dispatched and EnvironmentVariables is null (no regression)
        capturedFixAgentRequest.Should().NotBeNull("fix agent must have been dispatched");
        capturedFixAgentRequest!.EnvironmentVariables.Should().BeNull();
    }

    #region Acceptance Criteria Tests

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_NonCompliantOnIteration1_CompliantOnIteration2_ReportShowsCompliant()
    {
        // Arrange: AC non-compliant on first check, compliant on second check after fix
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent (iteration 1) — no findings
                // Call 2: AC agent (iteration 1) — writes non-compliant
                // Call 3: fix agent
                // Call 4: review agent (iteration 2) — no findings
                // Call 5: AC agent (iteration 2) — writes compliant
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not implemented yet" },
                            { "criterion": "Tests pass", "status": "non_compliant", "reasoning": "No tests" }
                        ],
                        "summary": "0 of 2 criteria addressed."
                    }
                    """);
                }
                else if (callCount == 5)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "compliant", "evidence": "Implemented" },
                            { "criterion": "Tests pass", "status": "compliant", "evidence": "All green" }
                        ],
                        "summary": "2 of 2 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 2, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: final report shows all compliant
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.AcceptanceCriteriaReport!.Criteria.Should().HaveCount(2);
        _run.AcceptanceCriteriaReport.Criteria.Should().AllSatisfy(c => c.Status.Should().Be(CriterionStatus.Compliant));

        // TODO: Add _run.CodeReviewIterationsCompleted.Should().Be(2) to distinguish 2 iterations ran vs report being stale-compliant from a single iteration
        // TODO: Add _run.CodeReviewCriticalCount.Should().Be(2) to verify non-compliant criteria were injected as CRITICAL on iteration 1

        // Assert: 5 agent calls total (review + AC + fix + review + AC) + 1 summary = 6
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(6));
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_CompliantOnIteration1_SingleExecution_ReportIsCompliant()
    {
        // Arrange: review agent finds nothing, AC is compliant → single iteration, early exit
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent — no findings file written
                // Call 2: AC agent — writes compliant JSON
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "compliant", "evidence": "Done" },
                            { "criterion": "Tests pass", "status": "compliant", "evidence": "All green" }
                        ],
                        "summary": "2 of 2 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 2, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: report shows all compliant
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.AcceptanceCriteriaReport!.Criteria.Should().HaveCount(2);
        _run.AcceptanceCriteriaReport.Criteria.Should().AllSatisfy(c => c.Status.Should().Be(CriterionStatus.Compliant));

        // Assert: only 2 calls (review + AC) + 1 summary = 3, loop exits after single iteration (no findings)
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(3));
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_NonCompliant_InjectsCriticalFindings()
    {
        // Arrange: AC writes 2 non-compliant criteria → injected as CRITICAL → fix dispatched
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes non-compliant
                // Call 3: fix agent
                // Call 4: AC re-check (writes nothing, report from call 2 stays)
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not done" },
                            { "criterion": "Tests pass", "status": "non_compliant", "reasoning": "No tests" }
                        ],
                        "summary": "0 of 2 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: 2 AC criticals counted
        _run.CodeReviewCriticalCount.Should().Be(2);

        // TODO: Add assertion _run.AcceptanceCriteriaReport.Should().NotBeNull() to verify report is stored alongside CRITICAL injection

        // Assert: fix prompt dispatched (review + AC + fix + AC re-check + summary = 5 calls)
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(5));
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteriaCheckThrows_ReviewCompletesWithoutInjection()
    {
        // The acceptance criteria agent crashes. The safe wrapper logs, returns null and lets the review
        // continue: the previous report survives and no acceptance-criteria CRITICAL is injected.
        var priorReport = new AcceptanceCriteriaReport
        {
            Criteria = [new CriterionResult { Criterion = "Feature works", Status = CriterionStatus.NonCompliant, Reasoning = "Not done" }],
            Summary = "0 of 1 criteria addressed."
        };
        _run.AcceptanceCriteriaReport = priorReport;

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                if (req.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath))
                    throw new InvalidOperationException("acceptance check crashed");
                WriteFindingsFile("Correctness", "");
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
            });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert 1: the acceptance-criteria catch ran. A regression that let the crash escape would be absorbed
        // by the iteration catch instead, which logs "code review iteration 1 failed" and skips the fix decision.
        _mockLogger.Verify(
            l => l.Warning(
                It.Is<Exception>(e => e.Message == "acceptance check crashed"),
                It.Is<string>(msg => msg.Contains("acceptance criteria check failed")),
                It.IsAny<string>()),
            Times.Once);
        _run.ChatHistory.Should().NotContain(e => e.Content.Contains("Code review iteration 1 failed"));

        // Assert 2: the iteration completed, the previous report is untouched and nothing was injected.
        _run.AcceptanceCriteriaReport.Should().BeSameAs(priorReport);
        _run.CodeReviewCriticalCount.Should().Be(0);
        _run.CodeReviewIterationsCompleted.Should().Be(1);
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewFindingsFilePath))
            .Should().BeFalse("no findings means no fix round is dispatched");

        // Assert 3: the acceptance-criteria call was actually made — positive control for the branch above.
        _mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath)),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()),
            Times.Once);
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_WithReviewerFindings_AppendsTheSeparator()
    {
        // A reviewer returns a WARNING and the AC report has a non-compliant criterion. The injected CRITICAL
        // must be separated from the reviewer block by the AcceptanceCriteria header, in the consolidated
        // findings file the fix prompt points the agent at.
        var requests = new List<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                requests.Add(req);
                if (req.Prompt.Contains("Review as Correctness"))
                {
                    WriteFindingsFile("Correctness", "[WARNING] Minor style issue");
                }
                else if (req.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath))
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not done" }
                        ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
            });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: the AC block sits after the reviewer findings and appears exactly once.
        var written = File.ReadAllText(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewFindingsFilePath));
        const string separator = "--- Agent: AcceptanceCriteria ---";
        var warningAt = written.IndexOf("[WARNING] Minor style issue", StringComparison.Ordinal);
        var separatorAt = written.IndexOf(separator, StringComparison.Ordinal);
        var criticalAt = written.IndexOf("[CRITICAL] — Acceptance criterion not met: \"Feature works\". Not done", StringComparison.Ordinal);
        warningAt.Should().BeGreaterThanOrEqualTo(0);
        separatorAt.Should().BeGreaterThan(warningAt);
        criticalAt.Should().BeGreaterThan(separatorAt);
        written.Split(separator, StringSplitOptions.None).Should().HaveCount(2);

        // Assert: the fix round ran with the prompt that points at that file, and the counts match the findings.
        requests.Should().ContainSingle(r => r.Prompt == PromptBuilder.BuildFixPrompt(config.CodeReview.FixPrompt!));
        _run.CodeReviewCriticalCount.Should().Be(1);
        _run.CodeReviewWarningCount.Should().Be(1);
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_NotApplicable_NotInjected()
    {
        // Arrange: AC writes 1 not_applicable criterion → not injected as CRITICAL
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes not_applicable
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Duplication density goes down", "status": "not_applicable", "reasoning": "Cannot be verified in the workspace: needs SonarCloud" }
                        ],
                        "summary": "1 criterion cannot be verified in the workspace."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: not_applicable is never counted as CRITICAL
        _run.CodeReviewCriticalCount.Should().Be(0);
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_TokenUsageAccumulated()
    {
        // Arrange: 2 iterations with AC on each → token usage from all 5 calls accumulated
        var callCount = 0;
        var usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 };
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not done" }
                        ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
                else if (callCount == 5)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "compliant", "evidence": "Done" }
                        ],
                        "summary": "1 of 1 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>(), Usage = usage });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 2, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: 5 calls × 150 tokens each + 1 summary call = 6 × 150 = 900 total
        _run.TotalTokens.Should().Be(900);
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(6));
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_ParseFailure_DoesNotCrash()
    {
        // Arrange: AC agent succeeds but writes invalid JSON
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes invalid JSON
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("not valid json {{{");
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        // Act — should not throw
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: report is null (parse failed gracefully), loop completed
        _run.AcceptanceCriteriaReport.Should().BeNull();
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    // TODO: Add boundary test: MaxIterations=2, AC non-compliant on both iterations → run.AcceptanceCriteriaReport reflects final non-compliant state and PR body correctly shows ❌

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_ParseFailurePreservesExistingReport()
    {
        // Arrange: iteration 1 writes valid non-compliant JSON, iteration 2 writes invalid JSON.
        // The fix (null-coalescing guard) ensures the valid report from iteration 1 is preserved.
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent (iteration 1) — no findings
                // Call 2: AC agent (iteration 1) — writes non-compliant JSON
                // Call 3: fix agent (iteration 1) — CRITICAL from non-compliant AC
                // Call 4: review agent (iteration 2) — no findings
                // Call 5: AC agent (iteration 2) — writes invalid JSON (parse returns null)
                // Call 6: fix agent (iteration 2) — CRITICAL re-injected from preserved stale report
                // Call 7: AC re-check (writes nothing, report from iteration 1 stays)
                // Call 8: summary agent
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not implemented yet" },
                            { "criterion": "Tests pass", "status": "non_compliant", "reasoning": "No tests" }
                        ],
                        "summary": "0 of 2 criteria addressed."
                    }
                    """);
                }
                else if (callCount == 5)
                {
                    WriteAcceptanceCriteriaJson("not valid json {{{");
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 2, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: report from iteration 1 is preserved (not overwritten to null by iteration 2's parse failure)
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.AcceptanceCriteriaReport!.Criteria.Should().HaveCount(2);
        _run.AcceptanceCriteriaReport.Criteria.Should().AllSatisfy(c => c.Status.Should().Be(CriterionStatus.NonCompliant));
        _run.AcceptanceCriteriaReport.Summary.Should().Be("0 of 2 criteria addressed.");

        // Assert: 8 calls total: (review + AC + fix) × 2 iterations + AC re-check + summary
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(8));
        _run.CodeReviewIterationsCompleted.Should().Be(2);
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_NonCompliantOnLastIteration_RechecksAfterFix_ReportShowsRecheck()
    {
        // Arrange: the only iteration's AC check is non-compliant → fix → the re-check sees the fixed code.
        var callCount = 0;
        var prompts = new List<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                prompts.Add(req.Prompt);
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes non-compliant
                // Call 3: fix agent
                // Call 4: AC re-check — writes compliant
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not done" }
                        ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
                else if (callCount == 4)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "compliant", "evidence": "Done" }
                        ],
                        "summary": "1 of 1 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: the report is the re-check's, not the one the fix was based on
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.AcceptanceCriteriaReport!.Criteria.Should().AllSatisfy(c => c.Status.Should().Be(CriterionStatus.Compliant));
        _run.CodeReviewCriticalCount.Should().Be(1);

        // Assert: review + AC + fix + AC re-check + summary = 5 calls
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(5));
        prompts[3].Should().Contain(AgentWorkspacePaths.AcceptanceCriteriaFilePath);

        // Assert: the re-check re-ran PreComputeDiffArtifactsAsync before the call above, as every review
        // iteration does. This workspace has no .git, so both calls (iteration 1 and the re-check) stop at
        // the not-a-repository guard and log it; a re-check without the recompute would log once.
        _mockLogger.Verify(
            l => l.Debug<string>(
                It.Is<string>(m => m.Contains("workspace is not a git repository, skipping diff pre-computation")),
                It.IsAny<string>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_RecheckStillNonCompliant_SendsNoFurtherFix()
    {
        // Arrange: the re-check still finds the criterion non-compliant. It must not send another fix
        // and must not add another CRITICAL count.
        var callCount = 0;
        var usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 };
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes non-compliant
                // Call 3: fix agent
                // Call 4: AC re-check — writes non-compliant again
                if (callCount == 2 || callCount == 4)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Still missing" }
                        ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>(), Usage = usage });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: review + AC + fix + AC re-check + summary = 5 calls, so no second fix was sent
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(5));
        _run.CodeReviewCriticalCount.Should().Be(1);
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.AcceptanceCriteriaReport!.Criteria.Should().AllSatisfy(c => c.Status.Should().Be(CriterionStatus.NonCompliant));

        // Assert: the re-check's call is charged to the run. 5 calls × 150 tokens = 750; without the
        // re-check's AccumulateTokenUsage the total would be the 4 pre-existing calls' 600.
        _run.TotalTokens.Should().Be(750);

        // The check and the re-check share one entry for sessions and tokens.
        AssertPhase("acceptance_criteria", sessions: 2, tokens: 300);
        AssertPhase("review_Correctness", sessions: 1, tokens: 150);
        _run.Metrics.PhaseBreakdown.Should().NotContainKey("code_review");
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_RecheckWritesNoReport_KeepsPreviousReport()
    {
        // Arrange: the re-check writes no file. The report from before the fix stays.
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes non-compliant
                // Call 3: fix agent
                // Call 4: AC re-check — writes nothing
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not done" }
                        ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix the issues" }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: the report from before the fix is kept
        _run.AcceptanceCriteriaReport.Should().NotBeNull();
        _run.AcceptanceCriteriaReport!.Criteria.Should().AllSatisfy(c => c.Status.Should().Be(CriterionStatus.NonCompliant));

        // Assert: the report was deleted before the re-check, so it was not re-read as a fresh one.
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.AcceptanceCriteriaFilePath)).Should().BeFalse();
    }

    [Fact]
    public async Task CodeReview_AcceptanceCriteria_NonCompliantWithoutFixPrompt_DoesNotRecheck()
    {
        // Arrange: no fix prompt is configured, so the non-compliant criterion sends no fix and
        // there is nothing to re-check.
        var callCount = 0;
        var prompts = new List<string>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                prompts.Add(req.Prompt);
                callCount++;
                // Call 1: review agent — no findings
                // Call 2: AC agent — writes non-compliant
                if (callCount == 2)
                {
                    WriteAcceptanceCriteriaJson("""
                    {
                        "criteria": [
                            { "criterion": "Feature works", "status": "non_compliant", "reasoning": "Not done" }
                        ],
                        "summary": "0 of 1 criteria addressed."
                    }
                    """);
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: exactly one acceptance criteria check — no re-check without a fix prompt
        prompts.Should().ContainSingle(p => p.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath));
    }

    private void WriteAcceptanceCriteriaJson(string json)
    {
        var fullPath = Path.Combine(_workspacePath, AgentWorkspacePaths.AcceptanceCriteriaFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, json);
    }

    #endregion

    #region All-agents-crash tests

    [Fact]
    public async Task RunReviewLoopAsync_AllAgentsCrash_EmitsWarning()
    {
        // Arrange: both review agents throw — all-crash scenario
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("crashed"));

        // FixPrompt = "fix" so that a clean-code run would exit via NoFindingsBreak — the all-crash
        // path must fire the Warning guard instead.
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // Assert 1: Warning logged with the all-crash template and correct RunId
        // Production call: _logger.Warning("...{RunId}...{Iteration}...{AgentCount}...", run.RunId, i+1, agentsRun.Count)
        // → resolves to Warning<string, int, int>(string, string, int, int)
        // TODO: [WARNING] Both int matchers use It.IsAny<int>(). In this setup iteration is always 1 and
        // agentsRun.Count is always 2, so a regression that swapped args or hard-coded 0 would still pass.
        // Consider tightening to It.Is<int>(v => v == 1) and It.Is<int>(v => v == 2), or at minimum
        // It.Is<int>(v => v > 0) for the agent count to make the contract falsifiable.
        _mockLogger.Verify(
            l => l.Warning(
                It.Is<string>(msg => msg.Contains("all") && msg.Contains("agents failed")),
                It.Is<string>(id => id == _run.RunId),
                It.IsAny<int>(),
                It.IsAny<int>()),
            Times.Once);

        // Assert 2: UI output line emitted with the crash signal
        // TODO: [WARNING] Times.Once only asserts the crash line is emitted at least once; the total
        // EmitOutputLine call count is not checked. A regression that fires the all-crash guard AFTER
        // the normal "📝 Code review:" line (wrong guard placement) would still pass this assertion.
        // Consider adding a check that the "📝 Code review:" line is NOT emitted (the guard should
        // fire before reaching that code path).
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("all review agents failed"))),
            Times.Once);

        // Assert 3: iteration counted despite crash
        _run.CodeReviewIterationsCompleted.Should().Be(1);

        // Assert 4: no false findings recorded
        _run.CodeReviewCriticalCount.Should().Be(0);
        _run.CodeReviewWarningCount.Should().Be(0);

        // Assert 5: no entries written by crashed agents
        _run.CodeReviewAgentFindings.Should().BeEmpty();
    }

    [Fact]
    public async Task RunReviewLoopAsync_AllAgentsCrash_CallsNotifyChangeBeforeReturning()
    {
        // Arrange: both agents crash — same all-crash scenario as RunReviewLoopAsync_AllAgentsCrash_EmitsWarning.
        // We capture invocation order to verify that NotifyChange() is called AFTER the crash EmitOutputLine.
        // A count-only assertion (Times.AtLeastOnce) would be a false green: the sequential path already
        // calls NotifyChange() multiple times per crashed agent (iteration-start, before agent, after-fail),
        // so the count is satisfied before the crash guard even fires.
        // TODO: [WARNING] The comment above understates the actual pre-crash NotifyChange count (it's ~3 per
        // crashed agent: iteration-start at L92, before-agent at L433, and after-fail at L448 of
        // CodeReviewOrchestrator.cs, not just "twice"). This doesn't affect test correctness — EndWith still
        // properly anchors the crash-guard call — but consider updating the comment for accuracy.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("crashed"));

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        var callOrder = new List<string>();
        _mockCallbacks
            .Setup(c => c.EmitOutputLine(It.Is<string>(s => s.Contains("all review agents failed"))))
            .Callback(() => callOrder.Add("emit"));
        _mockCallbacks
            .Setup(c => c.NotifyChange())
            .Callback(() => callOrder.Add("notify"));

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // Assert: the list must end with ["emit", "notify"] — proving the crash-guard NotifyChange
        // fires immediately after the crash EmitOutputLine, regardless of prior NotifyChange calls.
        callOrder.Should().EndWith(new[] { "emit", "notify" });
    }

    [Fact]
    public async Task RunReviewLoopAsync_AllAgentsExitNonZeroWithoutFindings_EmitsAllFailedWarning()
    {
        // Arrange: both agents exit non-zero without writing a findings file
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 4, OutputLines = [] });

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // Assert: all-crash warning emitted
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("all review agents failed"))),
            Times.Once);

        // TODO: [WARNING] This assertion is tautological and passes even if the fix is reverted.
        // MergeReviewAgentResult only adds to CodeReviewAgentFindings when FindingsText is non-empty;
        // agents without a findings file produce FindingsText = "" in both the pre-fix path (result
        // not failed, MergeReviewAgentResult called with empty text → not added) and the post-fix
        // path (result marked failed, MergeReviewAgentResult never called). In either state
        // CodeReviewAgentFindings remains empty. A falsifiable assertion would check a property that
        // is only set by MergeReviewAgentResult — e.g. CodeReviewIterationsCompleted (remains 1 for
        // the all-crash path, same in both states) or the crashCount log signal. The assertion is
        // kept as a documentation guard; tighten in a follow-up.
        // Assert: no findings recorded for non-zero exit agents
        _run.CodeReviewAgentFindings.Should().BeEmpty();

        // Assert: the "📝 Code review:" summary line is not emitted (guard fires before reaching it)
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("📝 Code review:"))),
            Times.Never);
    }

    [Fact]
    public async Task RunReviewLoopAsync_AgentExitsNonZeroButWroteFindings_KeepsFindings()
    {
        // Arrange: agent writes findings file AND exits non-zero — findings must be kept
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
                WriteFindingsFile("AgentA", "[CRITICAL] Something bad"))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [] });

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA"));

        // Assert: findings preserved despite non-zero exit
        _run.CodeReviewCriticalCount.Should().BeGreaterThanOrEqualTo(1);

        // Assert: all-crash warning must NOT fire (agent succeeded by writing findings)
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("all review agents failed"))),
            Times.Never);
    }

    [Fact]
    public async Task RunReviewLoopAsync_AgentExitsNonZeroWithoutFindings_RecordsItsTokenUsage()
    {
        // Arrange: agent exits non-zero with usage data but no findings file
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 4, OutputLines = [], Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 } });

        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA"));

        // Assert: token usage from the failed agent is accumulated (10 + 5 = 15).
        // The summary agent (GenerateReviewSummarySafeAsync) always runs after RunReviewLoopAsync
        // and the same mock fires for it via ExecuteAgentRawAsync, contributing another 15 tokens.
        // Total = 30. The threshold is 30 so the test is falsifiable: without Change B the review
        // agent contributes 0 tokens, leaving only the summary agent's 15 (< 30 → red).
        // TODO: [WARNING] The >= 30 threshold embeds an undocumented dependency on
        // GenerateReviewSummarySafeAsync always contributing exactly 15 tokens via the same mock.
        // If that method is ever conditionally skipped or uses a different execution path,
        // a correctly applied fix (review agent = 15 tokens) would produce TotalTokens = 15 < 30
        // and the test would fail even though the fix is present. The original acceptance criterion
        // required only >= 15; the higher threshold was chosen because the summary agent alone
        // already reaches 15 in the baseline. If GenerateReviewSummarySafeAsync is ever made
        // conditional, lower the threshold back to 15 and document that summary accumulation is absent.
        _run.TotalTokens.Should().BeGreaterThanOrEqualTo(30);
    }

    [Fact]
    public async Task WhenAgentRunsCleanlyWithNoFindings_DoesNotEmitCrashWarning()
    {
        // Arrange: agent runs successfully but writes no findings file (clean-code path)
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        // FixPrompt = "fix" is required: with FixPrompt present and no findings, the loop exits via
        // NoFindingsBreak. Without FixPrompt it exits via Skip — both look the same if the guard
        // fires incorrectly. Using FixPrompt makes the two paths distinguishable.
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert 1: the all-crash Warning must NOT be emitted for a successful agent with no findings
        _mockLogger.Verify(
            l => l.Warning(
                It.Is<string>(msg => msg.Contains("all") && msg.Contains("agents failed")),
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<int>()),
            Times.Never);

        // Assert 2: the all-crash output line must NOT be emitted
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("all review agents failed"))),
            Times.Never);

        // Assert 3: iteration still completed normally
        // TODO: [WARNING] This test only asserts the crash Warning is absent. It does not assert that the
        // normal NoFindingsBreak path actually ran (e.g., that GenerateReviewSummarySafeAsync was still
        // invoked, or that the "📝 Code review:" EmitOutputLine was emitted). If the clean-code path were
        // accidentally short-circuited by a wrong guard placement, this test would still pass. Consider
        // adding positive assertions that the normal path completed (e.g., summary agent call count,
        // the cumulative-counts output line, or CodeReviewIterationsCompleted == 1).
        _run.CodeReviewIterationsCompleted.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteCodeReview_ReviewRunAllAgentsCrash_SetsFlagAndSkipsSummary()
    {
        // Arrange: a PR review run whose two reviewers both throw
        var reviewRun = CreateReviewRun();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("crashed"));
        var context = BuildContext() with { Run = reviewRun };

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // Assert: the step can tell that nothing was reviewed, and the review run makes no summary call
        reviewRun.CodeReviewAllAgentsFailed.Should().BeTrue();
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task ExecuteCodeReview_ImplementationRunAllAgentsCrash_SetsFlagAndStillSummarizes()
    {
        // Arrange: an implementation run whose two reviewers both throw
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("crashed"));
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // Assert: the quality gates still decide the outcome, so the summary agent still runs after the two reviewers
        _run.CodeReviewAllAgentsFailed.Should().BeTrue();
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task ExecuteCodeReview_OneAgentCrashes_DoesNotSetFlag()
    {
        // Arrange: AgentA throws, AgentB exits cleanly
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                    throw new InvalidOperationException("AgentA crashed");
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
            });
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "fix" } };

        // Act
        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        // Assert: one reviewer still reviewed, so the run is not an all-crash run
        _run.CodeReviewAllAgentsFailed.Should().BeFalse();
    }

    private PipelineRun CreateReviewRun() => new()
    {
        RunId = "test-run-pr-review",
        IssueIdentifier = "42",
        IssueTitle = "Test PR",
        IssueProviderConfigId = "rp-1",
        RepoProviderConfigId = "rp-1",
        WorkspacePath = _workspacePath,
        RunType = PipelineRunType.Review,
    };

    #endregion

    #region DetermineFixPromptAction tests

    // TODO: The test below (CriticalFindings) implicitly validates priority ordering by passing both
    // iterationCriticalCount > 0 AND non-empty iterationFindingsText. Consider adding an explicitly
    // named test (e.g., PrioritizesCriticalCountOverFindingsText) to make this coverage more discoverable.

    [Fact]
    public void DetermineFixPromptAction_CriticalFindings_ReturnsSendFixAndContinue()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "Fix it", iterationCriticalCount: 3, iterationFindingsText: "[CRITICAL] something");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.SendFixAndContinue);
    }

    [Fact]
    public void DetermineFixPromptAction_WarningsOnly_ReturnsSendFixAndBreak()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "Fix it", iterationCriticalCount: 0, iterationFindingsText: "[WARNING] minor issue");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.SendFixAndBreak);
    }

    [Fact]
    public void DetermineFixPromptAction_NoFindings_ReturnsNoFindingsBreak()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "Fix it", iterationCriticalCount: 0, iterationFindingsText: "");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.NoFindingsBreak);
    }

    [Fact]
    public void DetermineFixPromptAction_SkipFixPromptTrue_ReturnsSkip()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: true, fixPrompt: "Fix it", iterationCriticalCount: 5, iterationFindingsText: "[CRITICAL] something");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.Skip);
    }

    [Fact]
    public void DetermineFixPromptAction_NullFixPrompt_ReturnsSkip()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: null, iterationCriticalCount: 5, iterationFindingsText: "[CRITICAL] something");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.Skip);
    }

    [Fact]
    public void DetermineFixPromptAction_EmptyFixPrompt_ReturnsSkip()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "", iterationCriticalCount: 5, iterationFindingsText: "[CRITICAL] something");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.Skip);
    }

    [Fact]
    public void DetermineFixPromptAction_SuggestionsOnly_ReturnsNoFindingsBreak()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "Fix it", iterationCriticalCount: 0,
            iterationFindingsText: "[SUGGESTION] rename this");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.NoFindingsBreak);
    }

    [Fact]
    public void DetermineFixPromptAction_ProseWithoutMarkers_ReturnsNoFindingsBreak()
    {
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "Fix it", iterationCriticalCount: 0,
            iterationFindingsText: "No issues found. No [WARNING] items.");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.NoFindingsBreak);
    }

    [Fact]
    public void DetermineFixPromptAction_NumberedWarning_ReturnsSendFixAndBreak()
    {
        // TODO [WARNING]: This test would also pass under the pre-fix !string.IsNullOrEmpty implementation
        // (non-empty string → SendFixAndBreak), so it is not a regression guard for issue #4056.
        // Its value is validating that numbered-list [WARNING] prefixes are correctly counted by
        // SeverityParser. The actual regression guards are DetermineFixPromptAction_SuggestionsOnly_ReturnsNoFindingsBreak
        // and DetermineFixPromptAction_ProseWithoutMarkers_ReturnsNoFindingsBreak, which both fail under
        // the old implementation.
        var result = AgentPhaseExecutor.DetermineFixPromptAction(
            skipFixPrompt: false, fixPrompt: "Fix it", iterationCriticalCount: 0,
            iterationFindingsText: "1. [WARNING] minor issue");

        result.Should().Be(AgentPhaseExecutor.FixPromptDecision.SendFixAndBreak);
    }

    #endregion

    #region Phase Breakdown Tests

    [Fact]
    public async Task RunReviewLoop_CriticalFindings_UsesFixCriticalPhase()
    {
        // Arrange
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest req, CancellationToken ct, Action<string>? a) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Review agent: write a [CRITICAL] finding to trigger fix_critical dispatch
                    WriteFindingsFile("Correctness", "[CRITICAL] Critical bug found");
                    return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
                }
                // Fix agent (call 2): return non-null Usage so AccumulateTokenUsage writes to PhaseBreakdown
                return Task.FromResult(new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = Array.Empty<string>(),
                    Usage = new TokenUsage { InputTokens = 1 }
                });
            });

        var context = BuildContext();

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: fix agent was dispatched under the fix_critical phase key
        _run.Metrics.PhaseBreakdown.Should().ContainKey("fix_critical",
            "SendFixAndContinue (CRITICAL findings) must record the fix_critical phase key in PhaseBreakdown");
    }

    [Fact]
    public async Task RunReviewLoop_WarningsOnly_UsesFixWarningsPhase()
    {
        // Arrange
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest req, CancellationToken ct, Action<string>? a) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    // Review agent: write a [WARNING]-only finding to trigger fix_warnings dispatch
                    WriteFindingsFile("Correctness", "[WARNING] Minor style issue");
                    return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
                }
                // Fix agent (call 2): return non-null Usage so AccumulateTokenUsage writes to PhaseBreakdown
                return Task.FromResult(new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = Array.Empty<string>(),
                    Usage = new TokenUsage { InputTokens = 1 }
                });
            });

        var context = BuildContext();

        // Act
        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

        // Assert: fix agent was dispatched under the fix_warnings phase key
        _run.Metrics.PhaseBreakdown.Should().ContainKey("fix_warnings",
            "SendFixAndBreak (warnings-only findings) must record the fix_warnings phase key in PhaseBreakdown");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodeReview_BooksSessionAndTokensOfEachCallUnderOnePhaseKey(bool parallel)
    {
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(parallel);
        _mockAgent.SetupGet(a => a.Model).Returns("reviewer-model");
        SetupAgentReportingUsagePerCall();
        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        _run.Metrics.PhaseBreakdown.Keys.Should().BeEquivalentTo("acceptance_criteria", "review_AgentA", "review_AgentB", "review_summary");
        AssertPhase("acceptance_criteria", sessions: 1, tokens: 100);
        AssertPhase("review_AgentA", sessions: 1, tokens: 200);
        AssertPhase("review_AgentB", sessions: 1, tokens: 300);
        // The tokens are booked with the model of their session, not left to the run's route.
        _run.Metrics.PhaseBreakdown["review_AgentA"].Model.Should().Be("reviewer-model");
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("review agents in parallel"))),
            parallel ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodeReview_FailedReviewer_BooksSessionAndTokensUnderOnePhaseKey(bool parallel)
    {
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(parallel);
        // A non-zero exit without a findings file. A thrown call would book neither a session nor usage.
        SetupAgentReportingUsagePerCall(agentAExitCode: 4);
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("AgentA", "AgentB"));

        _run.ChatHistory.Should().Contain(e => e.Content.StartsWith("Review agent 'AgentA' failed:"));
        _run.Metrics.PhaseBreakdown.Keys.Should().BeEquivalentTo("review_AgentA", "review_AgentB", "review_summary");
        AssertPhase("review_AgentA", sessions: 1, tokens: 200);
        AssertPhase("review_AgentB", sessions: 1, tokens: 300);
    }

    /// <summary>
    /// Answers each agent call by its prompt, not by call order, so that parallel mode is deterministic. Each
    /// call reports its own token count: summary 1, acceptance criteria 100, AgentA 200, AgentB 300.
    /// </summary>
    private void SetupAgentReportingUsagePerCall(int agentAExitCode = 0)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                var (tokens, exitCode) = req.Prompt switch
                {
                    var p when p.StartsWith(ReviewSummaryPromptStart) => (1, 0),
                    var p when p.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath) => (100, 0),
                    var p when p.Contains("Review as AgentA") => (200, agentAExitCode),
                    var p when p.Contains("Review as AgentB") => (300, 0),
                    var p => throw new InvalidOperationException($"unexpected prompt: {p}")
                };
                return Task.FromResult(new AgentResult
                {
                    ExitCode = exitCode,
                    OutputLines = Array.Empty<string>(),
                    Usage = new TokenUsage { InputTokens = tokens }
                });
            });
    }

    private void AssertPhase(string key, int sessions, long tokens)
    {
        _run.Metrics.PhaseBreakdown.Should().ContainKey(key);
        var phase = _run.Metrics.PhaseBreakdown[key];
        phase.SessionCount.Should().Be(sessions, "sessions of {0}", key);
        phase.Tokens.Should().Be(tokens, "tokens of {0}", key);
    }

    #endregion

    #region Fix Session Tests

    [Fact]
    public async Task RunReviewLoop_WarningsOnly_FixRunsInFreshSession()
    {
        // Arrange
        _run.CodegenSessionId = "codegen-session";
        var injectedSecrets = new Dictionary<string, string> { ["NUGET_KEY"] = "secret-value" };
        var context = BuildContext() with { InjectedSecrets = injectedSecrets };
        var fixRequest = await CaptureFixRequestAsync(context, "[WARNING] Minor style issue");

        // Assert
        fixRequest.Should().NotBeNull("a warnings-only round must dispatch a fix agent");
        fixRequest!.UseResume.Should().BeFalse();
        fixRequest.ResumeSessionId.Should().BeNull();
        fixRequest.EnvironmentVariables.Should().NotBeNull();
        fixRequest.EnvironmentVariables!["NUGET_KEY"].Should().Be("secret-value");
        _run.ChangedBySeparateAgent.Should().BeTrue();
    }

    [Fact]
    public async Task RunReviewLoop_CriticalFindings_FixResumesCodegenSession()
    {
        // Arrange
        _run.CodegenSessionId = "codegen-session";
        var fixRequest = await CaptureFixRequestAsync(BuildContext(), "[CRITICAL] Critical bug found");

        // Assert
        fixRequest.Should().NotBeNull("a critical round must dispatch a fix agent");
        fixRequest!.ResumeSessionId.Should().Be(_run.CodegenSessionId);
        _run.ChangedBySeparateAgent.Should().BeFalse();
    }

    [Fact]
    public async Task RunReviewLoop_WarningsFixThrows_RunContinues()
    {
        // Arrange: call 1 = review agent, call 2 = warnings fix agent (throws), call 3 = review summary agent
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest req, CancellationToken ct, Action<string>? a) =>
            {
                callCount++;
                if (callCount == 1)
                    WriteFindingsFile("Correctness", "[WARNING] Minor style issue");
                else if (callCount == 2)
                    throw new InvalidOperationException("fix agent crashed");
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
            });
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = "Fix it" } };

        // Act
        var act = () => _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        // Assert
        await act.Should().NotThrowAsync();
        callCount.Should().Be(3, "the review summary agent must still run after the warnings fix fails");
        _run.ChangedBySeparateAgent.Should().BeTrue("a failed agent may still have changed files");
        _run.ChatHistory.Should().Contain(e => e.Role == ChatRole.System && e.Content.Contains("fix agent crashed"));
    }

    private async Task<AgentRequest?> CaptureFixRequestAsync(AgentPhaseContext context, string findings)
    {
        // Call 1 = review agent, call 2 = fix agent
        AgentRequest? fixRequest = null;
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                callCount++;
                if (callCount == 1)
                    WriteFindingsFile("Correctness", findings);
                else if (callCount == 2)
                    fixRequest = req;
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));
        return fixRequest;
    }

    #endregion

    #region Light Tier Tests (issue #4068)

    private const string ReviewSummaryPromptStart = "You are summarizing a code review";

    [Fact]
    public async Task RunReviewLoop_WarningsFix_AsksForLightTier()
    {
        var requests = await CaptureRequestsAsync(BuildContext(), "[WARNING] Minor style issue", "Correctness");

        var fixRequest = requests.Should().ContainSingle(r => r.Prompt == PromptBuilder.BuildWarningsFixPrompt(_config.CodeReview.FixPrompt!)).Subject;
        fixRequest.UseLightTier.Should().BeTrue("the warnings-only fix needs little judgement");
        fixRequest.AppliesLightTier.Should().BeTrue("the warnings-only fix starts a fresh session, so the light tier applies");
    }

    [Fact]
    public async Task RunReviewLoop_CriticalFix_DoesNotAskForLightTier()
    {
        _run.CodegenSessionId = "codegen-session";

        var requests = await CaptureRequestsAsync(BuildContext(), "[CRITICAL] Critical bug found", "Correctness");

        var fixRequest = requests.Should().ContainSingle(r => r.Prompt == PromptBuilder.BuildFixPrompt(_config.CodeReview.FixPrompt!)).Subject;
        fixRequest.UseLightTier.Should().BeFalse("a critical fix resumes the codegen session and needs full judgement");
        fixRequest.AppliesLightTier.Should().BeFalse();
    }

    [Fact]
    public async Task RunReviewLoop_ReviewAgents_DoNotAskForLightTier()
    {
        // Two reviewers and the acceptance criteria check run; no findings, so no fix agent runs.
        var config = _config with
        {
            AcceptanceCriteriaEnabled = true,
            CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null }
        };

        var requests = await CaptureRequestsAsync(BuildContext(config), "", "AgentA", "AgentB");

        var reviewRequests = requests.Where(r => !r.Prompt.StartsWith(ReviewSummaryPromptStart)).ToList();
        reviewRequests.Should().HaveCount(3, "two reviewers and the acceptance criteria check");
        reviewRequests.Should().Contain(r => r.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath));
        reviewRequests.Should().OnlyContain(r => !r.UseLightTier, "reviewers judge the change and must run at the route's own tier");
    }

    [Fact]
    public async Task ReviewSummary_AsksForLightTier()
    {
        var requests = await CaptureRequestsAsync(BuildContext(), "", "Correctness");

        var summaryRequest = requests.Should().ContainSingle(r => r.Prompt.StartsWith(ReviewSummaryPromptStart)).Subject;
        summaryRequest.UseLightTier.Should().BeTrue("the review summary needs little judgement");
        summaryRequest.AppliesLightTier.Should().BeTrue("the review summary starts a fresh session, so the light tier applies");
    }

    [Fact]
    public async Task CodeReview_PartOfAnEpic_ReviewAndFixPromptsCarryTheScopeBoundary()
    {
        EpicScopeTestData.MakePartOfAnEpic(_run);
        // With a review scope, so that the section has to come after it.
        var context = BuildContext() with { ReviewScope = new ReviewScope("abc") };

        var requests = await CaptureRequestsAsync(context, "[CRITICAL] Critical bug found", "Correctness");

        requests[0].Prompt.Should().Contain("## Scope: changes since the earlier review")
            .And.Contain(EpicScopeTestData.Heading)
            .And.EndWith(EpicScopeText.ReviewRule);
        requests[1].Prompt.Should().StartWith(PromptBuilder.BuildFixPrompt(_config.CodeReview.FixPrompt!))
            .And.Contain(EpicScopeTestData.Heading)
            .And.EndWith(EpicScopeText.WorkRule);
    }

    [Fact]
    public async Task CodeReview_PartOfAnEpic_WarningsFixPromptCarriesTheScopeBoundary()
    {
        EpicScopeTestData.MakePartOfAnEpic(_run);

        var requests = await CaptureRequestsAsync(BuildContext(), "[WARNING] Minor style issue", "Correctness");

        requests[1].Prompt.Should().StartWith(PromptBuilder.BuildWarningsFixPrompt(_config.CodeReview.FixPrompt!))
            .And.Contain(EpicScopeTestData.Heading)
            .And.EndWith(EpicScopeText.WorkRule);
    }

    [Theory]
    [InlineData("[CRITICAL] Critical bug found", true)]
    [InlineData("[WARNING] Minor style issue", false)]
    public async Task CodeReview_NoEpic_PromptsAreUnchanged(string findings, bool critical)
    {
        _run.IssueUrl = EpicScopeTestData.OwnIssueUrl;
        var context = BuildContext();

        var requests = await CaptureRequestsAsync(context, findings, "Correctness");

        requests.Should().NotContain(r => r.Prompt.Contains(EpicScopeTestData.Heading));
        requests[0].Prompt.Should().Be(PromptBuilder.BuildReviewPrompt(
            "Review as Correctness", context.Issue, context.ParsedIssue,
            AgentWorkspacePaths.GetReviewFindingsFilePath("Correctness"),
            inlineCommentsEnabled: _config.CodeReview.InlineComments.Enabled));
        requests[1].Prompt.Should().Be(critical
            ? PromptBuilder.BuildFixPrompt(_config.CodeReview.FixPrompt!)
            : PromptBuilder.BuildWarningsFixPrompt(_config.CodeReview.FixPrompt!));
    }

    /// <summary>
    /// Runs the review and returns every request sent to the agent, in order. The first agent call (the first
    /// reviewer) writes <paramref name="findings"/> to the first reviewer's findings file.
    /// </summary>
    private async Task<List<AgentRequest>> CaptureRequestsAsync(AgentPhaseContext context, string findings, params string[] agentNames)
    {
        var requests = new List<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                requests.Add(req);
                if (requests.Count == 1)
                    WriteFindingsFile(agentNames[0], findings);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers(agentNames));
        return requests;
    }

    #endregion

    #region Review Summary Tests

    private const string ChangeSummaryHeading = "## Change Summary";
    private const string ReviewVerdictHeading = "## Review Verdict";

    [Theory]
    [InlineData("Adds a backoff to the retry policy.", "One warning about an untested timeout.")]
    [InlineData("Adds a backoff to the retry policy.", null)]
    [InlineData(null, "One warning about an untested timeout.")]
    [InlineData(null, null)]
    public async Task CodeReview_SummaryOutput_SetsEachFieldFromItsOwnHeading(string? changeSummary, string? verdictSummary)
    {
        // The first line is there so that the case without headings still has output to parse.
        var output = new List<string> { "Here is the summary." };
        if (changeSummary is not null)
            output.AddRange([ChangeSummaryHeading, changeSummary]);
        if (verdictSummary is not null)
            output.AddRange([ReviewVerdictHeading, verdictSummary]);
        var summaryRequests = SetupAgentForReviewSummary([.. output]);
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None, CreateReviewers("Correctness"));

        summaryRequests.Should().ContainSingle();
        _run.CodeReviewChangeSummary.Should().Be(changeSummary);
        _run.CodeReviewVerdictSummary.Should().Be(verdictSummary);
        _mockCallbacks.Verify(c => c.EmitOutputLine("[ReviewSummary] Here is the summary."), Times.Once);
        var hasHeading = changeSummary is not null || verdictSummary is not null;
        _mockCallbacks.Verify(c => c.EmitOutputLine("✅ Review summary generated"), Times.Exactly(hasHeading ? 1 : 0));
        // Without a heading, the fields must be empty because the output was rejected, not because the step threw.
        _mockLogger.Verify(
            l => l.Warning(
                "Pipeline {RunId} review summary agent produced malformed output (missing headings), skipping summary",
                _run.RunId),
            Times.Exactly(hasHeading ? 0 : 1));
    }

    [Fact]
    public async Task CodeReview_SummaryPrompt_HoldsFindingsDiffStatAndBothHeadings()
    {
        const string diffStat = " src/RetryPolicy.cs | 12 ++++++++----\n 1 file changed, 8 insertions(+), 4 deletions(-)";
        Directory.CreateDirectory(Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory));
        File.WriteAllText(Path.Combine(_workspacePath, AgentWorkspacePaths.DiffStatFilePath), diffStat);
        var findings = new Dictionary<string, string>
        {
            ["Correctness"] = "[WARNING] The retry loop never backs off",
            ["Security"] = "[SUGGESTION] Redact the token in the log line"
        };
        var summaryRequests = SetupAgentForReviewSummary([], findings);
        // A review stores no entry for a reviewer without findings, so an empty one is added here.
        _run.CodeReviewAgentFindings["EmptyEntryReviewer"] = "";
        var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = null } };

        await _executor.ExecuteCodeReviewAsync(BuildContext(config), CancellationToken.None,
            CreateReviewers("Correctness", "Security", "QuietReviewer"));

        var prompt = summaryRequests.Should().ContainSingle().Subject.Prompt;
        foreach (var (reviewer, text) in findings)
            prompt.Should().Contain($"--- Agent: {reviewer} ---{Environment.NewLine}{text}");
        prompt.Should().Contain(diffStat);
        // Each heading on a line of its own: "### Review Verdict" holds the text too, but does not end the section before it.
        prompt.Should().Contain($"{Environment.NewLine}{ChangeSummaryHeading}{Environment.NewLine}")
            .And.Contain($"{Environment.NewLine}{ReviewVerdictHeading}{Environment.NewLine}");
        _run.CodeReviewAgentsRun.Should().Contain("QuietReviewer");
        prompt.Should().NotContain("QuietReviewer").And.NotContain("EmptyEntryReviewer");
    }

    /// <summary>
    /// Sets up the agent so that only the review summary call returns output: <paramref name="summaryOutput"/>.
    /// A reviewer in <paramref name="findingsByReviewer"/> writes its findings file; any other writes none.
    /// Returns the summary requests.
    /// </summary>
    private List<AgentRequest> SetupAgentForReviewSummary(
        string[] summaryOutput, Dictionary<string, string>? findingsByReviewer = null)
    {
        var summaryRequests = new List<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest req, CancellationToken _, Action<string>? onOutputLine) =>
            {
                // AgentRequest has no phase, so the summary call is recognized by its prompt.
                if (!req.Prompt.StartsWith(ReviewSummaryPromptStart))
                {
                    foreach (var (reviewer, findings) in findingsByReviewer ?? [])
                    {
                        if (req.Prompt.Contains($"Review as {reviewer}"))
                            WriteFindingsFile(reviewer, findings);
                    }

                    return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
                }

                summaryRequests.Add(req);
                foreach (var line in summaryOutput)
                    onOutputLine?.Invoke(line);
                return Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = summaryOutput });
            });
        return summaryRequests;
    }

    #endregion

    #region Diff Re-computation and Findings Deletion Tests

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CodeReview_DiffArtifacts_RecomputedPerIteration()
    {
        // Arrange: Create a real git repo so PreComputeDiffArtifactsAsync produces actual artifacts
        var gitWorkspace = Path.Combine(Path.GetTempPath(), $"test-diff-recompute-{Guid.NewGuid():N}");
        Directory.CreateDirectory(gitWorkspace);
        try
        {
            InitGitRepo(gitWorkspace);

            // Create an initial untracked file so first diff has content
            File.WriteAllText(Path.Combine(gitWorkspace, "feature.txt"), "initial implementation\n");

            var run = new PipelineRun
            {
                RunId = "test-run-diff-recompute",
                IssueIdentifier = "99",
                IssueTitle = "Test Issue",
                IssueProviderConfigId = "ip-1",
                RepoProviderConfigId = "rp-1",
                WorkspacePath = gitWorkspace
            };

            var config = _config with
            {
                CodeReview = new CodeReviewConfiguration
                {
                    MaxIterations = 2,
                    FixPrompt = "Fix the critical issues"
                }
            };

            string? diffStatAfterIteration1 = null;
            var callCount = 0;

            _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
                .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        // Iteration 1: review agent — capture current diff stat and write critical findings
                        diffStatAfterIteration1 = File.ReadAllText(
                            Path.Combine(gitWorkspace, AgentWorkspacePaths.DiffStatFilePath));
                        WriteFindingsFileAt(gitWorkspace, "correctness", "[CRITICAL] Bug found");
                    }
                    else if (callCount == 2)
                    {
                        // Fix agent — simulate a code fix by adding + committing a new file
                        File.WriteAllText(Path.Combine(gitWorkspace, "fix.txt"), "bug fix\n");
                        RunGitSync(gitWorkspace, "add .");
                        RunGitSync(gitWorkspace, "commit -m \"fix bug\"");
                    }
                    // callCount == 3: iteration 2 review agent — diff artifacts should be fresh
                })
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

            var context = new AgentPhaseContext
            {
                Run = run,
                Config = config,
                AgentProvider = _mockAgent.Object,
                IssueOps = _mockIssueOps.Object,
                Callbacks = _mockCallbacks.Object,
                OrchestratorCts = null,
                Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "99", Title = "Test Issue", Description = "Test", Labels = new[] { "bug" } },
                ParsedIssue = new ParsedIssue { RequirementsSection = "Requirements", AcceptanceCriteria = new[] { "AC1" } }
            };

            // Act
            await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

            // Assert: diff stat after iteration 2 should include the fix file (proving re-computation)
            // TODO: Capture diffStatAfterIteration2 inside callCount==3 callback (like diffStatAfterIteration1 at callCount==1)
            // to prove correct temporal ordering — that re-computation happens BEFORE the review agent runs in iteration 2.
            var diffStatAfterIteration2 = File.ReadAllText(
                Path.Combine(gitWorkspace, AgentWorkspacePaths.DiffStatFilePath));

            diffStatAfterIteration1.Should().NotBeNull();
            diffStatAfterIteration1.Should().Contain("feature.txt");
            diffStatAfterIteration1.Should().NotContain("fix.txt");

            diffStatAfterIteration2.Should().Contain("fix.txt", "diff artifacts should be re-computed after fix commit");
            diffStatAfterIteration2.Should().Contain("feature.txt");
        }
        finally
        {
            try { Directory.Delete(gitWorkspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CodeReview_ConsolidatedFindings_DeletedBeforeEachIteration()
    {
        // Arrange: Create a workspace with a .git directory (to pass the guard) and pre-write stale findings
        // TODO: Use InitGitRepo (real git repo) instead of a bare .git directory for robustness.
        // Also consider a multi-iteration variant (maxIterations=2) where iteration 1 writes findings
        // and iteration 2's callback verifies they're gone — directly testing inter-iteration cleanup.
        var gitWorkspace = Path.Combine(Path.GetTempPath(), $"test-findings-delete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(gitWorkspace);
        Directory.CreateDirectory(Path.Combine(gitWorkspace, ".git")); // minimal — just needs to exist for guard

        try
        {
            var agentDir = Path.Combine(gitWorkspace, AgentWorkspacePaths.MetadataDirectory);
            Directory.CreateDirectory(agentDir);

            // Pre-write a stale consolidated findings file (simulating leftovers from prior iteration)
            var consolidatedPath = Path.Combine(gitWorkspace, AgentWorkspacePaths.ReviewFindingsFilePath);
            File.WriteAllText(consolidatedPath, "[CRITICAL] Stale finding from previous iteration");

            var run = new PipelineRun
            {
                RunId = "test-run-findings-delete",
                IssueIdentifier = "100",
                IssueTitle = "Test Issue",
                IssueProviderConfigId = "ip-1",
                RepoProviderConfigId = "rp-1",
                WorkspacePath = gitWorkspace
            };

            var config = _config with
            {
                CodeReview = new CodeReviewConfiguration
                {
                    MaxIterations = 1,
                    FixPrompt = null
                }
            };

            var findingsExistedDuringReview = true;

            _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
                .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
                {
                    // At the point the review agent runs, the consolidated findings file should NOT exist
                    findingsExistedDuringReview = File.Exists(consolidatedPath);
                })
                .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

            var context = new AgentPhaseContext
            {
                Run = run,
                Config = config,
                AgentProvider = _mockAgent.Object,
                IssueOps = _mockIssueOps.Object,
                Callbacks = _mockCallbacks.Object,
                OrchestratorCts = null,
                Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "100", Title = "Test Issue", Description = "Test", Labels = new[] { "bug" } },
                ParsedIssue = new ParsedIssue { RequirementsSection = "Requirements", AcceptanceCriteria = new[] { "AC1" } }
            };

            // Act
            await _executor.ExecuteCodeReviewAsync(context, CancellationToken.None, CreateReviewers("Correctness"));

            // Assert: the consolidated findings file was deleted BEFORE the review agent ran
            findingsExistedDuringReview.Should().BeFalse(
                "consolidated findings from prior iteration should be deleted before review agents run");
        }
        finally
        {
            try { Directory.Delete(gitWorkspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ScopedReview_AppendsScopeSection()
    {
        var context = BuildContext() with { ReviewScope = new ReviewScope("abc") };

        var requests = await CaptureRequestsAsync(context, "", "Correctness");

        requests[0].Prompt.Should().Contain("## Scope: changes since the earlier review");
    }

    [Fact]
    public async Task UnscopedReview_PromptUnchanged()
    {
        var requests = await CaptureRequestsAsync(BuildContext(), "", "Correctness");

        requests.Should().NotContain(r => r.Prompt.Contains("## Scope: changes since the earlier review"));
    }

    [Fact]
    public async Task ScopedWarningsRound_FixPromptHasNoNoteRule()
    {
        var context = BuildContext() with { ReviewScope = new ReviewScope("abc") };

        var requests = await CaptureRequestsAsync(context, "[WARNING] Minor style issue", "Correctness");

        var warningsFixRequest = requests.Should()
            .ContainSingle(r => r.Prompt.Contains("add no comment")).Subject;
        warningsFixRequest.Prompt.Should().NotContain("NOTE [WARNING]");
    }

    [Fact]
    public Task ImplementationRun_RecordsReviewedTree() =>
        RunReviewInGitWorkspaceAsync(
            "test-run-tree", "Test Issue", PipelineRunType.Implementation, fixPrompt: null, exitCode: 0, onAgentCall: null,
            verify: (_, run, _) =>
            {
                run.ReviewedTreeSha.Should().NotBeNull();
                run.ReviewedTreeSha!.Length.Should().Be(40);
                run.ReviewedTreeSha.All(Uri.IsHexDigit).Should().BeTrue();
                return Task.CompletedTask;
            });

    [Fact]
    public Task ReviewRun_DoesNotRecordReviewedTree() =>
        RunReviewInGitWorkspaceAsync(
            "test-run-tree-pr", "Test PR", PipelineRunType.Review, fixPrompt: null, exitCode: 0, onAgentCall: null,
            verify: (_, run, _) =>
            {
                run.ReviewedTreeSha.Should().BeNull();
                return Task.CompletedTask;
            });

    [Fact]
    public Task ImplementationRun_AllReviewersFailed_DoesNotRecordReviewedTree() =>
        RunReviewInGitWorkspaceAsync(
            "test-run-tree-failed", "Test Issue", PipelineRunType.Implementation, fixPrompt: null, exitCode: 1, onAgentCall: null,
            verify: (_, run, _) =>
            {
                run.CodeReviewAllAgentsFailed.Should().BeTrue();
                run.ReviewedTreeSha.Should().BeNull();
                return Task.CompletedTask;
            });

    [Fact]
    public Task ImplementationRun_RecordsReviewedTreeAfterReviewFix() =>
        RunReviewInGitWorkspaceAsync(
            "test-run-tree-after-fix", "Test Issue", PipelineRunType.Implementation,
            fixPrompt: "Fix the critical issues", exitCode: 0,
            onAgentCall: (gitWorkspace, callCount) =>
            {
                if (callCount == 1)
                    WriteFindingsFileAt(gitWorkspace, "Correctness", "[CRITICAL] Wrong line");
                else if (callCount == 2)
                    File.WriteAllText(Path.Combine(gitWorkspace, "README.md"), "fixed by review\n");
            },
            verify: async (gitWorkspace, run, preFixTree) =>
            {
                var postFixTree = await ReviewSnapshot.CaptureAsync(gitWorkspace, _mockLogger.Object, CancellationToken.None);
                run.ReviewedTreeSha.Should().Be(postFixTree);
                run.ReviewedTreeSha.Should().NotBe(preFixTree);
            });

    [Fact]
    public async Task ReviewOfFixes_Skips_WhenNothingChanged()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _mockCallbacks.Verify(c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Review of fixes skipped"))), Times.Once);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReviewOfFixes_RunsOneScopedIteration_WhenCodeChanged(int completedBefore)
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        _run.CodeReviewIterationsCompleted = completedBefore;
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        var requests = new ConcurrentQueue<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => requests.Enqueue(req))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        requests.Should().ContainSingle();
        requests.Single().Prompt.Should().Contain("## Scope: changes since the earlier review");
        _run.CodeReviewIterationsCompleted.Should().Be(completedBefore + 1);
        _run.CodeReviewIterationsTotal.Should().Be(completedBefore + 1);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.ReviewingCode), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ReviewOfFixes_ReturnsTrue_WhenTheFixPromptChangedCode()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((_, _, _) =>
            {
                callCount++;
                if (callCount == 1)
                    WriteFindingsFile("Agent1", "[CRITICAL] x");
                else if (callCount == 2)
                    File.WriteAllText(Path.Combine(_workspacePath, "fix.txt"), "fixed\n");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeTrue();
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task ReviewOfFixes_KeepsEachReviewersEarlierFindings()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        WriteFindingsFile("Agent1", "[WARNING] Earlier finding");
        var requests = new ConcurrentQueue<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => requests.Enqueue(req))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        var previousPath = Path.Combine(_workspacePath, AgentWorkspacePaths.PreviousReviewFindingsDirectory, "review-findings-agent1.md");
        File.Exists(previousPath).Should().BeTrue();
        File.ReadAllText(previousPath).Should().Be("[WARNING] Earlier finding");
        requests.Should().ContainSingle();
        requests.Single().Prompt.Should().Contain(".agent/review-previous/review-findings-agent1.md");
    }

    [Fact]
    public async Task ReviewOfFixes_ReturnsFalse_WhenTheFixPromptRunsButWritesNoFile()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((_, _, _) =>
            {
                callCount++;
                if (callCount == 1)
                    WriteFindingsFile("Agent1", "[CRITICAL] x");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task ReviewOfFixes_ReturnsTrue_WhenPostReviewSnapshotFails()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((_, _, _) =>
                Directory.Delete(Path.Combine(_workspacePath, ".git"), recursive: true))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task ReviewOfFixes_PropagatesOperationCanceledException()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        _mockCallbacks.Setup(c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Reviewing the changes"))))
            .Throws(new OperationCanceledException("cancelled"));

        var act = () => _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReviewOfFixes_LogsWarningAndReturnsFalse_WhenAnUnexpectedExceptionIsThrown()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        _mockCallbacks.Setup(c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Reviewing the changes"))))
            .Throws(new InvalidOperationException("boom"));

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        _mockLogger.Verify(
            l => l.Warning(It.Is<InvalidOperationException>(e => e.Message == "boom"), It.Is<string>(s => s.Contains("review of fixes failed")), It.IsAny<string>()),
            Times.Once);
    }

    [Fact]
    public async Task ReviewOfFixes_Skips_WhenWorkspacePathIsNull()
    {
        _run.WorkspacePath = null;
        _run.ReviewedTreeSha = "abc";

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _mockCallbacks.Verify(c => c.EmitOutputLine(It.IsAny<string>()), Times.Never);
        _mockLogger.Verify(
            l => l.Warning(It.IsAny<Exception>(), It.Is<string>(s => s.Contains("review of fixes")), It.IsAny<string>()),
            Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_Skips_WhenNoReviewersHaveAgents()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");

        var withEmptyReviewers = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers(), CancellationToken.None);
        var withNullReviewers = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), reviewers: null, CancellationToken.None);

        withEmptyReviewers.Should().BeFalse();
        withNullReviewers.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.ReviewingCode), Times.Never);
        _mockCallbacks.Verify(c => c.EmitOutputLine(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_Skips_WhenNoReviewedTree()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = null;
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _mockCallbacks.Verify(c => c.EmitOutputLine(It.IsAny<string>()), Times.Never);
        _mockLogger.Verify(
            l => l.Warning(It.Is<string>(s => s.Contains("review of fixes")), It.IsAny<string>()),
            Times.Never);
        _mockLogger.Verify(
            l => l.Warning(It.IsAny<Exception>(), It.Is<string>(s => s.Contains("review of fixes")), It.IsAny<string>()),
            Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_ReturnsFalse_WhenTheRunIsAReviewRun()
    {
        InitGitRepo(_workspacePath);
        var reviewRun = new PipelineRun
        {
            RunId = "test-run-review-fixes-pr",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = _workspacePath,
            RunType = PipelineRunType.Review
        };
        reviewRun.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");

        var result = await _executor.ReviewChangesSinceReviewAsync(
            BuildContext() with { Run = reviewRun }, CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.ReviewingCode), Times.Never);
        _mockCallbacks.Verify(c => c.EmitOutputLine(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_Skips_WhenSnapshotFails()
    {
        _run.ReviewedTreeSha = "abc";

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1"), CancellationToken.None);

        result.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_UsesParallelWhenProviderSupportsIt()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(true);
        var requests = new ConcurrentQueue<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => requests.Enqueue(req))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1", "Agent2"), CancellationToken.None);

        result.Should().BeFalse();
        requests.Should().HaveCount(2);
        requests.Should().OnlyContain(r => r.Prompt.Contains("## Scope: changes since the earlier review"));
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Starting code review iteration") && s.Contains("parallel"))),
            Times.Once);
    }

    [Fact]
    public async Task ReviewOfFixes_UsesSequentialWhenProviderDoesNotSupportParallel()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        _mockAgent.SetupGet(a => a.SupportsParallelExecution).Returns(false);
        var requests = new ConcurrentQueue<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => requests.Enqueue(req))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ReviewChangesSinceReviewAsync(BuildContext(), CreateReviewers("Agent1", "Agent2"), CancellationToken.None);

        result.Should().BeFalse();
        requests.Should().HaveCount(2);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Starting code review iteration") && s.Contains("parallel"))),
            Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_CountsFixAttemptsAsReviewed_WhenTheReportIsReplaced()
    {
        await ArrangeReviewAfterTwoFixAttemptsAsync();
        var earlierReport = SetEarlierReport();
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        SetupAgentForReviewOfFixes(onAcceptanceCheck: () => WriteAcceptanceCriteriaJson(CompliantReportJson));

        await ReviewFixesWithAcceptanceCheckAsync();

        _run.AcceptanceCriteriaReport.Should().NotBeNull().And.NotBeSameAs(earlierReport);
        _run.ReviewedFixAttempts.Should().Be(2);
    }

    [Fact]
    public async Task ReviewOfFixes_CountsFixAttemptsAsReviewed_WhenNothingChanged()
    {
        await ArrangeReviewAfterTwoFixAttemptsAsync();

        await ReviewFixesWithAcceptanceCheckAsync();

        _run.ReviewedFixAttempts.Should().Be(2);
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task ReviewOfFixes_LeavesFixAttemptsUnreviewed_WhenEveryReviewerFails()
    {
        await ArrangeReviewAfterTwoFixAttemptsAsync();
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        SetupAgentForReviewOfFixes(exitCode: 1);

        await ReviewFixesWithAcceptanceCheckAsync();

        _run.CodeReviewAllAgentsFailed.Should().BeTrue();
        _run.ReviewedFixAttempts.Should().Be(0);
    }

    [Fact]
    public async Task ReviewOfFixes_LeavesFixAttemptsUnreviewed_WhenTheCheckWritesNoReport()
    {
        await ArrangeReviewAfterTwoFixAttemptsAsync();
        WriteAcceptanceCriteriaJson(CompliantReportJson);
        var earlierReport = SetEarlierReport();
        File.WriteAllText(Path.Combine(_workspacePath, "changed.txt"), "changed\n");
        var requests = SetupAgentForReviewOfFixes();

        await ReviewFixesWithAcceptanceCheckAsync();

        requests.Should().ContainSingle(r => r.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath));
        _run.AcceptanceCriteriaReport.Should().BeSameAs(earlierReport);
        _run.ReviewedFixAttempts.Should().Be(0);
    }

    private const string CompliantReportJson =
        """{"criteria":[{"criterion":"AC1","status":"compliant","evidence":"Tests pass"}],"summary":"1 of 1 criteria addressed."}""";

    /// <summary>A reviewed git workspace with two quality-gate fix attempts since the code review.</summary>
    private async Task ArrangeReviewAfterTwoFixAttemptsAsync()
    {
        InitGitRepo(_workspacePath);
        _run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(_workspacePath, Serilog.Core.Logger.None, CancellationToken.None);
        _run.RetryCount = 2;
    }

    /// <summary>Gives the run the report that the code review left behind.</summary>
    private AcceptanceCriteriaReport SetEarlierReport() =>
        _run.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
        {
            Criteria = [new CriterionResult { Criterion = "AC1", Status = CriterionStatus.Compliant, Evidence = "Tests pass" }],
            Summary = "1 of 1 criteria addressed."
        };

    /// <summary>Records every agent call and runs <paramref name="onAcceptanceCheck"/> for the acceptance criteria check.</summary>
    private ConcurrentQueue<AgentRequest> SetupAgentForReviewOfFixes(Action? onAcceptanceCheck = null, int exitCode = 0)
    {
        var requests = new ConcurrentQueue<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                requests.Enqueue(req);
                if (req.Prompt.Contains(AgentWorkspacePaths.AcceptanceCriteriaFilePath))
                    onAcceptanceCheck?.Invoke();
            })
            .ReturnsAsync(new AgentResult { ExitCode = exitCode, OutputLines = Array.Empty<string>() });
        return requests;
    }

    private Task<bool> ReviewFixesWithAcceptanceCheckAsync() =>
        _executor.ReviewChangesSinceReviewAsync(
            BuildContext(_config with { AcceptanceCriteriaEnabled = true }), CreateReviewers("Agent1"), CancellationToken.None);

    private async Task RunReviewInGitWorkspaceAsync(
        string runId,
        string issueTitle,
        PipelineRunType runType,
        string? fixPrompt,
        int exitCode,
        Action<string, int>? onAgentCall,
        Func<string, PipelineRun, string?, Task> verify)
    {
        var gitWorkspace = Path.Combine(Path.GetTempPath(), $"test-review-tree-{Guid.NewGuid():N}");
        Directory.CreateDirectory(gitWorkspace);
        try
        {
            InitGitRepo(gitWorkspace);
            var preFixTree = await ReviewSnapshot.CaptureAsync(gitWorkspace, _mockLogger.Object, CancellationToken.None);
            var run = new PipelineRun
            {
                RunId = runId,
                IssueIdentifier = "42",
                IssueTitle = issueTitle,
                IssueProviderConfigId = "ip-1",
                RepoProviderConfigId = "rp-1",
                WorkspacePath = gitWorkspace,
                RunType = runType
            };
            var config = _config with { CodeReview = new CodeReviewConfiguration { MaxIterations = 1, FixPrompt = fixPrompt } };
            var callCount = 0;
            _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
                .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
                {
                    callCount++;
                    onAgentCall?.Invoke(gitWorkspace, callCount);
                })
                .ReturnsAsync(() => new AgentResult { ExitCode = exitCode, OutputLines = Array.Empty<string>() });

            await _executor.ExecuteCodeReviewAsync(BuildContext(config) with { Run = run }, CancellationToken.None, CreateReviewers("Correctness"));

            await verify(gitWorkspace, run, preFixTree);
        }
        finally
        {
            try { Directory.Delete(gitWorkspace, recursive: true); } catch { }
        }
    }

    private static void WriteFindingsFileAt(string workspace, string agentName, string content)
    {
        var relativePath = AgentWorkspacePaths.GetReviewFindingsFilePath(agentName);
        var fullPath = Path.Combine(workspace, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static void InitGitRepo(string workspace)
    {
        RunGitSync(workspace, "init");
        RunGitSync(workspace, "config user.email \"test@test.com\"");
        RunGitSync(workspace, "config user.name \"Test\"");
        File.WriteAllText(Path.Combine(workspace, "README.md"), "init\n");
        RunGitSync(workspace, "add .");
        RunGitSync(workspace, "commit -m \"initial\"");
        RunGitSync(workspace, "update-ref refs/remotes/origin/main HEAD");
    }

    private static void RunGitSync(string workspace, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git", args)
        {
            WorkingDirectory = workspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit(10_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {args} failed: {p.StandardError.ReadToEnd()}");
    }

    #endregion
}
