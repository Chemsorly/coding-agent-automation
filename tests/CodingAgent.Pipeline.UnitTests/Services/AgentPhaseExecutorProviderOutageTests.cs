using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// A model provider outage during analysis is an infrastructure failure, not a problem with the issue.
/// </summary>
public class AgentPhaseExecutorProviderOutageTests : IDisposable
{
    private readonly string _workspacePath = Path.Combine(Path.GetTempPath(), $"analysis-outage-{Guid.NewGuid():N}");

    public AgentPhaseExecutorProviderOutageTests() => Directory.CreateDirectory(_workspacePath);

    public void Dispose()
    {
        try { Directory.Delete(_workspacePath, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    // A rate limit or overload is sent again by the agent call itself (AgentStallMonitor) before the phase sees it;
    // credentials and configuration problems cannot recover, so they are sent once.
    [Theory]
    [InlineData(AgentErrorCategory.ProviderRateLimit, AgentStallMonitor.MaxProviderRetries + 1)]
    [InlineData(AgentErrorCategory.ProviderOverload, AgentStallMonitor.MaxProviderRetries + 1)]
    [InlineData(AgentErrorCategory.PermanentAuthFailure, 1)]
    [InlineData(AgentErrorCategory.ProviderMisconfigured, 1)]
    public async Task ProviderOutageDuringAnalysis_FailsAsInfrastructure_WithoutLabellingTheIssue(AgentErrorCategory category, int expectedAgentCalls)
    {
        var agent = new Mock<IAgentProvider>();
        var issueOps = new Mock<IAgentIssueOperations>();
        var callbacks = new Mock<IPipelineCallbacks>();
        agent.Setup(a => a.GetHealthStatus()).Returns(new AgentHealthStatus { IsExecuting = true, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        agent.Setup(a => a.EnsureSessionAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = ["provider said no"], ErrorCategory = category });

        var run = new PipelineRun
        {
            RunId = "outage",
            IssueIdentifier = "42",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            WorkspacePath = _workspacePath
        };
        var context = new AgentPhaseContext
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1),
                MaxAnalysisRetries = 2,
                AnalysisReviewEnabled = false,
                TransientRetryDelay = TimeSpan.Zero
            },
            AgentProvider = agent.Object,
            IssueOps = issueOps.Object,
            Callbacks = callbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "t", Description = "d", Labels = ["bug"] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "r", AcceptanceCriteria = ["a"] }
        };

        var proceed = await new AgentPhaseExecutor(new Mock<Serilog.ILogger>().Object)
            .ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

        proceed.Should().BeFalse();
        run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        run.FailureReason.Should().EndWith(": provider said no", "the operator needs the provider's own reason");
        // The API turns this category into ProviderUnavailable and queues the run again, so the phase
        // records no final label and swaps nothing on either channel (issue #4558).
        run.FinalLabel.Should().BeNull();
        issueOps.Verify(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        callbacks.Verify(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        agent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(expectedAgentCalls),
            "the analysis phase never retries a provider failure; only the agent call retries a rate limit or overload");
        callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
    }

    [Fact]
    public async Task ProviderMisconfiguredDuringWarmUpWithExistingAnalysis_FailsAsInfrastructure()
    {
        var agent = new Mock<IAgentProvider>();
        var issueOps = new Mock<IAgentIssueOperations>();
        var callbacks = new Mock<IPipelineCallbacks>();
        agent.Setup(a => a.GetHealthStatus()).Returns(new AgentHealthStatus { IsExecuting = true, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        agent.Setup(a => a.EnsureSessionAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProviderUnavailableException(AgentErrorCategory.ProviderMisconfigured, "kiro-cli refused its configuration: x"));

        var run = new PipelineRun
        {
            RunId = "outage-warmup",
            IssueIdentifier = "42",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            WorkspacePath = _workspacePath
        };
        var context = new AgentPhaseContext
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1),
                MaxAnalysisRetries = 2,
                AnalysisReviewEnabled = false
            },
            AgentProvider = agent.Object,
            IssueOps = issueOps.Object,
            Callbacks = callbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "t", Description = "d", Labels = ["bug"] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "r", AcceptanceCriteria = ["a"] }
        };

        var issueComments = new[]
        {
            new IssueComment { Id = "1", Body = $"{CommentMarkers.AnalysisHeader}\nExisting analysis content that is long enough to satisfy checks", Author = "bot", CreatedAt = DateTime.UtcNow }
        };

        var proceed = await new AgentPhaseExecutor(new Mock<Serilog.ILogger>().Object)
            .ExecuteAnalysisPhaseAsync(context, issueComments, false, CancellationToken.None);

        proceed.Should().BeFalse();
        run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        run.FinalLabel.Should().BeNull();
        issueOps.Verify(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        callbacks.Verify(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
    }

    [Fact]
    public async Task ProviderOutageDuringAnalysis_WhenHistoryWriteThrows_Propagates()
    {
        var agent = new Mock<IAgentProvider>();
        var issueOps = new Mock<IAgentIssueOperations>();
        var callbacks = new Mock<IPipelineCallbacks>();
        agent.Setup(a => a.GetHealthStatus()).Returns(new AgentHealthStatus { IsExecuting = true, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = ["provider said no"], ErrorCategory = AgentErrorCategory.PermanentAuthFailure });
        callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .ThrowsAsync(new InvalidOperationException("history down"));

        var run = new PipelineRun
        {
            RunId = "outage-history",
            IssueIdentifier = "42",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            WorkspacePath = _workspacePath
        };
        var context = new AgentPhaseContext
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1),
                MaxAnalysisRetries = 0,
                AnalysisReviewEnabled = false,
                TransientRetryDelay = TimeSpan.Zero
            },
            AgentProvider = agent.Object,
            IssueOps = issueOps.Object,
            Callbacks = callbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "t", Description = "d", Labels = ["bug"] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "r", AcceptanceCriteria = ["a"] }
        };

        var act = () => new AgentPhaseExecutor(new Mock<Serilog.ILogger>().Object)
            .ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

        // No catch was added around the shared helper's history write.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("history down");
        run.CompletedAt.Should().NotBeNull("the run is finalized before the history write");
    }
}
