using CodingAgent.Web.UnitTests.Auth;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Contracts.Auth;
using CodingAgent.Web.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.AgentGateway;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Tests for Consolidation Run History Actions column visibility (issue #2939).
/// The page reads the run history from IUiRunClient (spec 051 2.4b).
/// A run is cancellable when WorkItemId.HasValue &amp;&amp; CompletedAtOffset == null.
/// </summary>
public class ConsolidationActionsColumnTests : BunitContext
{
    private readonly Mock<IUiConsolidationClient> _mockConsolidationClient = new();
    private readonly Mock<IUiRunClient> _mockRunHistoryClient = new();
    private readonly Mock<IUiWorkItemClient> _mockWorkItemClient = new();

    public ConsolidationActionsColumnTests()
    {
        Services.AddTestAccess(); // Spec 049: global admin, so every control renders as before
        _mockConsolidationClient.Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationOverview([], new Dictionary<string, string>()));

        // Default run history: empty
        _mockRunHistoryClient
            .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = Array.Empty<PipelineRunSummary>().ToList(),
                Page = 1,
                PageSize = 200,
                HasMore = false
            });

        // Default queue: empty
        _mockWorkItemClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PendingWorkItemDto>());

        Services.AddSingleton(_mockConsolidationClient.Object);
        Services.AddSingleton(_mockRunHistoryClient.Object);
        Services.AddSingleton(_mockWorkItemClient.Object);
    }

    /// <summary>
    /// Creates a terminal (completed) PipelineRunSummary — not cancellable.
    /// </summary>
    private static PipelineRunSummary MakeTerminalRun(PipelineStep finalStep, string? runId = null) => new()
    {
        RunId = runId ?? Guid.NewGuid().ToString(),
        IssueIdentifier = "BrainConsolidation:t1",
        IssueTitle = "BrainConsolidation",
        RunType = PipelineRunType.Consolidation,
        ConsolidationType = ConsolidationRunType.BrainConsolidation,
        ConsolidationTemplateId = "t1",
        FinalStep = finalStep,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-10),
        CompletedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-1),
        InitiatedBy = ConsolidationConstants.InitiatedBy
    };

    /// <summary>
    /// Creates an active (non-terminal) PipelineRunSummary with a WorkItemId — cancellable.
    /// </summary>
    private static PipelineRunSummary MakeActiveRun(Guid? workItemId, string? runId = null) => new()
    {
        RunId = runId ?? Guid.NewGuid().ToString(),
        IssueIdentifier = "BrainConsolidation:t1",
        IssueTitle = "BrainConsolidation",
        RunType = PipelineRunType.Consolidation,
        ConsolidationType = ConsolidationRunType.BrainConsolidation,
        ConsolidationTemplateId = "t1",
        FinalStep = PipelineStep.Created,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-2),
        CompletedAtOffset = null,  // null = active/in-flight
        WorkItemId = workItemId,
        InitiatedBy = ConsolidationConstants.InitiatedBy
    };

    private void SetupRunHistory(IReadOnlyList<PipelineRunSummary> runs)
    {
        _mockRunHistoryClient
            .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = runs.ToList(),
                Page = 1,
                PageSize = 200,
                HasMore = false
            });
    }

    private static PendingWorkItemDto MakeQueuedItem(
        Guid id,
        ConsolidationRunType type = ConsolidationRunType.BrainConsolidation,
        string? templateId = "t1",
        string? templateName = "Test Template") => new()
    {
        Id = id,
        // The key of a brain review names the brain (ConsolidationService.ScopeKey).
        IssueIdentifier = type == ConsolidationRunType.BrainConsolidation ? $"{type}:brain-1" : $"{type}:{templateId ?? "global"}",
        IssueProviderConfigId = "prov-1",
        TaskType = WorkItemTaskType.Consolidation,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        AgentSelector = "",
        RetryCount = 0,
        TimeoutSeconds = 3600,
        ConsolidationType = type,
        ConsolidationTemplateId = templateId,
        ConsolidationTemplateName = templateName,
    };

    private void SetupQueued(params PendingWorkItemDto[] items)
    {
        _mockWorkItemClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);
    }

    private void SetupTemplates()
    {
        _mockConsolidationClient
            .Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationOverview(
                [new UiConsolidationTemplate("t1", "Test Template", SupportsBrainConsolidation: true, SupportsRefactoringDetection: false, BrainReadOnly: false)],
                new Dictionary<string, string> { ["t1"] = "brain-1" }));
    }

    [Fact]
    public void Consolidation_HidesActionsColumn_WhenNoRunIsCancellable()
    {
        SetupRunHistory(new List<PipelineRunSummary>
        {
            MakeTerminalRun(PipelineStep.Completed),
            MakeTerminalRun(PipelineStep.Failed),
            MakeTerminalRun(PipelineStep.Cancelled),
        });

        var cut = Render<Consolidation>();

        var headers = cut.FindAll(".monitoring-table thead th")
            .Select(e => e.TextContent.Trim())
            .ToList();
        headers.Should().NotContain("Actions",
            "the Actions column must be hidden when no run is in a cancellable state");
    }

    [Fact]
    public void Consolidation_ShowsActionsColumn_WhenSomeRunIsActiveWithWorkItemId()
    {
        // A run is cancellable when CompletedAtOffset == null AND WorkItemId.HasValue
        SetupRunHistory(new List<PipelineRunSummary>
        {
            MakeTerminalRun(PipelineStep.Completed),
            MakeActiveRun(workItemId: Guid.NewGuid()),
        });

        var cut = Render<Consolidation>();

        var headers = cut.FindAll(".monitoring-table thead th")
            .Select(e => e.TextContent.Trim())
            .ToList();
        headers.Should().Contain("Actions",
            "the Actions column must be visible when at least one active run has a WorkItemId");
    }

    [Fact]
    public void Consolidation_HidesActionsColumn_WhenActiveRunHasNoWorkItemId()
    {
        // Active but no WorkItemId — not cancellable
        SetupRunHistory(new List<PipelineRunSummary>
        {
            MakeActiveRun(workItemId: null),
        });

        var cut = Render<Consolidation>();

        var headers = cut.FindAll(".monitoring-table thead th")
            .Select(e => e.TextContent.Trim())
            .ToList();
        headers.Should().NotContain("Actions",
            "the Actions column must be hidden when active runs have no WorkItemId");
    }

    [Fact]
    public void Consolidation_ShowsCancelButton_OnlyForActiveRunsWithWorkItemId()
    {
        SetupRunHistory(new List<PipelineRunSummary>
        {
            MakeTerminalRun(PipelineStep.Completed),
            MakeActiveRun(workItemId: Guid.NewGuid()),
        });

        var cut = Render<Consolidation>();

        var cancelButtons = cut.FindAll(".btn-cancel-run");
        cancelButtons.Should().HaveCount(1, "only the active run with a WorkItemId must have a Cancel button");
    }

    // ── Queued consolidation runs come from the work-item queue (issue #4435) ─────

    [Fact]
    public void QueuedItem_IsRenderedAsQueued_WithCancelButton()
    {
        SetupQueued(MakeQueuedItem(Guid.NewGuid()));

        var cut = Render<Consolidation>();

        var rows = cut.FindAll(".monitoring-table tbody tr");
        rows.Should().ContainSingle();
        rows[0].TextContent.Should().Contain("Queued");
        rows[0].QuerySelector(".consolidation-status-queued").Should().NotBeNull();
        cut.FindAll(".btn-cancel-run").Should().ContainSingle();
        _mockWorkItemClient.Verify(
            c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), WorkItemTaskType.Consolidation, It.IsAny<CancellationToken>()),
            Times.Once,
            "the page must load only consolidation items from the queue");
    }

    [Fact]
    public void QueuedItem_AlsoInRunHistory_IsRenderedOnce()
    {
        var queuedId = Guid.NewGuid();
        SetupQueued(MakeQueuedItem(queuedId));
        SetupRunHistory(new List<PipelineRunSummary> { MakeActiveRun(workItemId: queuedId) });

        var cut = Render<Consolidation>();

        var rows = cut.FindAll(".monitoring-table tbody tr");
        rows.Should().ContainSingle("a run whose WorkItemId is already shown as queued must not be rendered again");
        rows[0].TextContent.Should().Contain("Queued");
        rows[0].TextContent.Should().NotContain("Running");
    }

    [Fact]
    public void CancelOnQueuedRow_CancelsTheWorkItem()
    {
        var queuedId = Guid.NewGuid();
        SetupQueued(MakeQueuedItem(queuedId));
        _mockWorkItemClient
            .Setup(c => c.CancelAsync(queuedId, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<Consolidation>();

        cut.Find(".btn-cancel-run").Click();

        _mockWorkItemClient.Verify(c => c.CancelAsync(queuedId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RunHistoryHeader_CountsQueuedRowsPlusNonHiddenRunRows()
    {
        var queuedId = Guid.NewGuid();
        SetupQueued(MakeQueuedItem(queuedId));
        SetupRunHistory(new List<PipelineRunSummary>
        {
            MakeTerminalRun(PipelineStep.Completed),
            MakeActiveRun(workItemId: queuedId)
        });

        var cut = Render<Consolidation>();

        var header = cut.FindAll(".cockpit-card-header h2").Single(h => h.TextContent.Contains("Run History"));
        header.TextContent.Should().Contain("(2)",
            "the count is the queued row plus the run row; the duplicate run row is hidden");
        cut.FindAll(".monitoring-table tbody tr").Should().HaveCount(2);
    }

    [Fact]
    public void QueuedItem_DisablesTheMatchingTriggerButton()
    {
        SetupTemplates();
        SetupQueued(MakeQueuedItem(Guid.NewGuid()));

        var cut = Render<Consolidation>();

        var brainButton = cut.FindAll(".consolidation-card .btn-trigger")
            .Single(b => b.TextContent.Contains("Brain Consolidation"));
        brainButton.HasAttribute("disabled").Should().BeTrue("a queued run of the same type and scope keeps the trigger disabled");
    }

    [Fact]
    public void QueuedItem_IsShownAsTheTemplatesLastRun()
    {
        SetupTemplates();
        SetupQueued(MakeQueuedItem(Guid.NewGuid()));

        var cut = Render<Consolidation>();

        var brainRow = cut.FindAll(".consolidation-card-row")
            .Single(r => r.TextContent.Contains("Brain Consolidation:"));
        brainRow.TextContent.Should().Contain("Queued");
        brainRow.TextContent.Should().NotContain("Never run");
    }

    [Fact]
    public void QueuedItem_WithReadOnlyAccess_HasNoCancelButton()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        SetupQueued(MakeQueuedItem(Guid.NewGuid()));

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-cancel-run").Should().BeEmpty("only a global operator may cancel a queued run");
        var headers = cut.FindAll(".monitoring-table thead th").Select(e => e.TextContent.Trim());
        headers.Should().NotContain("Actions");
    }
}
