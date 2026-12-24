using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.Services;
using Microsoft.AspNetCore.SignalR;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Tests for AgentHub issue-provider proxy methods (RequestCreateIssue, RequestListOpenIssues,
/// RequestListClosedIssues, RequestGetIssue, RequestListComments, RequestUpdateComment,
/// RequestCreateIssueForProvider).
/// These methods route through ExecuteWithIssueProviderAsync and were previously uncovered.
/// </summary>
public sealed class AgentHubIssueProxyTests
{
    private readonly Mock<IAgentHubFacade> _mockFacade = new();
    private readonly Mock<IHubIssueOperations> _mockIssueOps = new();
    private readonly Mock<ILogger> _mockLogger = new();

    private AgentHub CreateHub(string connectionId = "conn-1")
    {
        var hub = new AgentHub(new AgentHubDependencies(
            _mockFacade.Object,
            Mock.Of<IChatNotifier>(),
            Mock.Of<IChangeNotifier>(),
            Mock.Of<IHubConsolidationOperations>(),
            _mockIssueOps.Object,
            Mock.Of<IAgentJobLifecycleService>(),
            Mock.Of<IAgentTokenRefreshService>(),
            _mockLogger.Object,
            Mock.Of<IAgentOrphanRecoveryService>(), HubTestHelpers.CreateNoOpHubContext()));

        var mockContext = new Mock<HubCallerContext>();
        mockContext.Setup(c => c.ConnectionId).Returns(connectionId);
        hub.Context = mockContext.Object;

        return hub;
    }

    private static PipelineRun CreateRun(
        string jobId = "job-1", string issueProviderConfigId = "issue-cfg-1", PipelineRunType runType = PipelineRunType.Implementation) => new()
    {
        RunId = jobId,
        IssueIdentifier = "org/repo#42",
        IssueTitle = "Test Issue",
        IssueProviderConfigId = issueProviderConfigId,
        RepoProviderConfigId = "repo-cfg-1",
        RunType = runType
    };

    private (ProviderConfig Config, Mock<IIssueProvider> Provider) SetupIssueProvider(string configId = "issue-cfg-1")
    {
        var config = new ProviderConfig
        {
            Id = configId,
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Test"
        };
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _mockFacade
            .Setup(f => f.GetProviderConfigByIdAsync(configId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        _mockFacade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        return (config, mockProvider);
    }

    // ── RequestLabelChange — logs before swap ─────────────────────────────

    [Fact]
    public async Task RequestLabelChange_ValidLabel_LogsAndSwaps()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        var hub = CreateHub();
        await hub.RequestLabelChange("job-1", AgentLabels.Done);

        _mockIssueOps.Verify(o => o.SwapLabelAsync(run, AgentLabels.Done), Times.Once);
    }

    // ── RequestCreateIssue ────────────────────────────────────────────────

    [Fact]
    public async Task RequestCreateIssue_NullTitle_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestCreateIssue("job-1", null!, "body", new[] { "label" });
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestCreateIssue_NullBody_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestCreateIssue("job-1", "title", null!, new[] { "label" });
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestCreateIssue_NullLabels_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestCreateIssue("job-1", "title", "body", null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestCreateIssue_NoRun_ThrowsHubException()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssue("job-1", "title", "body", new[] { "label" });
        await act.Should().ThrowAsync<HubException>().WithMessage("*No active run or work item*");
    }

    [Fact]
    public async Task RequestCreateIssue_Success_ReturnsCreatedIssue()
    {
        var run = CreateRun(runType: PipelineRunType.Decomposition);
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        var expected = new CreatedIssueResult { Identifier = "org/repo#99", Url = "https://github.com/org/repo/issues/99" };
        mockProvider.Setup(p => p.CreateIssueAsync("title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        result.Should().Be(expected);
    }

    [Fact]
    public async Task RequestCreateIssue_ProviderThrows_WrapsAsHubException()
    {
        var run = CreateRun(runType: PipelineRunType.Decomposition);
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.CreateIssueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API rate limit"));

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssue("job-1", "title", "body", Array.Empty<string>());
        await act.Should().ThrowAsync<HubException>().WithMessage("*create issue*");
    }

    // ── RequestListOpenIssues ─────────────────────────────────────────────

    [Fact]
    public async Task RequestListOpenIssues_Success_ReturnsList()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        var expected = new PagedResult<IssueSummary>
        {
            Items = new List<IssueSummary>(),
            Page = 1,
            PageSize = 25,
            HasMore = false
        };
        mockProvider.Setup(p => p.ListOpenIssuesAsync(1, 25, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var hub = CreateHub();
        var result = await hub.RequestListOpenIssues("job-1", 1, 25, null);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task RequestListOpenIssues_UnknownRun_ThrowsHubException()
    {
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(Array.Empty<ProviderConfig>());

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssues(new JobId("ghost"), 1, 10, null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*No active run*");
    }

    // ── RequestListClosedIssues ───────────────────────────────────────────

    [Fact]
    public async Task RequestListClosedIssues_Success_ReturnsList()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        var expected = new PagedResult<IssueSummary>
        {
            Items = new List<IssueSummary>(),
            Page = 1,
            PageSize = 25,
            HasMore = false
        };
        mockProvider.Setup(p => p.ListClosedIssuesAsync(1, 25, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var hub = CreateHub();
        var result = await hub.RequestListClosedIssues("job-1", 1, 25, null, null);

        result.Should().Be(expected);
    }

    // ── RequestGetIssue ───────────────────────────────────────────────────

    [Fact]
    public async Task RequestGetIssue_NullIdentifier_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestGetIssue_Success_ReturnsDetail()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        var expected = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "42",
            Title = "Test",
            Description = "Test description",
            Labels = Array.Empty<string>()
        };
        mockProvider.Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>())).ReturnsAsync(expected);

        var hub = CreateHub();
        var result = await hub.RequestGetIssue("job-1", "42");

        result.Should().Be(expected);
    }

    [Fact]
    public async Task RequestGetIssue_ProviderThrows_WrapsAsHubException()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Not found"));

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", "99");
        await act.Should().ThrowAsync<HubException>().WithMessage("*get issue*");
    }

    // ── RequestListComments ───────────────────────────────────────────────

    [Fact]
    public async Task RequestListComments_NullIdentifier_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestListComments("job-1", null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestListComments_Success_ReturnsComments()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        IReadOnlyList<IssueComment> comments = new List<IssueComment>
        {
            new() { Id = "c1", Author = "user1", Body = "First comment", CreatedAt = DateTime.UtcNow }
        };
        mockProvider.Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>())).ReturnsAsync(comments);

        var hub = CreateHub();
        var result = await hub.RequestListComments("job-1", "42");

        result.Should().HaveCount(1);
        result[0].Id.Should().Be("c1");
    }

    // ── HubException pass-through regression tests (issue #3279) ─────────
    // Guard against a regression where the hub's outer catch(Exception) re-wraps a HubException
    // thrown by ResolveIssueProviderForRunAsync (e.g. "No active run or work item found…") with a
    // "Request{Name} failed …" prefix, which would silently disable CreateSignalRPipeline's
    // "Failed to " / "No active run" retry predicates.
    //
    // The regression path: GetRun returns null AND the DB fallback also returns null.
    // ResolveIssueProviderForRunAsync then throws HubException("No active run or work item found…").
    // That HubException bypasses ExecuteWithIssueProviderAsync's inner catch (which only wraps
    // exceptions from the operation delegate) and reaches the hub method's outer catch directly.
    // Pre-fix: the outer catch(Exception ex) re-wrapped it as "Request{Name} failed for job …:
    //   No active run or work item found…" — the retry predicate would not match.
    // Post-fix: catch(HubException){throw;} re-throws it unchanged so the predicate can fire.

    [Fact]
    public async Task RequestGetIssue_ResolveProviderThrowsHubException_PropagatesUnchanged()
    {
        // Arrange: no in-memory run and no DB fallback — ResolveIssueProviderForRunAsync throws
        // HubException("No active run or work item found for job job-1").
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", "42");

        // Assert: message is NOT re-wrapped with "RequestGetIssue failed …" prefix.
        // A re-wrapped message would start with "RequestGetIssue" instead of "No active run".
        var thrown = await act.Should().ThrowAsync<HubException>();
        thrown.Which.Message.Should().NotStartWith("RequestGetIssue failed",
            "a re-wrapped message would disable CreateSignalRPipeline's retry predicate");
        thrown.Which.Message.Should().Contain("No active run or work item",
            "the original HubException message from ResolveIssueProviderForRunAsync must propagate");
    }

    [Fact]
    public async Task RequestListOpenIssues_ResolveProviderThrowsHubException_PropagatesUnchanged()
    {
        // Arrange: same ResolveIssueProviderForRunAsync failure path as RequestGetIssue above.
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssues("job-1", 1, 25, null);

        var thrown = await act.Should().ThrowAsync<HubException>();
        thrown.Which.Message.Should().NotStartWith("RequestListOpenIssues failed",
            "a re-wrapped message would disable CreateSignalRPipeline's retry predicate");
        thrown.Which.Message.Should().Contain("No active run or work item",
            "the original HubException message from ResolveIssueProviderForRunAsync must propagate");
    }

    [Fact]
    public async Task RequestListClosedIssues_ResolveProviderThrowsHubException_PropagatesUnchanged()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestListClosedIssues("job-1", 1, 25, null, null);

        var thrown = await act.Should().ThrowAsync<HubException>();
        thrown.Which.Message.Should().NotStartWith("RequestListClosedIssues failed",
            "a re-wrapped message would disable CreateSignalRPipeline's retry predicate");
        thrown.Which.Message.Should().Contain("No active run or work item",
            "the original HubException message from ResolveIssueProviderForRunAsync must propagate");
    }

    [Fact]
    public async Task RequestListComments_ResolveProviderThrowsHubException_PropagatesUnchanged()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestListComments("job-1", "42");

        var thrown = await act.Should().ThrowAsync<HubException>();
        thrown.Which.Message.Should().NotStartWith("RequestListComments failed",
            "a re-wrapped message would disable CreateSignalRPipeline's retry predicate");
        thrown.Which.Message.Should().Contain("No active run or work item",
            "the original HubException message from ResolveIssueProviderForRunAsync must propagate");
    }

    // ── RequestUpdateComment ──────────────────────────────────────────────

    [Fact]
    public async Task RequestUpdateComment_NullIssueId_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestUpdateComment("job-1", null!, "comment-1", "body");
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestUpdateComment_NullCommentId_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestUpdateComment("job-1", "issue-1", null!, "body");
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestUpdateComment_NullBody_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestUpdateComment("job-1", "issue-1", "comment-1", null!);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestUpdateComment_Success_CallsProvider()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), 1L, "updated body", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var hub = CreateHub();
        await hub.RequestUpdateComment("job-1", "org/repo#42", "1", "updated body");

        mockProvider.Verify(p => p.UpdateCommentAsync(new IssueIdentifier("org/repo#42"), 1L, "updated body", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestUpdateComment_ProviderThrows_WrapsAsHubException()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Permission denied"));

        var hub = CreateHub();
        var act = () => hub.RequestUpdateComment("job-1", "org/repo#42", "1", "body");
        await act.Should().ThrowAsync<HubException>().WithMessage("*update comment*");
    }

    [Fact]
    public async Task RequestUpdateComment_NonNumericCommentId_ThrowsHubException()
    {
        // After the type change, the hub parses the wire-string commentId to long before
        // calling IIssueProvider. A non-numeric commentId must surface as HubException
        // (wrapped by ExecuteWithIssueProviderAsync) rather than silently failing.
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(CreateRun());
        var (_, mockProvider) = SetupIssueProvider();

        var hub = CreateHub();
        var act = () => hub.RequestUpdateComment(
            new JobId("job-1"), "org/repo#42", "not-a-number", "body");

        // ExecuteWithIssueProviderAsync wraps all failures as HubException,
        // so the ArgumentException from the parse guard becomes a HubException.
        await act.Should().ThrowAsync<HubException>().WithMessage("*numeric comment ID*");
        mockProvider.Verify(p => p.UpdateCommentAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestUpdateComment_WhenTheIssueIsNotTheRunsOwn_ShouldRefuseWithoutCallingTheProvider()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(CreateRun());
        var (_, mockProvider) = SetupIssueProvider();

        var act = () => CreateHub().RequestUpdateComment("job-1", "org/repo#7", "1", "edited");

        await act.Should().ThrowAsync<HubException>().WithMessage("*only update comments on its own issue*");
        mockProvider.Verify(p => p.UpdateCommentAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockFacade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task RequestUpdateComment_WithoutInMemoryRun_ShouldTakeTheIssueFromTheWorkItem()
    {
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("org/repo#42", "issue-cfg-1"));
        var (_, mockProvider) = SetupIssueProvider();
        var hub = CreateHub();

        await hub.RequestUpdateComment("job-1", "org/repo#42", "5", "new");
        var act = () => hub.RequestUpdateComment("job-1", "org/repo#7", "5", "new");

        await act.Should().ThrowAsync<HubException>();
        mockProvider.Verify(p => p.UpdateCommentAsync(new IssueIdentifier("org/repo#42"), 5L, "new", It.IsAny<CancellationToken>()), Times.Once);
        mockProvider.Verify(p => p.UpdateCommentAsync(
            new IssueIdentifier("org/repo#7"), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestUpdateComment_WhenTheRunIsUnknown_ShouldRefuse()
    {
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var act = () => CreateHub().RequestUpdateComment("job-1", "org/repo#42", "5", "new");

        await act.Should().ThrowAsync<HubException>().WithMessage("*No active run or work item*");
        _mockFacade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    // ── RequestCreateIssueForProvider ─────────────────────────────────────

    [Fact]
    public async Task RequestCreateIssueForProvider_NullConfigId_Throws()
    {
        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider("job-1", null!, "title", "body", new[] { "label" });
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_NoRun_ThrowsHubException()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider("job-1", "cfg-x", "title", "body", new[] { "label" });
        await act.Should().ThrowAsync<HubException>().WithMessage("*No active run*");
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_Success_ReturnsCreatedIssue()
    {
        var run = CreateRun(issueProviderConfigId: "cross-repo-cfg", runType: PipelineRunType.Decomposition);
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        var config = new ProviderConfig { Id = "cross-repo-cfg", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Cross" };
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var expected = new CreatedIssueResult { Identifier = "other/repo#10", Url = "https://example.com/10" };
        mockProvider.Setup(p => p.CreateIssueAsync("title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { config });
        _mockFacade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssueForProvider("job-1", "cross-repo-cfg", "title", "body", new[] { "bug" });

        result.Should().Be(expected);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_ProviderThrows_WrapsAsHubException()
    {
        var run = CreateRun(issueProviderConfigId: "cfg-fail", runType: PipelineRunType.Decomposition);
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        var config = new ProviderConfig { Id = "cfg-fail", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Fail" };
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockProvider.Setup(p => p.CreateIssueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Service unavailable"));

        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { config });
        _mockFacade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider("job-1", "cfg-fail", "title", "body", new[] { "bug" });
        await act.Should().ThrowAsync<HubException>().WithMessage("*Failed to create issue*");
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_ProviderConfigNotFound_ThrowsHubException()
    {
        var run = CreateDecompositionRun();
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(Array.Empty<ProviderConfig>());

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "missing-provider", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*missing-provider*not found*");
    }

    // ── ExecuteWithIssueProviderAsync — no provider config found ─────────

    [Fact]
    public async Task RequestGetIssue_NoProviderConfig_ThrowsHubException()
    {
        // Use a run with a config ID that has no matching provider config
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test",
            IssueProviderConfigId = "missing-config",
            RepoProviderConfigId = "repo-cfg-1"
        };
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        _mockFacade
            .Setup(f => f.GetProviderConfigByIdAsync("missing-config", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", "42");
        await act.Should().ThrowAsync<HubException>().WithMessage("*missing-config*not found*");
        _mockFacade.Verify(f => f.GetProviderConfigByIdAsync("missing-config", ProviderKind.Issue,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestGetIssue_NoProviderConfig_LogsErrorLevel()
    {
        // ResolveIssueProviderForRunAsync must log at Error (not Warning) when the issue config is missing.
        var run = new PipelineRun
        {
            RunId = "job-err",
            IssueIdentifier = "org/repo#99",
            IssueTitle = "Test",
            IssueProviderConfigId = "missing-err-cfg",
            RepoProviderConfigId = "repo-cfg-1"
        };
        _mockFacade.Setup(f => f.GetRun("job-err")).Returns(run);
        _mockFacade
            .Setup(f => f.GetProviderConfigByIdAsync("missing-err-cfg", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-err", "99");
        await act.Should().ThrowAsync<HubException>();

        // Error log must fire (not Warning) — this is a critical failure path.
        // ResolveRequiredAsync logs Error with template "Provider config {ConfigId} ({Kind}) not found."
        // Arg 0 = config ID (string), Arg 1 = ProviderKind.
        _mockLogger.Verify(l => l.Error(
            It.IsAny<string>(),
            It.Is<string>(id => id == "missing-err-cfg"),
            It.Is<ProviderKind>(k => k == ProviderKind.Issue)), Times.AtLeastOnce);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_ProviderInProjectTemplates_Succeeds()
    {
        // Test A: provider belongs to the run's project via a template — allowed for a project epic's decomposition
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "own-cfg",
            RepoProviderConfigId = "repo-cfg-1",
            RunType = PipelineRunType.Decomposition,
            ProjectId = "proj-1"
        };
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        var config = new ProviderConfig { Id = "cross-repo-cfg", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Cross" };
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var expected = new CreatedIssueResult { Identifier = "other/repo#10", Url = "https://example.com/10" };
        mockProvider.Setup(p => p.CreateIssueAsync("title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { config });
        _mockFacade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        // The run is bound to the project's epic tracker (a project epic), and the project has a
        // template whose IssueProviderId matches the requested provider
        _mockFacade.Setup(f => f.GetProjectByIdAsync("proj-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineProject { Id = "proj-1", Name = "Project", EpicIssueProviderId = "own-cfg" });
        var template = new PipelineJobTemplate { Id = "tmpl-1", Name = "Cross Repo", IssueProviderId = "cross-repo-cfg", RepoProviderId = "repo-cfg-2" };
        _mockFacade.Setup(f => f.LoadTemplatesForProjectAsync("proj-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var hub = CreateHub();
        var result = await hub.RequestCreateIssueForProvider("job-1", "cross-repo-cfg", "title", "body", new[] { "bug" });

        result.Should().Be(expected);
        _mockFacade.Verify(f => f.LoadTemplatesForProjectAsync("proj-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_OwnProvider_FastPathNoTemplateLookup()
    {
        // Test B: requesting run's own IssueProviderConfigId — fast path, no template lookup
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "own-cfg",
            RepoProviderConfigId = "repo-cfg-1",
            RunType = PipelineRunType.Decomposition,
            ProjectId = "proj-1"
        };
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        var config = new ProviderConfig { Id = "own-cfg", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Own" };
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var expected = new CreatedIssueResult { Identifier = "org/repo#99", Url = "https://example.com/99" };
        mockProvider.Setup(p => p.CreateIssueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { config });
        _mockFacade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssueForProvider("job-1", "own-cfg", "title", "body", new[] { "bug" });

        result.Should().Be(expected);
        // Fast path: own provider must not trigger template lookup
        _mockFacade.Verify(f => f.LoadTemplatesForProjectAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_ProviderNotInProject_ThrowsHubException()
    {
        // Test C: provider exists system-wide but is not in the run's project — rejected
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "own-cfg",
            RepoProviderConfigId = "repo-cfg-1",
            RunType = PipelineRunType.Decomposition,
            ProjectId = "proj-1"
        };
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        // The provider exists in the system
        var config = new ProviderConfig { Id = "other-project-cfg", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Other" };
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { config });

        // A project epic, but the project's templates only reference own-cfg, not other-project-cfg
        _mockFacade.Setup(f => f.GetProjectByIdAsync("proj-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineProject { Id = "proj-1", Name = "Project", EpicIssueProviderId = "own-cfg" });
        var template = new PipelineJobTemplate { Id = "tmpl-1", Name = "Own Template", IssueProviderId = "own-cfg", RepoProviderId = "repo-cfg-1" };
        _mockFacade.Setup(f => f.LoadTemplatesForProjectAsync("proj-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider("job-1", "other-project-cfg", "title", "body", new[] { "bug" });
        await act.Should().ThrowAsync<HubException>().WithMessage("*not in the scope*");
        _mockFacade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_NullProjectId_OtherProviderRejected()
    {
        // Test D: run.ProjectId is null — the run may only create issues in its own tracker
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "own-cfg",
            RepoProviderConfigId = "repo-cfg-1",
            RunType = PipelineRunType.Decomposition,
            ProjectId = null   // no project assigned
        };
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);

        var config = new ProviderConfig { Id = "any-other-cfg", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Any" };
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { config });

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider("job-1", "any-other-cfg", "title", "body", Array.Empty<string>());

        await act.Should().ThrowAsync<HubException>().WithMessage("*not in the scope*");
        _mockFacade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
        // Null ProjectId must never trigger project or template lookups
        _mockFacade.Verify(f => f.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockFacade.Verify(f => f.LoadTemplatesForProjectAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── ResolveIssueProviderForRunAsync — Warning logged before HubException ──

    /// <summary>
    /// AC1: When run is not found, a Warning is emitted before throwing HubException,
    /// so the cross-replica state miss is visible in API logs.
    /// Moq verification targets the typed generic overload Warning(string, T) —
    /// NOT the extension method (which cannot be intercepted by Moq).
    /// </summary>
    // TODO: Moq generic overload resolution for Serilog ILogger.Warning is fragile. If Serilog
    // declares both Warning(string, object) and Warning<T>(string, T), Moq may match the non-generic
    // object overload instead of Warning<string>, causing Verify to fail with "never invoked" even
    // though the warning was emitted — or vice versa. If these tests produce false-green results
    // after a Serilog upgrade or call-site type change, review which overload is being bound.
    [Fact]
    public async Task RequestGetIssue_RunNotFound_LogsWarningBeforeThrowingHubException()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", "42");

        await act.Should().ThrowAsync<HubException>().WithMessage("*No active run or work item*");

        // Warning(string messageTemplate, T propertyValue) — "... {JobId} ..." with string jobId
        // TODO: [WARNING] The assertion predicate was relaxed from
        //   s.Contains("no active run") && s.Contains("{JobId}") + Times.Once
        // to just s.Contains("{JobId}") + Times.AtLeastOnce because the DB fallback path now emits
        // two Warning(string, string) calls before throwing. The current predicate matches any
        // Warning call that has a {JobId} parameter, including the "attempting DB fallback" line.
        // If the terminal "no active run or work item" warning were accidentally removed, this
        // test would still pass because the first warning also contains {JobId}. Consider tightening
        // to Times.Exactly(2) and verifying that at least one call contains "no active run or work item"
        // (or splitting into two focused log-assertion tests) to restore the original contract.
        _mockLogger.Verify(
            l => l.Warning(
                It.Is<string>(s => s.Contains("{JobId}")),
                It.Is<string>(s => s == "job-1")),
            Times.AtLeastOnce);
    }

    /// <summary>
    /// AC1: When issue provider config is not found, an Error is emitted (via ResolveRequiredAsync)
    /// before throwing HubException, so the missing-config failure is visible in API logs.
    /// Moq verification targets the typed generic overload Error(string, T0, T1).
    /// </summary>
    // TODO: Same Moq generic overload resolution fragility as the run-not-found test above.
    // The two-arg Error(string, T0, T1) overload matching depends on Serilog's ILogger generic
    // interface structure. A Serilog upgrade or parameter type change could silently affect
    // which overload is bound. Argument order is correct (configId first, kind second) but
    // should be re-validated if tests start producing unexpected verification failures.
    // TODO [WARNING]: The test name and original XML-doc summary say "LogsWarning" but
    // ResolveRequiredAsync now logs at Error level. The name should be renamed to
    // RequestGetIssue_ProviderConfigNotFound_LogsErrorBeforeThrowingHubException to match the
    // actual assertion and avoid misleading future maintainers. The XML-doc above has been
    // updated but the method name requires a rename refactor across the test class.
    [Fact]
    public async Task RequestGetIssue_ProviderConfigNotFound_LogsWarningBeforeThrowingHubException()
    {
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test",
            IssueProviderConfigId = "missing-config",
            RepoProviderConfigId = "repo-cfg-1"
        };
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        _mockFacade
            .Setup(f => f.GetProviderConfigByIdAsync("missing-config", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null); // no matching config

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", "42");

        await act.Should().ThrowAsync<HubException>().WithMessage("*missing-config*");

        // ResolveRequiredAsync logs Error with template "Provider config {ConfigId} ({Kind}) not found."
        // Arg 0 = config ID (string), Arg 1 = ProviderKind.Issue
        _mockLogger.Verify(
            l => l.Error(
                It.IsAny<string>(),
                It.Is<string>(s => s == "missing-config"),
                It.Is<ProviderKind>(k => k == ProviderKind.Issue)),
            Times.Once);
        _mockFacade.Verify(f => f.GetProviderConfigByIdAsync("missing-config", ProviderKind.Issue,
            It.IsAny<CancellationToken>()), Times.Once);
    }
    /// </summary>
    [Fact]
    public async Task RequestListOpenIssues_RunNotFound_LogsWarningBeforeThrowingHubException()
    {
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssues("job-1", 1, 25, null);

        await act.Should().ThrowAsync<HubException>();

        // TODO: [WARNING] Same weakened assertion as RequestGetIssue_RunNotFound_LogsWarning — the
        // predicate s.Contains("{JobId}") + Times.AtLeastOnce matches any Warning with a {JobId}
        // parameter, including the "attempting DB fallback" line. The terminal "no active run or
        // work item" warning could be silently dropped without this test failing. Tighten to
        // Times.Exactly(2) or add a check for the specific terminal message (e.g.
        // s.Contains("no active run or work item")) to restore the original contract strength.
        _mockLogger.Verify(
            l => l.Warning(
                It.Is<string>(s => s.Contains("{JobId}")),
                It.Is<string>(s => s == "job-1")),
            Times.AtLeastOnce);
    }

    // ── ResolveIssueProviderForRunAsync — DB fallback ─────────────────────

    /// <summary>
    /// When GetRun returns null but the WorkItem exists in the database, the DB fallback must
    /// succeed and the operation must complete as if the run were in memory.
    /// Covers cross-replica state misses and mid-run kiro-cli sub-process restarts.
    /// </summary>
    [Fact]
    public async Task RequestGetIssue_RunNull_DbFallbackSucceeds_ReturnsIssueDetail()
    {
        // No in-memory run
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);

        // DB fallback returns metadata with IssueProviderConfigId
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("org/repo#42", "issue-cfg-1"));

        var (_, mockProvider) = SetupIssueProvider("issue-cfg-1");
        var expected = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "42",
            Title = "Issue via DB fallback",
            Description = "Resolved from WorkItem metadata",
            Labels = Array.Empty<string>()
        };
        mockProvider.Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>())).ReturnsAsync(expected);

        var hub = CreateHub();
        var result = await hub.RequestGetIssue("job-1", "42");

        result.Should().Be(expected, "DB fallback must resolve the provider and complete the operation");
        // TODO: [WARNING] Both the Setup and the Verify use It.IsAny<JobId>() — if the production
        // code passes a different job ID to GetWorkItemIssueMetadataAsync (e.g. a corrupted value
        // or a hardcoded default), the test still passes. Tighten to
        //   It.Is<JobId>(j => j.Value == "job-1")
        // in both Setup and Verify to lock in that the correct JobId is forwarded to the fallback.
        _mockFacade.Verify(
            f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "GetWorkItemIssueMetadataAsync must be called exactly once when GetRun returns null");
    }

    /// <summary>
    /// When both GetRun and the DB fallback return null, a HubException must be thrown with a
    /// message indicating that neither the run nor the WorkItem could be found.
    /// </summary>
    [Fact]
    public async Task RequestGetIssue_RunNull_DbFallbackReturnsNull_ThrowsHubException()
    {
        // No in-memory run
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns((PipelineRun?)null);

        // DB fallback also returns null — no WorkItem exists
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string, string)?)null);

        var hub = CreateHub();
        var act = () => hub.RequestGetIssue("job-1", "42");

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*No active run or work item*",
                "the error message must reflect that both the run and the DB fallback were exhausted");

        _mockFacade.Verify(
            f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "GetWorkItemIssueMetadataAsync must be attempted before throwing");
    }

    // ── Outer catch with context — RequestListOpenIssues / Closed / Comments ──

    [Fact]
    public async Task RequestListOpenIssues_ProviderThrows_WrapsAsHubException()
    {
        // Arrange: provider resolves successfully but throws a non-HubException during list call.
        // ExecuteWithIssueProviderAsync catches it and re-throws as HubException("Failed to …").
        // The outer catch(HubException){throw;} passes it through unchanged.
        // TODO: [WARNING] The original assertion also verified ex.Which.InnerException.BeOfType<HubException>()
        // which confirmed ExecuteWithIssueProviderAsync was the catch site. That assertion was
        // removed when the outer catch was refactored (issue #3279). Re-adding it would lock in
        // that the message is produced by ExecuteWithIssueProviderAsync, not some other path.
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("upstream 503"));

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssues("job-1", 1, 25, null);

        // HubException propagates with the "Failed to …" prefix from ExecuteWithIssueProviderAsync.
        // The message must start with "Failed to " so CreateSignalRPipeline's predicate fires.
        var ex = await act.Should().ThrowAsync<HubException>();
        ex.Which.Message.Should().StartWith("Failed to ");
        ex.Which.Message.Should().Contain("list open issues");
    }

    [Fact]
    public async Task RequestListClosedIssues_ProviderThrows_WrapsAsHubException()
    {
        // TODO: [WARNING] The original assertion also verified ex.Which.InnerException.BeOfType<HubException>()
        // which confirmed ExecuteWithIssueProviderAsync was the catch site. That assertion was
        // removed when the outer catch was refactored (issue #3279). Re-adding it would lock in
        // that the message is produced by ExecuteWithIssueProviderAsync, not some other path.
        // (TestQualityReviewer finding — AgentHubIssueProxyTests.cs:940)
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.ListClosedIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("upstream 503"));

        var hub = CreateHub();
        var act = () => hub.RequestListClosedIssues("job-1", 1, 25, null, null);

        var ex = await act.Should().ThrowAsync<HubException>();
        ex.Which.Message.Should().StartWith("Failed to ");
        ex.Which.Message.Should().Contain("list closed issues");
    }

    [Fact]
    public async Task RequestListComments_ProviderThrows_WrapsAsHubException()
    {
        // TODO: [WARNING] The original assertion also verified ex.Which.InnerException.BeOfType<HubException>()
        // which confirmed ExecuteWithIssueProviderAsync was the catch site. That assertion was
        // removed when the outer catch was refactored (issue #3279). Re-adding it would lock in
        // that the message is produced by ExecuteWithIssueProviderAsync, not some other path.
        // (TestQualityReviewer finding — AgentHubIssueProxyTests.cs:940)
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun("job-1")).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();
        mockProvider.Setup(p => p.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("upstream 503"));

        var hub = CreateHub();
        var act = () => hub.RequestListComments("job-1", "42");

        var ex = await act.Should().ThrowAsync<HubException>();
        ex.Which.Message.Should().StartWith("Failed to ");
        ex.Which.Message.Should().Contain("list comments");
    }

    // ── RequestCreateIssueForProvider — different provider, projectId empty → rejected

    [Fact]
    public async Task RequestCreateIssueForProvider_EmptyProjectId_RejectsOtherProvider()
    {
        var run = CreateDecompositionRun(projectId: "", issueProviderConfigId: "ip-1");
        var otherConfig = MakeProviderConfig("ip-other");

        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new[] { otherConfig });

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-other", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-other*not in the scope*");
        _mockFacade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    // ── RequestCreateIssueForProvider — project epic: provider outside the project → HubException

    [Fact]
    public async Task RequestCreateIssueForProvider_ProjectEpic_ProviderNotInProject_ThrowsHubException()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        SetupScopeCheck(run, "ip-foreign", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-foreign", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-foreign*not in the scope*");
    }

    // ── RequestCreateIssueForProvider — project epic: a disabled template's tracker → HubException

    [Fact]
    public async Task RequestCreateIssueForProvider_ProjectEpic_DisabledTemplatesTracker_ThrowsHubException()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        SetupScopeCheck(run, "ip-disabled", epicTrackerId: "ip-1",
            EnabledTemplate("ip-disabled") with { Enabled = false });

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-disabled", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-disabled*not in the scope*");
    }

    // ── RequestCreateIssueForProvider — repo epic: another template's tracker → HubException

    [Fact]
    public async Task RequestCreateIssueForProvider_RepoEpic_OtherTemplatesTracker_ThrowsHubException()
    {
        // The run is bound to its template's tracker (ip-1), not to the project's epic tracker (ip-epics),
        // so it is a repo epic and may only create issues in its own tracker.
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        SetupScopeCheck(run, "ip-allowed", epicTrackerId: "ip-epics", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-allowed", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-allowed*not in the scope*");
    }

    // ── RequestCreateIssueForProvider — the run's project no longer exists → HubException

    [Fact]
    public async Task RequestCreateIssueForProvider_ProjectNotFound_ThrowsHubException()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        SetupScopeCheck(run, "ip-allowed", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));
        _mockFacade.Setup(f => f.GetProjectByIdAsync("proj-A", It.IsAny<CancellationToken>()))
               .ReturnsAsync((PipelineProject?)null);

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-allowed", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-allowed*not in the scope*");
    }

    // ── RequestCreateIssueForProvider — only a decomposition run may leave its tracker

    [Theory]
    [InlineData(PipelineRunType.Implementation)]
    [InlineData(PipelineRunType.Review)]
    [InlineData(PipelineRunType.DecompositionAnalysis)]
    public async Task RequestCreateIssueForProvider_OtherRunTypeOnTheEpicTracker_ThrowsHubException(PipelineRunType runType)
    {
        // The epic tracker is also a template's tracker, so that template's other runs are bound to it too
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1", runType: runType);
        SetupScopeCheck(run, "ip-allowed", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-allowed", "title", "body", []);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*only a decomposition run may create issues*");
        _mockFacade.Verify(f => f.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static PipelineJobTemplate EnabledTemplate(string issueProviderId) => new()
    {
        Id = $"tmpl-{issueProviderId}",
        Name = $"template-{issueProviderId}",
        IssueProviderId = issueProviderId,
        RepoProviderId = "rp-1",
        Enabled = true
    };

    /// <summary>
    /// Sets up a run of project proj-A with the given epic tracker and templates, and an issue provider
    /// for <paramref name="targetProviderId"/> that creates org/repo#100.
    /// </summary>
    private Mock<IIssueProvider> SetupScopeCheck(
        PipelineRun run, string targetProviderId, string epicTrackerId, params PipelineJobTemplate[] templates)
    {
        var targetConfig = MakeProviderConfig(targetProviderId);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockProvider.Setup(p => p.CreateIssueAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreatedIssueResult { Identifier = "org/repo#100", Url = "https://example.com/100" });

        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new[] { targetConfig });
        _mockFacade.Setup(f => f.GetProjectByIdAsync("proj-A", It.IsAny<CancellationToken>()))
               .ReturnsAsync(new PipelineProject { Id = "proj-A", Name = "A", EpicIssueProviderId = epicTrackerId });
        _mockFacade.Setup(f => f.LoadTemplatesForProjectAsync("proj-A", It.IsAny<CancellationToken>()))
               .ReturnsAsync(templates);
        _mockFacade.Setup(f => f.CreateIssueProvider(targetConfig))
               .Returns(mockProvider.Object);
        return mockProvider;
    }

    // ── RequestListOpenIssuesForProvider — scope checks (AC2) ─────────────

    [Fact]
    public async Task RequestListOpenIssuesForProvider_RunNotFound_ThrowsHubException()
    {
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(Array.Empty<ProviderConfig>());

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssuesForProvider(new JobId("ghost"), "ip-1", 1, 50, null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*No active run*");
    }

    [Fact]
    public async Task RequestListOpenIssuesForProvider_ProviderConfigNotFound_ThrowsHubException()
    {
        var run = CreateDecompositionRun();
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(Array.Empty<ProviderConfig>());

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "missing-provider", 1, 50, null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*missing-provider*not found*");
    }

    [Fact]
    public async Task RequestListOpenIssuesForProvider_RejectsProviderOutsideProjectEpicScope()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        SetupScopeCheckForListing(run, "ip-foreign", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "ip-foreign", 1, 50, null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-foreign*not in the scope*");
    }

    [Fact]
    public async Task RequestListOpenIssuesForProvider_AllowsOwnTracker()
    {
        var run = CreateDecompositionRun(issueProviderConfigId: "ip-1");
        var providerConfig = MakeProviderConfig("ip-1");
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockProvider.Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [], HasMore = false, Page = 1, PageSize = 50 });

        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new[] { providerConfig });
        _mockFacade.Setup(f => f.CreateIssueProvider(providerConfig)).Returns(mockProvider.Object);

        var hub = CreateHub();
        // Passing the run's own IssueProviderConfigId — must succeed without scope check
        var result = await hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "ip-1", 1, 50, null);

        result.Should().NotBeNull();
        mockProvider.Verify(p => p.ListOpenIssuesAsync(1, 50, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestListOpenIssuesForProvider_AllowsEnabledTemplateTrackerForProjectEpic()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        var mockProvider = SetupScopeCheckForListing(run, "ip-allowed", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var result = await hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "ip-allowed", 1, 50, null);

        result.Should().NotBeNull();
        mockProvider.Verify(p => p.ListOpenIssuesAsync(1, 50, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestListOpenIssuesForProvider_RejectsNonDecompositionRun()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1", runType: PipelineRunType.Implementation);
        SetupScopeCheckForListing(run, "ip-allowed", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestListOpenIssuesForProvider(new JobId("job-1"), "ip-allowed", 1, 50, null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-allowed*not in the scope*");
    }

    // ── RequestListClosedIssuesForProvider — scope checks (AC2) ───────────

    // TODO: RequestListClosedIssuesForProvider has only two tests (reject out-of-scope, allow enabled template),
    // while RequestListOpenIssuesForProvider has six. Add symmetric coverage for:
    //   - run-not-found → HubException
    //   - provider-config-not-found → HubException
    //   - own-tracker-always-allowed (no scope check required)
    //   - non-decomposition-run-rejected
    // The early-exit guards (run null, config missing) are shared via IsInProjectEpicScopeAsync but are
    // only exercised against the open variant; a regression in the closed variant would go undetected.
    // See review finding: asymmetric closed-issues coverage.

    [Fact]
    public async Task RequestListClosedIssuesForProvider_RejectsProviderOutsideProjectEpicScope()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        SetupScopeCheckForListing(run, "ip-foreign", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestListClosedIssuesForProvider(new JobId("job-1"), "ip-foreign", 1, 50, null, since: null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-foreign*not in the scope*");
    }

    [Fact]
    public async Task RequestListClosedIssuesForProvider_AllowsEnabledTemplateTrackerForProjectEpic()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        var mockProvider = SetupScopeCheckForListing(run, "ip-allowed", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var result = await hub.RequestListClosedIssuesForProvider(new JobId("job-1"), "ip-allowed", 1, 50, null, since: null);

        result.Should().NotBeNull();
        mockProvider.Verify(p => p.ListClosedIssuesAsync(1, 50, null, null, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestListClosedIssuesForProvider_RunNotFound_ThrowsHubException()
    {
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(Array.Empty<ProviderConfig>());

        var hub = CreateHub();
        var act = () => hub.RequestListClosedIssuesForProvider(new JobId("ghost"), "ip-1", 1, 50, null, since: null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*No active run*");
    }

    [Fact]
    public async Task RequestListClosedIssuesForProvider_ProviderConfigNotFound_ThrowsHubException()
    {
        var run = CreateDecompositionRun();
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(Array.Empty<ProviderConfig>());

        var hub = CreateHub();
        var act = () => hub.RequestListClosedIssuesForProvider(new JobId("job-1"), "missing-provider", 1, 50, null, since: null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*missing-provider*not found*");
    }

    [Fact]
    public async Task RequestListClosedIssuesForProvider_AllowsOwnTracker()
    {
        var run = CreateDecompositionRun(issueProviderConfigId: "ip-1");
        var providerConfig = MakeProviderConfig("ip-1");
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockProvider.Setup(p => p.ListClosedIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<DateTime?>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [], HasMore = false, Page = 1, PageSize = 50 });

        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new[] { providerConfig });
        _mockFacade.Setup(f => f.CreateIssueProvider(providerConfig)).Returns(mockProvider.Object);

        var hub = CreateHub();
        // Passing the run's own IssueProviderConfigId — must succeed without scope check
        var result = await hub.RequestListClosedIssuesForProvider(new JobId("job-1"), "ip-1", 1, 50, null, since: null);

        result.Should().NotBeNull();
        mockProvider.Verify(p => p.ListClosedIssuesAsync(1, 50, null, null, false, It.IsAny<CancellationToken>()), Times.Once);
        _mockFacade.Verify(f => f.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()), Times.Never,
            "own-tracker access must bypass scope check without loading project data");
    }

    [Fact]
    public async Task RequestListClosedIssuesForProvider_RejectsNonDecompositionRun()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1", runType: PipelineRunType.Implementation);
        SetupScopeCheckForListing(run, "ip-allowed", epicTrackerId: "ip-1", EnabledTemplate("ip-allowed"));

        var hub = CreateHub();
        var act = () => hub.RequestListClosedIssuesForProvider(new JobId("job-1"), "ip-allowed", 1, 50, null, since: null);

        await act.Should().ThrowAsync<HubException>()
            .WithMessage("*ip-allowed*not in the scope*");
    }

    /// <summary>
    /// Sets up scope check for listing operations (read-only). Unlike <see cref="SetupScopeCheck"/>,
    /// the mock provider here returns list results instead of issue creation results.
    /// </summary>
    private Mock<IIssueProvider> SetupScopeCheckForListing(
        PipelineRun run, string targetProviderId, string epicTrackerId, params PipelineJobTemplate[] templates)
    {
        var targetConfig = MakeProviderConfig(targetProviderId);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [], HasMore = false, Page = 1, PageSize = 50 });
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<DateTime?>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [], HasMore = false, Page = 1, PageSize = 50 });

        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        _mockFacade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new[] { targetConfig });
        _mockFacade.Setup(f => f.GetProjectByIdAsync("proj-A", It.IsAny<CancellationToken>()))
               .ReturnsAsync(new PipelineProject { Id = "proj-A", Name = "A", EpicIssueProviderId = epicTrackerId });
        _mockFacade.Setup(f => f.LoadTemplatesForProjectAsync("proj-A", It.IsAny<CancellationToken>()))
               .ReturnsAsync(templates);
        _mockFacade.Setup(f => f.CreateIssueProvider(targetConfig))
               .Returns(mockProvider.Object);
        return mockProvider;
    }

    // ── Sub-issue linking ───────────────────────────────────────────────────

    [Fact]
    public async Task RequestCreateIssue_DecompositionRun_LinksSubIssueToEpic()
    {
        var run = CreateDecompositionRun(issueProviderConfigId: "issue-cfg-1");
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        var (_, mockProvider) = SetupIssueProvider("issue-cfg-1");
        var expected = new CreatedIssueResult
        {
            Identifier = "org/repo#101",
            Url = "https://github.com/o/r/issues/101"
        };
        mockProvider.Setup(p => p.CreateIssueAsync(
                "title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        mockProvider.Setup(p => p.AddSubIssueAsync(
                It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
                "https://github.com/o/r/issues/101",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        result.Should().Be(expected);
        mockProvider.Verify(p => p.AddSubIssueAsync(
            It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
            "https://github.com/o/r/issues/101",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestCreateIssue_LinkThrows_StillReturnsCreatedIssue()
    {
        var run = CreateDecompositionRun(issueProviderConfigId: "issue-cfg-1");
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        var (_, mockProvider) = SetupIssueProvider("issue-cfg-1");
        var expected = new CreatedIssueResult
        {
            Identifier = "org/repo#101",
            Url = "https://github.com/o/r/issues/101"
        };
        mockProvider.Setup(p => p.CreateIssueAsync(
                "title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        mockProvider.Setup(p => p.AddSubIssueAsync(
                It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("link refused"));

        var hub = CreateHub();
        var result = await hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        result.Should().Be(expected);
    }

    [Fact]
    public async Task RequestCreateIssue_NonDecompositionRun_IsRefusedAndDoesNotLink()
    {
        var run = CreateRun();
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        var (_, mockProvider) = SetupIssueProvider();

        var hub = CreateHub();
        var act = () => hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        await act.Should().ThrowAsync<HubException>().WithMessage("*only a decomposition run may create issues*");
        mockProvider.Verify(p => p.CreateIssueAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        mockProvider.Verify(p => p.AddSubIssueAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssue_RunNotInMemory_DoesNotLink()
    {
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _mockFacade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemRunRecord { TaskType = WorkItemTaskType.Decomposition, IssueIdentifier = "org/repo#42", IssueProviderConfigId = "issue-cfg-1" });
        _mockFacade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("org/repo#42", "issue-cfg-1"));
        var (_, mockProvider) = SetupIssueProvider("issue-cfg-1");
        mockProvider.Setup(p => p.CreateIssueAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreatedIssueResult
            {
                Identifier = "org/repo#99",
                Url = "https://github.com/o/r/issues/99"
            });

        var hub = CreateHub();
        var result = await hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        result.Url.Should().Be("https://github.com/o/r/issues/99");
        mockProvider.Verify(p => p.AddSubIssueAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_OtherTracker_LinksThroughEpicTrackerProvider()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-epic");
        var templateProvider = SetupScopeCheck(run, "ip-allowed", epicTrackerId: "ip-epic", EnabledTemplate("ip-allowed"));

        var epicConfig = MakeProviderConfig("ip-epic");
        var epicProvider = new Mock<IIssueProvider>();
        epicProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        epicProvider.Setup(p => p.AddSubIssueAsync(
                It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
                "https://example.com/100",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockFacade.Setup(f => f.GetProviderConfigByIdAsync(
                "ip-epic", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(epicConfig);
        _mockFacade.Setup(f => f.CreateIssueProvider(epicConfig)).Returns(epicProvider.Object);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-allowed", "title", "body", []);

        result.Url.Should().Be("https://example.com/100");
        epicProvider.Verify(p => p.AddSubIssueAsync(
            It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
            "https://example.com/100",
            It.IsAny<CancellationToken>()), Times.Once);
        templateProvider.Verify(p => p.AddSubIssueAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_SameTracker_LinksWithSameProvider()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-1");
        var provider = SetupScopeCheck(run, "ip-1", epicTrackerId: "ip-1", EnabledTemplate("ip-1"));
        provider.Setup(p => p.AddSubIssueAsync(
                It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
                "https://example.com/100",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var hub = CreateHub();
        await hub.RequestCreateIssueForProvider(new JobId("job-1"), "ip-1", "title", "body", []);

        provider.Verify(p => p.AddSubIssueAsync(
            It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
            "https://example.com/100",
            It.IsAny<CancellationToken>()), Times.Once);
        _mockFacade.Verify(f => f.GetProviderConfigByIdAsync(
            It.IsAny<string>(), ProviderKind.Issue, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssue_ProviderReturnsFalse_StillReturnsCreatedIssue()
    {
        var run = CreateDecompositionRun(issueProviderConfigId: "issue-cfg-1");
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        var (_, mockProvider) = SetupIssueProvider("issue-cfg-1");
        var expected = new CreatedIssueResult
        {
            Identifier = "org/repo#101",
            Url = "https://github.com/o/r/issues/101"
        };
        mockProvider.Setup(p => p.CreateIssueAsync(
                "title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);
        mockProvider.Setup(p => p.AddSubIssueAsync(
                It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
                "https://github.com/o/r/issues/101",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        result.Should().Be(expected);
        mockProvider.Verify(p => p.AddSubIssueAsync(
            It.Is<IssueIdentifier>(i => i.Value == "org/repo#1"),
            "https://github.com/o/r/issues/101",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RequestCreateIssue_EmptyUrl_DoesNotLink()
    {
        var run = CreateDecompositionRun(issueProviderConfigId: "issue-cfg-1");
        _mockFacade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(run);
        var (_, mockProvider) = SetupIssueProvider("issue-cfg-1");
        var expected = new CreatedIssueResult
        {
            Identifier = "org/repo#101",
            Url = string.Empty
        };
        mockProvider.Setup(p => p.CreateIssueAsync(
                "title", "body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssue("job-1", "title", "body", new[] { "enhancement" });

        result.Should().Be(expected);
        mockProvider.Verify(p => p.AddSubIssueAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_EpicConfigMissing_DoesNotLink()
    {
        var run = CreateDecompositionRun(projectId: "proj-A", issueProviderConfigId: "ip-epic");
        var templateProvider = SetupScopeCheck(run, "ip-allowed", epicTrackerId: "ip-epic", EnabledTemplate("ip-allowed"));
        _mockFacade.Setup(f => f.GetProviderConfigByIdAsync(
                "ip-epic", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var hub = CreateHub();
        var result = await hub.RequestCreateIssueForProvider(
            new JobId("job-1"), "ip-allowed", "title", "body", []);

        result.Url.Should().Be("https://example.com/100");
        templateProvider.Verify(p => p.AddSubIssueAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockFacade.Verify(f => f.GetProviderConfigByIdAsync(
            "ip-epic", ProviderKind.Issue, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static PipelineRun CreateDecompositionRun(
        string runId = "job-1",
        string projectId = "proj-A",
        string issueProviderConfigId = "ip-1",
        PipelineRunType runType = PipelineRunType.Decomposition) => new()
        {
            RunId = runId,
            IssueIdentifier = "org/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = issueProviderConfigId,
            RepoProviderConfigId = "rp-1",
            ProjectId = projectId,
            RunType = runType
        };

    private static ProviderConfig MakeProviderConfig(string id) => new()
    {
        Id = id,
        DisplayName = id,
        ProviderType = "GitHub",
        Kind = ProviderKind.Issue
    };
}
