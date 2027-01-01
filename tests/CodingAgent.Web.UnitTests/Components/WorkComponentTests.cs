using CodingAgent.Web.Auth;
using CodingAgent.Web.UnitTests.Auth;
using System.Reflection;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for <see cref="Work"/> covering the Priority column
/// added by issue #2360: rendering, @onchange callback wiring, out-of-range guard,
/// error display, and revert-via-refresh on failure.
/// </summary>
public class WorkComponentTests : BunitContext
{
    private readonly Mock<IPipelineApiWorkItemClient> _mockWorkItems = new();
    private readonly Mock<CodingAgent.Web.Ui.IUiWorkItemClient> _mockLists = new();
    private readonly Mock<CodingAgent.Web.Ui.IUiBrowseClient> _mockBrowse = new();

    // Static label arrays reused across multiple tests. Using static readonly avoids allocating a
    // new array per test invocation (CA1861).
    private static readonly string[] s_inProgressLabels = ["agent:state:in-progress"];
    private static readonly string[] s_doneLabels = ["agent:state:done"];

    /// <summary>
    /// Builds a minimal <see cref="PendingWorkItemDto"/> suitable for queue-table rendering tests.
    /// </summary>
    private static PendingWorkItemDto MakePendingItem(Guid id, int priorityWeight = 0) => new()
    {
        Id = id,
        IssueIdentifier = "42",
        IssueProviderConfigId = "github",
        TaskType = WorkItemTaskType.Implementation,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        AgentSelector = "kiro",
        RetryCount = 0,
        TimeoutSeconds = 3600,
        PriorityWeight = priorityWeight,
    };

    public WorkComponentTests()
    {
        Services.AddTestAccess(); // Spec 049: global admin, so every control renders as before
        Services.AddNoCredentials();
        // Spec 051 2.2a: the lists come from /api/ui (IUiWorkItemClient); cancel and priority still use the API key client.
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // Spec 051 2.3b: the API computes the backlog; an empty one keeps the setup minimal.
        _mockBrowse
            .Setup(b => b.GetBacklogAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BacklogResult([], IsTruncated: false));

        Services.AddSingleton<IPipelineApiWorkItemClient>(_mockWorkItems.Object);
        Services.AddSingleton(_mockLists.Object);
        Services.AddSingleton(_mockBrowse.Object);
        // BlockedIssuesService is sealed — let DI construct the real instance over the browse client.
        Services.AddSingleton<BlockedIssuesService>();
        Services.AddSingleton(new CockpitState());
        // IJSRuntime is required by RefreshBar (injected via @inject IJSRuntime JS).
        Services.AddSingleton(Mock.Of<IJSRuntime>());
        // NavigationManager is provided automatically by bunit.
    }

    // ── Test 1: Priority column header ────────────────────────────────────────

    [Fact]
    public void QueueCounts_WhenTheListIsFull_ShowPlus()
    {
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 100).Select(_ => MakePendingItem(Guid.NewGuid())).ToList());

        var cut = Render<Work>();

        var queuedTileValue = cut.FindAll(".cockpit-stat")
            .First(s => s.QuerySelector(".cockpit-stat-l")?.TextContent.Trim() == "Queued")
            .QuerySelector(".cockpit-stat-v")!.TextContent.Trim();
        queuedTileValue.Should().Be("100+");

        var queueCardHeader = cut.FindAll(".cockpit-card-header")
            .First(h => h.QuerySelector("h2")?.TextContent == "Queue")
            .TextContent;
        queueCardHeader.Should().Contain("100+");
    }

    [Fact]
    public void WorkQueueTable_HasPriorityColumnHeader()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId)]);

        var cut = Render<Work>();

        // The queue table <thead> must contain a "Priority" column header.
        var headers = cut.FindAll(".monitoring-table thead th");
        headers.Should().Contain(h => h.TextContent == "Priority",
            "the Priority column header must be present in the queue table");
    }

    // ── Spec 056 req 4.3: why queued work waits ───────────────────────────────

    [Fact]
    public void WorkQueueTable_ShowsWhyEachItemWaits_AndCountsPerReason_Spec056()
    {
        const string paused = "Kiro paused — quota used up, since 2026-11-02 05:00 UTC";
        var heldAt = new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero);
        var a = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.CredentialPaused, HoldText = paused, HeldAt = heldAt };
        var b = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.CredentialPaused, HoldText = paused, HeldAt = heldAt };
        var c = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.NoRoute, HoldText = "No agent route for task type Triage." };
        var free = MakePendingItem(Guid.NewGuid());
        _mockLists
            .Setup(l => l.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([a, b, c, free]);

        var cut = Render<Work>();

        cut.FindAll(".monitoring-table thead th").Should().Contain(h => h.TextContent == "Waiting");
        var waiting = cut.Find($"[data-testid='waiting-{a.Id}']");
        waiting.TextContent.Should().Be(paused);
        waiting.GetAttribute("title").Should().StartWith("Waiting since ");
        cut.Find($"[data-testid='waiting-{free.Id}']").TextContent.Should().Be("—");
        var counts = cut.Find("[data-testid='work-waiting-counts']").TextContent;
        counts.Should().Contain("Credential paused").And.Contain("2").And.Contain("No route");
        cut.Markup.Should().NotContain("refused", "texts say waiting, never refused");
    }

    /// <summary>A consolidation run has no issue: its identifier is an internal key, so the queue shows its title.</summary>
    [Fact]
    public void WorkQueueTable_ConsolidationItem_ShowsItsTitle_NotItsInternalKey()
    {
        var consolidation = MakePendingItem(Guid.NewGuid()) with
        {
            TaskType = WorkItemTaskType.Consolidation,
            IssueIdentifier = "RefactoringDetection:t1",
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            ConsolidationTemplateId = "t1",
            ConsolidationTemplateName = "My repository"
        };
        var implementation = MakePendingItem(Guid.NewGuid()) with { IssueTitle = "Add a retry" };
        _mockLists
            .Setup(l => l.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([consolidation, implementation]);

        var cut = Render<Work>();

        var issueCells = cut.FindAll(".work-queue-table tbody tr td:first-child");
        issueCells.Should().HaveCount(2);
        issueCells[0].TextContent.Trim().Should().Be("Refactoring scan · My repository");
        issueCells[1].TextContent.Should().Contain("#42").And.Contain("Add a retry");
    }

    [Fact]
    public void WorkQueueTable_UsesTheShortTypeNames()
    {
        WorkItemTaskType[] types =
        [
            WorkItemTaskType.Decomposition,
            WorkItemTaskType.Review,
            WorkItemTaskType.Consolidation,
            WorkItemTaskType.Triage,
            WorkItemTaskType.Implementation
        ];
        _mockLists
            .Setup(l => l.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(types.Select(t => MakePendingItem(Guid.NewGuid()) with { TaskType = t }).ToList());

        var cut = Render<Work>();

        var chips = cut.FindAll(".work-queue-table tbody tr td:nth-child(2) .cockpit-chip");
        chips.Select(c => c.TextContent).Should().Equal("Decomp", "Review", "Consol", "Triage", "Impl");
        chips.Select(c => c.GetAttribute("title")).Should()
            .Equal("Decomposition", "Review", "Consolidation", "Triage", "Implementation");
        // The "Queued" tile above the table names the types the same way.
        cut.FindAll(".cockpit-stat .cockpit-chip").Select(c => c.TextContent.Trim()).Should()
            .Equal("Decomp 1", "Review 1", "Consol 1", "Triage 1", "Impl 1");
    }

    [Fact]
    public void WorkQueueTable_ReworkItem_IsNamedRework()
    {
        _mockLists
            .Setup(l => l.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { TaskType = WorkItemTaskType.Rework }]);

        var cut = Render<Work>();

        var chip = cut.FindAll(".work-queue-table tbody tr td:nth-child(2) .cockpit-chip").Should().ContainSingle().Subject;
        chip.TextContent.Should().Be("Rework");
        chip.GetAttribute("title").Should().Be("Rework");
        cut.FindAll(".cockpit-stat .cockpit-chip").Select(c => c.TextContent.Trim()).Should().Equal("Rework 1");
    }

    /// <summary>The cell cuts the waiting text after two lines, so its tooltip carries the whole text.</summary>
    [Fact]
    public void WorkQueueTable_WaitingText_HasTheFullTextAsTooltip()
    {
        const string longText = "Claude subscription paused — quota used up, since 2026-11-02 05:00 UTC, "
            + "resets 2026-11-02 10:00 UTC; an operator can resume it on the Work page";
        var heldAt = new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero);
        var held = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.CredentialPaused, HoldText = longText, HeldAt = heldAt };
        var derived = MakePendingItem(Guid.NewGuid()) with { HoldText = HoldTexts.AgentsBusy };
        var free = MakePendingItem(Guid.NewGuid());
        _mockLists
            .Setup(l => l.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([held, derived, free]);

        var cut = Render<Work>();

        var cell = cut.Find($"[data-testid='waiting-{held.Id}']");
        cell.GetAttribute("title").Should().Be($"Waiting since {heldAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}: {longText}");
        cell.QuerySelector("span.work-waiting-text")!.TextContent.Should().Be(longText);
        // A derived text has no start time and is its own tooltip; an item that waits for nothing has none.
        cut.Find($"[data-testid='waiting-{derived.Id}']").GetAttribute("title").Should().Be(HoldTexts.AgentsBusy);
        cut.Find($"[data-testid='waiting-{free.Id}']").HasAttribute("title").Should().BeFalse();
    }

    /// <summary>Only some items that wait for a free agent carry a stored hold, so a count of them would be too low.</summary>
    [Fact]
    public void WorkQueueTable_CountsOnlyWaitsAnOperatorEnds()
    {
        var paused = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.CredentialPaused, HoldText = "Kiro paused" };
        var template = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.ConcurrencyLimit, HoldText = HoldTexts.AgentsBusy };
        var global = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.GlobalConcurrencyLimit, HoldText = HoldTexts.AgentsBusy };
        var pvc = MakePendingItem(Guid.NewGuid()) with { HoldReason = HoldReasons.PvcUnavailable, HoldText = HoldTexts.PvcUnavailable };
        var derived = MakePendingItem(Guid.NewGuid()) with { HoldText = HoldTexts.AgentsBusy };
        _mockLists
            .Setup(l => l.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([paused, template, global, pvc, derived]);

        var cut = Render<Work>();

        cut.FindAll("[data-testid='work-waiting-counts'] .cockpit-chip").Should().ContainSingle()
            .Which.TextContent.Trim().Should().Be("Credential paused 1");
        cut.Find($"[data-testid='waiting-{template.Id}']").TextContent.Should().Be("All agents busy");
        cut.Find($"[data-testid='waiting-{derived.Id}']").TextContent.Should().Be("All agents busy");
    }

    // ── Test 2: Priority weight rendered in input ─────────────────────────────

    [Fact]
    public void WorkQueueTable_RendersPriorityWeight_ForPendingRow()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId, priorityWeight: 450)]);

        var cut = Render<Work>();

        // TODO: This asserts only on the static HTML attribute at initial render time. Blazor's one-way
        // value= binding sets the attribute at render but does not guarantee it updates after a
        // subsequent RefreshQuietAsync call. Add a follow-up test that triggers a successful priority
        // update and then asserts the input attribute reflects the new server-returned value, covering
        // AC "on successful update the displayed value reflects the new weight". (#2360 warning)
        var input = cut.Find("input[type=number]");
        input.GetAttribute("value").Should().Be("450", "the input must reflect PriorityWeight from the DTO");
        input.GetAttribute("min").Should().Be("0");
        input.GetAttribute("max").Should().Be("1000");
    }

    // ── Test 3: @onchange fires SetPriorityAsync ──────────────────────────────

    [Fact]
    public async Task WorkQueueTable_Onchange_CallsSetPriorityAsync()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId)]);
        _mockLists
            .Setup(c => c.SetPriorityAsync(itemId, 750, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<Work>();

        await cut.InvokeAsync(async () =>
        {
            var input = cut.Find("input[type=number]");
            await input.ChangeAsync(new ChangeEventArgs { Value = "750" });
        });

        _mockLists.Verify(c => c.SetPriorityAsync(itemId, 750, It.IsAny<CancellationToken>()), Times.Once);
        // TODO: This only verifies the API was called — it does not assert that the displayed value
        // (input attribute or _pending state) was subsequently updated after RefreshQuietAsync ran.
        // AC states "on successful update the displayed value reflects the new weight without a full
        // page reload." Add an assertion on the re-rendered input value to catch a regression where
        // RefreshQuietAsync is accidentally removed from the success path. (#2360 warning)
    }

    // ── Test 4: Out-of-range value is silently ignored ────────────────────────

    // TODO: This test only covers the upper boundary (1001). The @onchange guard also rejects negative
    // values (w >= 0 check). Add tests for -1 (negative boundary) and non-numeric input (e.g. "abc",
    // which takes the int.TryParse failure branch). Also add positive-boundary tests asserting that the
    // values 0 and 1000 ARE forwarded to the API — without them, a regression shifting the limit to
    // > 999 would go undetected. (#2360 warning)
    [Fact]
    public async Task WorkQueueTable_OnSetPriority_OutOfRange_DoesNotCallSetPriorityAsync()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId)]);

        var cut = Render<Work>();

        await cut.InvokeAsync(async () =>
        {
            var input = cut.Find("input[type=number]");
            await input.ChangeAsync(new ChangeEventArgs { Value = "1001" });
        });

        _mockLists.Verify(
            c => c.SetPriorityAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a value outside 0–1000 must not be forwarded to the API");
    }

    // ── Test 5: Failed update shows error message ─────────────────────────────

    [Fact]
    public async Task WorkQueueTable_OnSetPriorityFailure_ShowsErrorMessage()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId)]);
        _mockLists
            .Setup(c => c.SetPriorityAsync(itemId, 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("400 Bad Request"));

        var cut = Render<Work>();

        await cut.InvokeAsync(async () =>
        {
            var input = cut.Find("input[type=number]");
            await input.ChangeAsync(new ChangeEventArgs { Value = "100" });
        });

        cut.Markup.Should().Contain("Priority update failed",
            "a failed priority update must surface an error message in the UI");
    }

    // ── Test 6: Failed update triggers a refresh (revert mechanism) ───────────

    [Fact]
    public async Task WorkQueueTable_OnSetPriorityFailure_TriggersRefresh()
    {
        var itemId = Guid.NewGuid();
        var pendingCallCount = 0;
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                pendingCallCount++;
                return [MakePendingItem(itemId)];
            });
        _mockLists
            .Setup(c => c.SetPriorityAsync(itemId, 200, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("409 Conflict"));

        var cut = Render<Work>();

        // OnInitializedAsync makes the first call; reset counter so we only count post-init calls.
        // TODO: callsAfterInit is captured after Render<Work>() returns, but OnInitializedAsync and
        // OnAfterRenderAsync are async — additional calls from LoadBacklogAsync → RefreshQuietAsync
        // may fire between the capture and the change event, making the baseline unreliable. A stronger
        // approach is to verify the mock was called at least once *after* the change event using
        // Moq's Verify with a sequence/counter snapshot rather than a shared mutable counter.
        // The current assertion (> callsAfterInit) can pass incidentally if auto-refresh fires. (#2360 warning)
        var callsAfterInit = pendingCallCount;

        await cut.InvokeAsync(async () =>
        {
            var input = cut.Find("input[type=number]");
            await input.ChangeAsync(new ChangeEventArgs { Value = "200" });
        });

        pendingCallCount.Should().BeGreaterThan(callsAfterInit,
            "a failed priority update must call GetPendingAsync again to revert the DOM input");
    }

    // ── Test 7: Successful update clears a stale error ────────────────────────

    [Fact]
    public async Task WorkQueueTable_OnSetPrioritySuccess_ClearsPriorityError()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId)]);
        _mockLists
            .Setup(c => c.SetPriorityAsync(itemId, 300, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<Work>();

        // Seed a stale error via reflection so the error div is visible before the successful update.
        // TODO: Using reflection to access _priorityError couples this test to the private field name.
        // If the field is renamed, field!.SetValue throws NullReferenceException rather than a clear
        // assertion failure. A more resilient approach is to trigger an actual API failure first (via
        // a prior ChangeAsync with a mocked exception), then trigger the success — this exercises the
        // real fail→succeed sequence and avoids reflection entirely. (#2360 warning)
        var field = cut.Instance.GetType()
            .GetField("_priorityError", BindingFlags.NonPublic | BindingFlags.Instance);
        field!.SetValue(cut.Instance, "stale error");
        // Force a re-render so the seeded error div appears in the markup.
        cut.Render();

        cut.Markup.Should().Contain("stale error", "pre-condition: error div must be visible before the test acts");

        await cut.InvokeAsync(async () =>
        {
            var input = cut.Find("input[type=number]");
            await input.ChangeAsync(new ChangeEventArgs { Value = "300" });
        });

        cut.Markup.Should().NotContain("stale error",
            "a successful priority update must clear any previously displayed error");
    }

    // ── Helper: active work item ──────────────────────────────────────────────

    private static ActiveWorkItemDto MakeActiveItem(Guid id, string issueIdentifier = "42", string? issueTitle = null, string? initiatedBy = null, string? issueUrl = null) => new()
    {
        Id = id,
        IssueIdentifier = issueIdentifier,
        Status = WorkItemStatus.Running,
        DispatchedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        AgentSelector = "kiro",
        TimeoutSeconds = 3600,
        IssueTitle = issueTitle,
        IssueUrl = issueUrl,
        InitiatedBy = initiatedBy,
        IssueProviderConfigId = "github",
        TaskType = WorkItemTaskType.Implementation
    };

    // ── In-flight title display (issue #2335) ─────────────────────────────────

    [Fact]
    public void InFlightTable_DisplaysIssueTitleAlongsideNumber_WhenTitleIsPresent()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2231", "Add Grafana traces panel")]);

        var cut = Render<Work>();

        // Both the issue number and the title must appear in the in-flight table row.
        var markup = cut.Markup;
        markup.Should().Contain("#2231",
            "the issue number must be rendered in the in-flight row");
        markup.Should().Contain("Add Grafana traces panel",
            "the issue title must be rendered alongside the number in the in-flight row");
    }

    [Fact]
    public void InFlightTable_DoesNotShowTitleSpan_WhenTitleIsNull()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2231", issueTitle: null)]);

        var cut = Render<Work>();

        // The number must appear; no extra title span content should cause a rendering error.
        cut.Markup.Should().Contain("#2231",
            "the issue number must still be rendered when IssueTitle is null");
        // Confirm the row renders without throwing.
        cut.FindAll(".monitoring-table tbody tr").Should().HaveCount(1,
            "exactly one in-flight row must render");
        // TODO: [WARNING] This test does not assert that the title span is absent when IssueTitle is null.
        // If the @if (!string.IsNullOrEmpty(a.IssueTitle)) guard were removed, this test would still pass.
        // Add: cut.Markup.Should().NotContain("text-muted", ...) or a more targeted assertion that verifies
        // no title <span> is emitted, to lock in the conditional rendering behaviour.
    }

    // ── In-flight click navigation (issue #2335) ──────────────────────────────

    [Fact]
    public void InFlightRow_RowHasClickableClass()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2231", "Some issue")]);

        var cut = Render<Work>();

        // TODO [WARNING]: This test only verifies that the CSS class monitoring-row-clickable is present
        // on the row. It does not assert that the row has a bound @onclick handler. A class can be present
        // without any click event, so this test does not verify the navigation behaviour it implies.
        // The adjacent InFlightRow_Click_NavigatesToRunDetailPage test provides meaningful coverage, but
        // this test should be strengthened or removed to avoid redundancy.
        // TODO [WARNING]: The selector ".monitoring-table tbody tr.monitoring-row-clickable" may match rows
        // from tables other than the in-flight table if the Work component renders multiple tables with
        // matching structure. Scope the search to the in-flight section specifically (e.g. by finding the
        // in-flight table by its heading or a stable data-testid attribute) to avoid count-sensitivity to
        // unrelated table content.
        var rows = cut.FindAll(".monitoring-table tbody tr.monitoring-row-clickable");
        rows.Should().HaveCount(1,
            "in-flight rows must carry the monitoring-row-clickable CSS class for cursor and clickability");
    }

    [Fact]
    public void InFlightRow_Click_NavigatesToRunDetailPage()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2231", "Some issue")]);

        var navMan = Services.GetRequiredService<NavigationManager>();
        var cut = Render<Work>();

        var row = cut.Find(".monitoring-table tbody tr.monitoring-row-clickable");
        row.Click();

        // WorkItem.Id == run id; NavigateTo produces a full URI based on the base URI.
        navMan.Uri.Should().EndWith($"runs/{id}",
            "clicking an in-flight row must navigate to the run detail page at runs/{id}");
    }

    [Fact]
    public void InFlightRow_CancelButton_DoesNotNavigate()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2231", "Some issue")]);
        _mockLists
            .Setup(c => c.CancelAsync(id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var navMan = Services.GetRequiredService<NavigationManager>();
        var initialUri = navMan.Uri;
        var cut = Render<Work>();

        var cancelBtn = cut.Find(".btn-cancel-small");
        cancelBtn.Click();

        // Clicking Cancel must NOT trigger navigation — stopPropagation prevents the row click.
        navMan.Uri.Should().Be(initialUri,
            "clicking the Cancel button must not propagate to the row @onclick and must not navigate");
    }

    // ── In-flight cancel confirmation (issue #2937) ───────────────────────────

    /// <summary>
    /// Clicking "Cancel" on an in-flight run must show a confirmation prompt (not immediately cancel).
    /// The confirm/Yes and dismiss/No buttons must appear; CancelAsync must NOT be called yet.
    /// </summary>
    // TODO: [WARNING] This test does not assert that the original cancel-btn-{id} is hidden once
    // the confirmation is shown. A regression that renders both simultaneously would pass this test.
    // Consider adding: Assert.Empty(cut.FindAll($"[data-testid='cancel-btn-{id}']")) after the
    // confirmation buttons are asserted.
    [Fact]
    public void InFlightCancel_ClickCancel_ShowsConfirmation_AndDoesNotCallPostStatus()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);

        var cut = Render<Work>();

        // Click the initial "Cancel" button
        cut.Find($"[data-testid='cancel-btn-{id}']").Click();

        // Confirm and dismiss buttons must appear
        Assert.NotEmpty(cut.FindAll($"[data-testid='confirm-cancel-btn-{id}']"));
        Assert.NotEmpty(cut.FindAll($"[data-testid='dismiss-cancel-btn-{id}']"));

        // CancelAsync must NOT have been called yet
        _mockLists.Verify(
            c => c.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "CancelAsync must not be called when only the Cancel button is clicked");
    }

    /// <summary>
    /// Clicking "Yes" after the confirmation prompt must call CancelAsync once with the correct id.
    /// </summary>
    [Fact]
    public async Task InFlightCancel_ClickConfirm_CallsPostStatusOnce()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);
        _mockLists
            .Setup(c => c.CancelAsync(id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<Work>();

        // Open the confirmation
        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-btn-{id}']").Click());

        // Click Yes (confirm)
        await cut.InvokeAsync(() => cut.Find($"[data-testid='confirm-cancel-btn-{id}']").Click());

        _mockLists.Verify(
            c => c.CancelAsync(id, It.IsAny<CancellationToken>()),
            Times.Once,
            "CancelAsync must be called exactly once with Cancelled after confirming");
    }

    /// <summary>
    /// Clicking "No" (dismiss) after the confirmation prompt must hide the confirmation and NOT call CancelAsync.
    /// </summary>
    [Fact]
    public void InFlightCancel_ClickDismiss_HidesConfirmation_AndDoesNotCallPostStatus()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);

        var cut = Render<Work>();

        // Open the confirmation
        cut.Find($"[data-testid='cancel-btn-{id}']").Click();

        // Dismiss
        cut.Find($"[data-testid='dismiss-cancel-btn-{id}']").Click();

        // Confirm and dismiss buttons must be gone; the initial Cancel button must be back
        Assert.Empty(cut.FindAll($"[data-testid='confirm-cancel-btn-{id}']"));
        Assert.Empty(cut.FindAll($"[data-testid='dismiss-cancel-btn-{id}']"));
        Assert.NotEmpty(cut.FindAll($"[data-testid='cancel-btn-{id}']"));

        // CancelAsync must not have been called
        _mockLists.Verify(
            c => c.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "CancelAsync must not be called when the dismiss button is clicked");
    }

    // ── Cancel/remove action errors (issue #4668) ─────────────────────────────

    [Fact]
    public async Task InFlightCancel_Fails_ShowsTheErrorAndKeepsThePage()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);
        _mockLists
            .Setup(c => c.CancelAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("409 Conflict"));

        var cut = Render<Work>();

        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-btn-{id}']").Click());
        await cut.InvokeAsync(() => cut.Find($"[data-testid='confirm-cancel-btn-{id}']").Click());

        Assert.Contains("Cancel failed: 409 Conflict", cut.Find("[data-testid='work-action-error']").TextContent);
        Assert.NotEmpty(cut.FindAll(".cockpit-stat-strip"));
        Assert.NotEmpty(cut.FindAll($"[data-testid='cancel-btn-{id}']"));
    }

    [Fact]
    public async Task QueueRemove_Fails_ShowsTheErrorAndKeepsTheQueue()
    {
        var itemId = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(itemId)]);
        _mockLists
            .Setup(c => c.CancelAsync(itemId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("409 Conflict"));

        var cut = Render<Work>();

        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Trim() == "Remove").Click());

        Assert.Contains("Cancel failed: 409 Conflict", cut.Find("[data-testid='work-action-error']").TextContent);
        Assert.NotEmpty(cut.FindAll("input[type=number]"));
    }

    [Fact]
    public async Task Cancel_AfterAFailure_ClearsTheError()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);
        _mockLists
            .SetupSequence(c => c.CancelAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("409 Conflict"))
            .Returns(Task.CompletedTask);

        var cut = Render<Work>();

        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-btn-{id}']").Click());
        await cut.InvokeAsync(() => cut.Find($"[data-testid='confirm-cancel-btn-{id}']").Click());
        Assert.Single(cut.FindAll("[data-testid='work-action-error']"));

        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-btn-{id}']").Click());
        await cut.InvokeAsync(() => cut.Find($"[data-testid='confirm-cancel-btn-{id}']").Click());
        Assert.Empty(cut.FindAll("[data-testid='work-action-error']"));
    }

    [Fact]
    public async Task InFlightCancel_AccessDenied_ShowsThePermissionMessageAndKeepsThePage()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);
        _mockLists
            .Setup(c => c.CancelAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AccessDeniedException("cancel"));

        var cut = Render<Work>();

        await cut.InvokeAsync(() => cut.Find($"[data-testid='cancel-btn-{id}']").Click());
        await cut.InvokeAsync(() => cut.Find($"[data-testid='confirm-cancel-btn-{id}']").Click());

        Assert.Equal(AccessDeniedException.UserMessage, cut.Find("[data-testid='work-action-error']").TextContent);
        Assert.NotEmpty(cut.FindAll(".cockpit-stat-strip"));
    }

    // ── In-flight Initiated by column (issue #2540) ───────────────────────────

    [Fact]
    public void InFlightTable_HasInitiatedByColumnHeader()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, initiatedBy: "loop:issue")]);

        var cut = Render<Work>();

        var headers = cut.FindAll(".monitoring-table thead th");
        headers.Should().Contain(h => h.TextContent.Trim() == "Initiated by",
            "the In-flight table must have an 'Initiated by' column header");
    }

    [Fact]
    public void InFlightTable_RendersInitiatedByChip_WhenInitiatedByIsSet()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, initiatedBy: "loop:issue")]);

        var cut = Render<Work>();

        // The chip must appear inside the in-flight table row.
        var chips = cut.FindAll(".monitoring-table tbody .cockpit-chip");
        chips.Should().Contain(c => c.TextContent.Trim() == "loop:issue",
            "a cockpit-chip with 'loop:issue' must be rendered for the Initiated by cell");
    }

    [Fact]
    public void InFlightTable_RendersDash_WhenInitiatedByIsNull()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, initiatedBy: null)]);

        var cut = Render<Work>();

        // TODO: [WARNING] The assertion below checks cut.Markup (the entire page) for "—", which would
        // also match a dash rendered in any other cell (e.g. the Dispatched column). The assertion is
        // correct for the current fixture because MakeActiveItem sets DispatchedAt to non-null, but it is
        // weaker than necessary. Scope the assertion to the specific Initiated-by <td> (e.g. by finding
        // the row by id and inspecting the column at the known index, or by giving the cell a data-testid)
        // so that a future change to MakeActiveItem or the table layout cannot silently mask a regression.

        // Row must render without a chip for the Initiated by cell; a '—' must appear instead.
        cut.Markup.Should().Contain("—",
            "a dash must be rendered in the Initiated by cell when InitiatedBy is null");
        // No chip rendered for an absent InitiatedBy value.
        var chips = cut.FindAll(".monitoring-table .cockpit-chip");
        chips.Should().NotContain(c => c.TextContent.Trim() == "loop:issue",
            "no loop:issue chip should be present when InitiatedBy is null");
    }

    // ── In-flight issue URL link (issue #2947) ────────────────────────────────

    /// <summary>
    /// When an in-flight row has IssueUrl set, the issue number must be rendered as an anchor tag
    /// linking to the provider URL. Clicking the link must not trigger row navigation.
    /// </summary>
    [Fact]
    public void InFlightRow_WithIssueUrl_RendersIssueNumberAsLink()
    {
        var id = Guid.NewGuid();
        const string issueUrl = "https://github.com/owner/repo/issues/2947";
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2947", "Issue with URL", issueUrl: issueUrl)]);

        var cut = Render<Work>();

        // The issue number must be rendered as an anchor tag with the provider URL.
        // TODO: [WARNING] The selector ".monitoring-table tbody a" matches ALL anchors inside the
        // table body. If a future change adds other links in the row (e.g. a run link), the
        // Should().Contain(...) assertion would still pass even if the specific issue-number anchor
        // is missing, silently swallowing the regression. Use a more specific selector that targets
        // only the issue-number cell, e.g. ".monitoring-table tbody td:first-child a".
        // (TestQualityReviewer, issue #2947)
        var links = cut.FindAll(".monitoring-table tbody a");
        links.Should().Contain(a => a.GetAttribute("href") == issueUrl,
            "the issue number must be a link to the provider when IssueUrl is set");
        links.Should().Contain(a => a.TextContent.Contains("#2947"),
            "the link text must include the issue number");
    }

    /// <summary>
    /// When an in-flight row has no IssueUrl (null), the issue number must be rendered as a plain
    /// span (not an anchor), preserving previous behaviour for items without a stored URL.
    /// </summary>
    [Fact]
    public void InFlightRow_WithoutIssueUrl_RendersIssueNumberAsPlainSpan()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2947", "No URL issue", issueUrl: null)]);

        var cut = Render<Work>();

        // No anchor tags should link to a provider URL for this row.
        var monitoringLinks = cut.FindAll(".monitoring-table tbody td a");
        monitoringLinks.Should().BeEmpty(
            "without IssueUrl the issue number must render as a plain span, not a link");
        // The number must still appear as text.
        cut.Markup.Should().Contain("#2947",
            "the issue number must still render when IssueUrl is null");
    }

    // ── Browse & dispatch deep-link (issue #2947) ─────────────────────────────

    /// <summary>
    /// The "Browse &amp; dispatch" link on the Work page must navigate to
    /// <c>/pipelines?dispatch=issues</c> so that the Pipelines page opens the issue drawer directly.
    /// </summary>
    [Fact]
    public void WorkPage_BrowseAndDispatchLink_NavigatesToPipelinesWithDispatchParam()
    {
        var cut = Render<Work>();

        var link = cut.Find("a.cockpit-pager-btn[href*='pipelines']");
        link.GetAttribute("href").Should().Contain("dispatch=issues",
            "the Browse & dispatch link must deep-link to the issue drawer via ?dispatch=issues");
    }

    // TODO: [WARNING] Acceptance criterion "Clicking an active run row on the Overview page opens the run
    // detail / pipeline sidebar" has no bunit component test. The Overview.razor active-run click path
    // (cockpit-run-row → OpenRun(run.RunId)) is covered only by a pre-existing E2E test
    // (ActiveRun_RowClick_OpensRunDetailPage in MonitoringInteractionTests.cs). Add a bunit test for
    // Overview.razor that: (1) mocks IPipelineApiRunHistoryClient to return an active run, (2) renders
    // Overview, (3) clicks the cockpit-run-row element, and (4) asserts NavigationManager.Uri ends with
    // "runs/{runId}" — matching the pattern of InFlightRow_Click_NavigatesToRunDetailPage above.

    // ── Provider backlog card (issue #2487) ───────────────────────────────────

    /// <summary>Labels the API treats as not ready (BacklogService.NotReadyLabels).</summary>
    private static readonly HashSet<string> s_notReadyLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        AgentLabels.Done, AgentLabels.Error, AgentLabels.NeedsRefinement, AgentLabels.WontDo, AgentLabels.Cancelled,
        AgentLabels.InProgress, AgentLabels.Next, AgentLabels.Epic, AgentLabels.EpicApproved, AgentLabels.Review, AgentLabels.EpicInProgress, AgentLabels.Triage, "backlog",
    };

    /// <summary>
    /// Makes GetBacklogAsync return the given issues as the API computes them: no open dependencies,
    /// so an issue is ready unless a lifecycle label rules it out.
    /// </summary>
    private void SetupBacklogProvider(IReadOnlyList<IssueSummary> issues, bool isTruncated = false)
    {
        var backlog = issues
            .Select(i => new BacklogIssue(i.Identifier, i.Title, i.Url, !(i.Labels ?? []).Any(s_notReadyLabels.Contains), [], i.Labels, i.LabelColors, IssueProviderConfigId: "github"))
            .ToList();
        _mockBrowse
            .Setup(b => b.GetBacklogAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BacklogResult(backlog, isTruncated));
    }

    [Fact]
    public async Task BacklogCard_ShowsExactCount_WhenNotTruncated()
    {
        // 2 ready issues, 1 blocked — provider returns HasMore=false so IsTruncated=false.
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "10", Title = "Ready one", Labels = Array.Empty<string>(), Description = "", Url = null },
            new IssueSummary { Identifier = "11", Title = "Ready two", Labels = Array.Empty<string>(), Description = "", Url = null },
        });

        var cut = Render<Work>();

        // Wait for the backlog to finish loading (OnAfterRenderAsync sets _backlogLoading=false).
        await cut.WaitForStateAsync(
            () => !cut.Markup.Contains("checking…"),
            TimeSpan.FromSeconds(5));

        // The backlog card is the last .cockpit-card on the page. The header span shows the count.
        // TODO: [WARNING] Using .Last() on .cockpit-card-header span is fragile: if a new cockpit-card
        // is added after the backlog card, .Last() will target the wrong span and the assertion may
        // pass on unrelated content while the actual backlog header is never checked. Consider finding
        // the cockpit-card that contains "Provider backlog" text and then locating its span within.
        var headerSpan = cut.FindAll(".cockpit-card-header span").Last();
        // Header should show exact "N ready · M open" without a "+" suffix.
        headerSpan.TextContent.Should().MatchRegex(@"\d+ ready · \d+ open$",
            "non-truncated header must show exact counts without a + suffix");
        headerSpan.TextContent.Should().NotContain("+",
            "non-truncated header must not contain a + indicator");
    }

    [Fact]
    public async Task BacklogCard_ShowsTruncationIndicator_WhenResultIsTruncated()
    {
        // The API stopped at its per-provider cap while more pages existed.
        SetupBacklogProvider(
            Enumerable.Range(1, 200)
                .Select(i => new IssueSummary { Identifier = i.ToString(), Title = $"I{i}", Labels = Array.Empty<string>(), Description = "", Url = null })
                .ToList(),
            isTruncated: true);

        var cut = Render<Work>();

        // Wait for the backlog to finish loading (OnAfterRenderAsync sets _backlogLoading=false).
        await cut.WaitForStateAsync(
            () => !cut.Markup.Contains("checking…"),
            TimeSpan.FromSeconds(5));

        var headerSpan = cut.FindAll(".cockpit-card-header span").Last();
        // Header should contain a "+" to indicate truncation.
        headerSpan.TextContent.Should().Contain("+",
            "truncated header must contain a + indicator when IsTruncated is true");
        // The table must still render the fetched issues.
        var rows = cut.FindAll(".monitoring-table tbody tr");
        rows.Should().HaveCountGreaterThanOrEqualTo(1, "truncated backlog must still render fetched issues");
    }

    [Fact]
    public async Task BacklogCard_ShowsEmptyMessage_WhenNoIssuesFound()
    {
        // The constructor stubs an empty backlog; this confirms the empty-state div is shown.
        var cut = Render<Work>();

        // Wait for the backlog to finish loading.
        await cut.WaitForStateAsync(
            () => !cut.Markup.Contains("checking…"),
            TimeSpan.FromSeconds(5));

        cut.Markup.Should().Contain("No open issues found",
            "the empty-state message must be shown when no issues are returned");
    }

    // ── Backlog readiness rendering — label-based and work-item-based (Issue #2942) ──

    [Fact]
    public async Task BacklogCard_IssueWithInProgressLabel_ShowsInProgressBadge_NotReady()
    {
        // An issue with agent:state:in-progress must NOT show "Ready". The API's BacklogService sets IsReady=false
        // for it (BacklogServiceTests.GetBacklogAsync_IssueWithInProgressLabel_IsNotReady pins that);
        // SetupBacklogProvider mirrors the rule, so this test covers the rendering given that flag.
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Running issue", Labels = s_inProgressLabels, Description = "", Url = null },
        });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        cut.Markup.Should().NotContain(">Ready<", "agent:state:in-progress issues must never show Ready");
        cut.Markup.Should().Contain("In progress", "agent:state:in-progress issue must show 'In progress' badge");
    }

    [Fact]
    public async Task BacklogCard_IssueWithDoneLabel_ShowsDoneBadge_NotReady()
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Done issue", Labels = s_doneLabels, Description = "", Url = null },
        });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        cut.Markup.Should().NotContain(">Ready<", "agent:state:done issues must never show Ready");
        cut.Markup.Should().Contain("Done", "agent:state:done issue must show 'Done' badge");
    }

    [Theory]
    [InlineData(AgentLabels.Cancelled, "Cancelled")]
    [InlineData(AgentLabels.WontDo, "Won't do")]
    [InlineData("Agent:State:Cancelled", "Cancelled")]
    [InlineData("Agent:State:Wont-Do", "Won't do")]
    public async Task BacklogCard_CancelledAndWontDoIssues_ShowDifferentChips(string label, string expected)
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Stopped issue", Labels = [label], Description = "", Url = null },
        });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        FindBacklogChip(cut).TextContent.Trim().Should().Be(expected);
        FindBacklogChip(cut).GetAttribute("style").Should().Be("color: var(--text-muted); background: var(--bg-hover);");
    }

    [Theory]
    [InlineData(AgentLabels.Rework)]
    [InlineData("Agent:Rework")]
    public async Task BacklogCard_ReworkIssue_ShowsReworkQueued(string label)
    {
        // agent:rework alone does not make an issue not ready in the API, so the fixture says so itself.
        _mockBrowse
            .Setup(b => b.GetBacklogAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BacklogResult(
                [new BacklogIssue("42", "Rework issue", null, IsReady: false, [], [label], null, IssueProviderConfigId: "github")], false));

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        FindBacklogChip(cut).TextContent.Trim().Should().Be("Rework queued");
        FindBacklogChip(cut).GetAttribute("style").Should().Be("color: #fff; background: var(--accent-fill);");
    }

    // An epic waiting for its parts carries agent:state:epic: it is an epic, not work to start.
    [Theory]
    [InlineData(AgentLabels.EpicInProgress)]
    [InlineData("Agent:State:Epic")]
    public async Task BacklogCard_EpicInProgressIssue_ShowsEpic(string label)
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Waiting epic", Labels = [label], Description = "", Url = null },
        });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        FindBacklogChip(cut).TextContent.Trim().Should().Be("Epic");
        FindBacklogChip(cut).GetAttribute("style").Should().Be("color: var(--text-muted); background: var(--bg-hover);");
    }

    [Theory]
    [InlineData(AgentLabels.Triage, "Triage", "color: var(--text-muted); background: var(--bg-hover);")]
    [InlineData(AgentLabels.Review, "Waiting for review", "color: var(--warning); background: var(--warning-bg);")]
    public async Task BacklogCard_IssueInTriage_ShowsWhereItStands(string label, string expected, string style)
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Problem report", Labels = [label], Description = "", Url = null },
        });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        FindBacklogChip(cut).TextContent.Trim().Should().Be(expected);
        FindBacklogChip(cut).GetAttribute("style").Should().Be(style);
    }

    [Fact]
    public async Task BacklogCard_HeaderReadyCount_ExcludesLabelledIssues()
    {
        // 1 ready issue + 1 agent:state:in-progress issue → header must show "1 ready · 2 open"
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "10", Title = "Ready issue", Labels = Array.Empty<string>(), Description = "", Url = null },
            new IssueSummary { Identifier = "11", Title = "In-progress issue", Labels = s_inProgressLabels, Description = "", Url = null },
        });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        var headerSpan = cut.FindAll(".cockpit-card-header span")[^1];
        headerSpan.TextContent.Should().StartWith("1 ready",
            "header count must exclude the agent:state:in-progress issue from the ready count");
        headerSpan.TextContent.Should().Contain("2 open",
            "header must still count all open issues");
    }

    [Fact]
    public async Task BacklogCard_IssueWithActiveWorkItem_ShowsRunningBadge_NotReady()
    {
        // An issue that is Ready (no blocking labels) but has an active work item must show "Running"
        // and not count toward the ready total.
        var issueIdentifier = "42";
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = issueIdentifier, Title = "Running issue", Labels = Array.Empty<string>(), Description = "", Url = null },
        });

        // Seed an active work item for the same issue
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakeActiveItem(Guid.NewGuid(), issueIdentifier) });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        // The active work item overrides the backlog readiness for this issue
        cut.Markup.Should().NotContain(">Ready<", "issue with active work item must not show Ready");
        cut.Markup.Should().Contain("Running", "issue with active work item must show Running badge");
    }

    [Fact]
    public async Task BacklogCard_HeaderReadyCount_ExcludesActiveWorkItemIssues()
    {
        // Issue #42: IsReady=true in backlog, but also has an active work item → must not count
        // Issue #43: IsReady=true, no active work item → must count
        var activeIssueId = "42";
        var readyIssueId = "43";
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = activeIssueId, Title = "Active issue", Labels = Array.Empty<string>(), Description = "", Url = null },
            new IssueSummary { Identifier = readyIssueId, Title = "Ready issue", Labels = Array.Empty<string>(), Description = "", Url = null },
        });

        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakeActiveItem(Guid.NewGuid(), activeIssueId) });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        var headerSpan = cut.FindAll(".cockpit-card-header span")[^1];
        headerSpan.TextContent.Should().StartWith("1 ready",
            "header count must not include the issue that has an active work item");
        headerSpan.TextContent.Should().Contain("2 open",
            "both issues should still be counted as open");
    }

    // ── Backlog readiness — Queued / Running chip split (Issue #3457) ─────────

    /// <summary>
    /// Finds the single .cockpit-chip inside the Provider backlog card.
    /// Scoped to the Provider backlog card to avoid matching chips in the queue or in-flight tables.
    /// </summary>
    private static AngleSharp.Dom.IElement FindBacklogChip(IRenderedComponent<Work> cut)
    {
        var backlogCard = cut.FindAll(".cockpit-card")
            .First(card => card.QuerySelector("h2")?.TextContent?.Trim() == "Provider backlog");
        // TODO: [WARNING] QuerySelector returns null when no chip is present, and the null-forgiving
        //   operator suppresses the compiler warning. A regression that prevents the chip from rendering
        //   would surface as a NullReferenceException rather than a useful assertion failure. Consider
        //   using FindAll + asserting count > 0 first, or adding chip.Should().NotBeNull("…") in each
        //   caller before dereferencing.
        return backlogCard.QuerySelector(".cockpit-chip")!;
    }

    [Fact]
    public async Task BacklogCard_IssueWithPendingWorkItem_ShowsQueuedChip()
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Pending issue", Labels = Array.Empty<string>(), Description = "", Url = null },
        });

        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakePendingItem(Guid.NewGuid()) });
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ActiveWorkItemDto>());

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        var chip = FindBacklogChip(cut);
        // TODO: [WARNING] Only the chip text is asserted here. The acceptance criteria also require that
        //   the Queued chip uses var(--accent). If GetWorkItemDisplay returned ("Queued", "error"), this
        //   assertion would still pass. Consider adding:
        //   chip.GetAttribute("style").Should().Contain("var(--accent)", "Queued chip must use accent colour");
        chip.TextContent.Trim().Should().Be("Queued",
            "a backlog issue whose only WorkItem is Pending must show 'Queued', not 'Running'");
    }

    [Fact]
    public async Task BacklogCard_IssueWithDispatchedWorkItem_ShowsRunningChip()
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Dispatched issue", Labels = Array.Empty<string>(), Description = "", Url = null },
        });

        // TODO: [WARNING] GetPendingAsync is not set up explicitly here; the test relies on the
        //   constructor's default empty stub. Unlike the other three new tests this provides no
        //   self-documenting guarantee that a Dispatched item in _active is not matched by a stale
        //   pending list. Consider adding an explicit ReturnsAsync(Array.Empty<PendingWorkItemDto>())
        //   setup to make the intent unambiguous.
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakeActiveItem(Guid.NewGuid(), "42") with { Status = WorkItemStatus.Dispatched } });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        var chip = FindBacklogChip(cut);
        // TODO: [WARNING] Only the chip text is asserted; no style assertion verifies the accent colour.
        //   The original bug was that label-derived style overrode the work-item chip colour. A regression
        //   where the Dispatched path returned a different style class would go undetected. Consider adding:
        //   chip.GetAttribute("style").Should().Contain("var(--accent)", "Dispatched chip must use accent colour");
        chip.TextContent.Trim().Should().Be("Running",
            "a backlog issue whose WorkItem is Dispatched must show 'Running'");
    }

    [Fact]
    public async Task BacklogCard_IssueWithActiveWorkItemAndErrorLabel_ShowsAccentRunningChip()
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Error+active issue", Labels = new[] { AgentLabels.Error }, Description = "", Url = null },
        });

        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakeActiveItem(Guid.NewGuid(), "42") });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        var chip = FindBacklogChip(cut);
        chip.TextContent.Trim().Should().Be("Running",
            "an active work item must override the label chip and show 'Running'");
        chip.GetAttribute("style").Should().Contain("var(--accent-fill)",
            "the Running chip for an active work item must use the accent badge, not the error label colour");
        chip.GetAttribute("style").Should().Contain("color: #fff",
            "text in the accent colour on the accent background cannot be read");
        chip.GetAttribute("style").Should().NotContain("var(--error)",
            "the Running chip must not use the error colour even when the issue has agent:state:error label");
        // TODO: [WARNING] The absence of var(--success) is not asserted. If a regression caused
        //   effectiveIsReady to be true alongside an active WorkItem, FindBacklogChip would return the
        //   success chip, the Contain("var(--accent)") assertion would fail, but NotContain("var(--error)")
        //   would pass — obscuring the root cause. Consider also asserting:
        //   chip.GetAttribute("style").Should().NotContain("var(--success)", "work-item chip must not be success-styled");
    }

    [Fact]
    public async Task BacklogCard_HeaderReadyCount_ExcludesPendingWorkItemIssues()
    {
        // Issue #42: IsReady=true but has a Pending WorkItem → must not count as ready
        // Issue #43: IsReady=true, no WorkItem → must count as ready
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Pending issue", Labels = Array.Empty<string>(), Description = "", Url = null },
            new IssueSummary { Identifier = "43", Title = "Ready issue", Labels = Array.Empty<string>(), Description = "", Url = null },
        });

        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            // TODO: [WARNING] MakePendingItem hardcodes IssueIdentifier = "42" (a shared constant in the
            //   helper). This test relies on that implicit coupling: issue "42" is the pending one and "43"
            //   is the ready one. If MakePendingItem's constant ever changes, the identifier match in
            //   GetWorkItemDisplay will silently break and the "1 ready" assertion may pass for the wrong
            //   reason. Consider constructing a local PendingWorkItemDto with IssueIdentifier = "42" set
            //   explicitly to remove the coupling.
            .ReturnsAsync(new[] { MakePendingItem(Guid.NewGuid()) });

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        var headerSpan = cut.FindAll(".cockpit-card-header span")[^1];
        headerSpan.TextContent.Should().StartWith("1 ready",
            "header count must exclude the issue that has a Pending WorkItem from the ready count");
        headerSpan.TextContent.Should().Contain("2 open",
            "both issues should still be counted as open");
    }

    public static TheoryData<string, WorkItemTaskType> WorkOnSomethingElse => new()
    {
        // The same number in another tracker is another issue
        { "gitlab", WorkItemTaskType.Implementation },
        // A review's number is a pull request, which GitLab numbers apart from the issues
        { "github", WorkItemTaskType.Review },
    };

    [Theory]
    [MemberData(nameof(WorkOnSomethingElse))]
    public async Task BacklogCard_WorkOnSomethingElseWithTheSameNumber_LeavesTheIssueReady(string tracker, WorkItemTaskType taskType)
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Ready issue", Labels = Array.Empty<string>(), Description = "", Url = null },
        });
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), "42") with { IssueProviderConfigId = tracker, TaskType = taskType }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueProviderConfigId = tracker, TaskType = taskType }]);

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        FindBacklogChip(cut).TextContent.Trim().Should().Be("Ready");
        cut.FindAll(".cockpit-card-header span")[^1].TextContent.Should().Be("1 ready · 1 open");
    }

    // Only reviews are left out: an epic with a decomposition run is still being worked on.
    [Theory]
    [InlineData(true, "Running")]
    [InlineData(false, "Queued")]
    public async Task BacklogCard_DecompositionOfTheSameIssue_MarksTheIssue(bool isActive, string expectedChip)
    {
        SetupBacklogProvider(new[]
        {
            new IssueSummary { Identifier = "42", Title = "Epic", Labels = Array.Empty<string>(), Description = "", Url = null },
        });
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(isActive
                ? [MakeActiveItem(Guid.NewGuid(), "42") with { TaskType = WorkItemTaskType.Decomposition }]
                : []);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(isActive
                ? []
                : [MakePendingItem(Guid.NewGuid()) with { TaskType = WorkItemTaskType.Decomposition }]);

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("checking…"));

        FindBacklogChip(cut).TextContent.Trim().Should().Be(expectedChip);
        cut.FindAll(".cockpit-card-header span")[^1].TextContent.Should().Be("0 ready · 1 open");
    }

    // ── An overtaken backlog request (issue #5127) ────────────────────────────

    /// <summary>
    /// Renders the page while the backlog request for "All projects" waits, then switches to a project, whose
    /// request waits too. A test answers the two in the order it needs.
    /// </summary>
    private async Task<(IRenderedComponent<Work> Page, TaskCompletionSource<BacklogResult> Older, TaskCompletionSource<BacklogResult> Newer)>
        RenderWithTwoWaitingBacklogRequestsAsync()
    {
        var older = new TaskCompletionSource<BacklogResult>();
        var newer = new TaskCompletionSource<BacklogResult>();
        _mockBrowse.Setup(b => b.GetBacklogAsync("", It.IsAny<CancellationToken>())).Returns(older.Task);
        _mockBrowse.Setup(b => b.GetBacklogAsync("shop", It.IsAny<CancellationToken>())).Returns(newer.Task);

        var cut = Render<Work>();
        var state = Services.GetRequiredService<CockpitState>();
        await cut.InvokeAsync(() => state.SetProject("shop", "Web shop"));

        _mockBrowse.Verify(b => b.GetBacklogAsync("", It.IsAny<CancellationToken>()), Times.Once);
        _mockBrowse.Verify(b => b.GetBacklogAsync("shop", It.IsAny<CancellationToken>()), Times.Once);
        return (cut, older, newer);
    }

    private static BacklogResult BacklogOf(params string[] identifiers) => new(
        identifiers.Select(id => new BacklogIssue(id, $"Issue {id}", null, IsReady: true, [], IssueProviderConfigId: "github")).ToList(),
        IsTruncated: false);

    private static AngleSharp.Dom.IElement BacklogCard(IRenderedComponent<Work> cut) =>
        cut.FindAll(".cockpit-card").First(card => card.QuerySelector("h2")?.TextContent.Trim() == "Provider backlog");

    private static IEnumerable<string> BacklogNumbers(IRenderedComponent<Work> cut) =>
        BacklogCard(cut).QuerySelectorAll("tbody tr td:first-child span.monitoring-mono").Select(s => s.TextContent);

    [Fact]
    public async Task Backlog_OlderAnswerArrivesLast_IsDropped()
    {
        var (cut, older, newer) = await RenderWithTwoWaitingBacklogRequestsAsync();

        await cut.InvokeAsync(() => newer.SetResult(BacklogOf("77")));
        await cut.InvokeAsync(() => older.SetResult(BacklogOf("11", "12")));
        await cut.InvokeAsync(() => { }); // the older request's continuation has run

        BacklogNumbers(cut).Should().Equal("#77");
        BacklogCard(cut).QuerySelector(".cockpit-card-header span")!.TextContent.Should().Be("1 ready · 1 open");
    }

    [Fact]
    public async Task Backlog_OlderAnswerArrivesFirst_KeepsChecking()
    {
        var (cut, older, newer) = await RenderWithTwoWaitingBacklogRequestsAsync();

        await cut.InvokeAsync(() => older.SetResult(BacklogOf("11", "12")));
        await cut.InvokeAsync(() => { }); // the older request's continuation has run

        BacklogCard(cut).QuerySelector(".cockpit-card-header span")!.TextContent.Should().Be("checking…");
        BacklogCard(cut).QuerySelector(".cockpit-empty")!.TextContent.Should().Be("Checking the provider backlog…");
        BacklogNumbers(cut).Should().BeEmpty();

        await cut.InvokeAsync(() => newer.SetResult(BacklogOf("77")));

        BacklogNumbers(cut).Should().Equal("#77");
    }

    // ── In-flight sort order (issue #4203) ────────────────────────────────────

    /// <summary>
    /// Items returned from the API in the wrong order must be re-sorted so the
    /// oldest DispatchedAt (longest-running) appears first.
    /// </summary>
    [Fact]
    public async Task InFlight_SortedLongestRunningFirst()
    {
        var idA = Guid.NewGuid(); // oldest — should appear first
        var idB = Guid.NewGuid(); // newest — should appear last
        var idC = Guid.NewGuid(); // middle

        // Return items deliberately out of order: newest first, then middle, then oldest.
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MakeActiveItem(idB, "2") with { DispatchedAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
                MakeActiveItem(idC, "3") with { DispatchedAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
                MakeActiveItem(idA, "1") with { DispatchedAt = DateTimeOffset.UtcNow.AddMinutes(-10) },
            ]);

        var cut = Render<Work>();
        await cut.InvokeAsync(() => Task.CompletedTask);

        // Cancel buttons are rendered in in-flight row order; their data-testids encode the item Id.
        var cancelBtns = cut.FindAll("[data-testid^='cancel-btn-']");
        cancelBtns.Should().HaveCount(3);
        cancelBtns[0].GetAttribute("data-testid").Should().Be($"cancel-btn-{idA}",
            "the oldest item (longest running) must appear first");
        cancelBtns[1].GetAttribute("data-testid").Should().Be($"cancel-btn-{idC}",
            "the middle item must appear second");
        cancelBtns[2].GetAttribute("data-testid").Should().Be($"cancel-btn-{idB}",
            "the newest item must appear last");
    }

    /// <summary>
    /// An item with null DispatchedAt (just dispatched or pre-dates the field) must sort
    /// to the end — after all items that have a DispatchedAt value — because SortActive
    /// uses DateTimeOffset.MaxValue as the null sentinel.
    /// </summary>
    [Fact]
    public async Task InFlight_NullDispatchedAt_SortsToEnd()
    {
        var idWithTime = Guid.NewGuid(); // has DispatchedAt — must appear first
        var idNoTime = Guid.NewGuid(); // null DispatchedAt — must appear last

        // Return null-dispatched item first so any sort regression is immediately visible.
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MakeActiveItem(idNoTime,   "99") with { DispatchedAt = null },
                MakeActiveItem(idWithTime, "1")  with { DispatchedAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
            ]);

        var cut = Render<Work>();
        await cut.InvokeAsync(() => Task.CompletedTask);

        var cancelBtns = cut.FindAll("[data-testid^='cancel-btn-']");
        cancelBtns.Should().HaveCount(2);
        cancelBtns[0].GetAttribute("data-testid").Should().Be($"cancel-btn-{idWithTime}",
            "the item with a DispatchedAt value must appear before the null-dispatched item");
        cancelBtns[1].GetAttribute("data-testid").Should().Be($"cancel-btn-{idNoTime}",
            "the null-DispatchedAt item must sort to the end via the DateTimeOffset.MaxValue sentinel");
    }

    // ── Spec 049: actions follow the role on the item's own project ───────────

    private const string AccessProjectP = "6f1c2a9e-0000-0000-0000-00000000000a";
    private const string AccessProjectQ = "6f1c2a9e-0000-0000-0000-00000000000b";

    private void SetupItemsOfBothProjects(Guid pendingP, Guid pendingQ, Guid activeP, Guid activeQ)
    {
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MakePendingItem(pendingP, 10) with { ProjectId = Guid.Parse(AccessProjectP) },
                MakePendingItem(pendingQ, 20) with { ProjectId = Guid.Parse(AccessProjectQ) },
            ]);
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MakeActiveItem(activeP, "1") with { ProjectId = Guid.Parse(AccessProjectP) },
                MakeActiveItem(activeQ, "2") with { ProjectId = Guid.Parse(AccessProjectQ) },
            ]);
    }

    [Fact]
    public void Access_OperatorOfOneProject_GetsControlsOnlyForThatProjectsItems()
    {
        Guid pendingP = Guid.NewGuid(), pendingQ = Guid.NewGuid(), activeP = Guid.NewGuid(), activeQ = Guid.NewGuid();
        SetupItemsOfBothProjects(pendingP, pendingQ, activeP, activeQ);
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.Operator), (AccessProjectQ, AccessRole.ReadOnly)));

        var cut = Render<Work>();

        cut.FindAll($"[data-testid='cancel-btn-{activeP}']").Should().ContainSingle();
        cut.FindAll($"[data-testid='cancel-btn-{activeQ}']").Should().BeEmpty("readonly on Q renders no cancel control");
        cut.FindAll($"input[aria-label='Priority weight for {pendingP}']").Should().ContainSingle();
        cut.FindAll($"input[aria-label='Priority weight for {pendingQ}']").Should().BeEmpty();
        cut.Find($"[data-testid='priority-readonly-{pendingQ}']").TextContent.Should().Be("20");
    }

    [Fact]
    public void Access_GlobalReadOnly_GetsNoActionControls()
    {
        Guid pendingP = Guid.NewGuid(), pendingQ = Guid.NewGuid(), activeP = Guid.NewGuid(), activeQ = Guid.NewGuid();
        SetupItemsOfBothProjects(pendingP, pendingQ, activeP, activeQ);
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));

        var cut = Render<Work>();

        cut.FindAll("[data-testid^='cancel-btn-']").Should().BeEmpty();
        cut.FindAll("input.priority-input").Should().BeEmpty();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Contains("Remove"));
    }

    [Fact]
    public void Access_ItemWithoutProject_NeedsAGlobalRole()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id)]);
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.Operator)));

        var cut = Render<Work>();

        cut.FindAll($"[data-testid='cancel-btn-{id}']").Should().BeEmpty();
    }

    // ── Issue #4986: one assertion per call site of the shared text helpers ────

    [Fact]
    public void WorkPage_ItemsUnderAMinuteOld_SayJustNow_InBothTilesAndBothTables()
    {
        var recent = DateTimeOffset.UtcNow.AddSeconds(-30);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { CreatedAt = recent }]);
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid()) with { DispatchedAt = recent }]);

        var cut = Render<Work>();

        var tiles = cut.FindAll(".cockpit-stat-strip .cockpit-stat");
        tiles[0].TextContent.Trim().Should().EndWith(": just now", "this is the in-flight tile");
        tiles[1].TextContent.Trim().Should().EndWith(": just now", "this is the queued tile");

        var tables = cut.FindAll("table.work-table");
        tables[0].QuerySelectorAll("tbody tr td")[5].TextContent.Trim().Should().Be("just now", "this is the Dispatched cell");
        tables[1].QuerySelectorAll("tbody tr td")[5].TextContent.Trim().Should().Be("just now", "this is the Age cell");
    }

    [Fact]
    public async Task WorkPage_LongTitles_AreCutAfter60CharactersWithEllipsis_InEveryTable()
    {
        const string digits = "012345678901234567890123456789012345678901234567890123456789";
        const string inFlightTitle = "A" + digits;
        const string queuedTitle = "B" + digits;
        const string backlogTitle = "C" + digits;
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueTitle = queuedTitle }]);
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), issueTitle: inFlightTitle)]);
        SetupBacklogProvider([new IssueSummary { Identifier = "10", Title = backlogTitle, Labels = Array.Empty<string>(), Description = "", Url = null }]);

        var cut = Render<Work>();
        await cut.WaitForStateAsync(() => cut.FindAll("table.monitoring-table").Count == 3);

        const string titleSpan = "tbody tr td span[style='color: var(--text-muted);']";
        var tables = cut.FindAll("table.monitoring-table");
        tables[0].QuerySelector(titleSpan)!.TextContent.Should().Be(inFlightTitle[..60] + "…");
        tables[1].QuerySelector(titleSpan)!.TextContent.Should().Be(queuedTitle[..60] + "…");
        tables[2].QuerySelector(titleSpan)!.TextContent.Should().Be(backlogTitle[..60] + "…");
    }

    // ── Issue #5229: one title component for both tables of the Work page ─────

    private static AngleSharp.Dom.IElement FirstCell(IRenderedComponent<Work> cut, bool queue, int row = 0)
    {
        var table = queue
            ? cut.Find("table.work-queue-table tbody")
            : cut.Find("table.work-table:not(.work-queue-table) tbody");
        return table.QuerySelectorAll("tr")[row].QuerySelector("td:first-child")!;
    }

    [Fact]
    public void InFlightTable_ConsolidationItem_ShowsItsTitle_NotItsInternalKey()
    {
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), "RefactoringDetection:t1") with
            {
                TaskType = WorkItemTaskType.Consolidation,
                ConsolidationType = ConsolidationRunType.RefactoringDetection,
                ConsolidationTemplateId = "t1",
                ConsolidationTemplateName = "My repository"
            }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().Be("Refactoring scan · My repository");
    }

    [Fact]
    public void WorkTables_TriageStartedByHand_ShowsItsTitle_NotItsInternalKey()
    {
        var identifier = TriageConstants.IssueIdentifierFor(Guid.NewGuid());
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), identifier, "Login fails") with { TaskType = WorkItemTaskType.Triage }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueIdentifier = identifier, IssueTitle = "Login fails", TaskType = WorkItemTaskType.Triage }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().Be("Login fails");
        FirstCell(cut, queue: true).TextContent.Trim().Should().Be("Login fails");
        cut.Markup.Should().NotContain("triage:");
    }

    [Theory]
    [InlineData(WorkItemTaskType.Review)]
    [InlineData(WorkItemTaskType.Rework)]
    public void WorkTables_PullRequestWork_IsNamedPr(WorkItemTaskType taskType)
    {
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid()) with { TaskType = taskType }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { TaskType = taskType }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().StartWith("PR #42");
        FirstCell(cut, queue: true).TextContent.Trim().Should().StartWith("PR #42");
    }

    [Theory]
    [InlineData("https://github.com/acme/repo/issues/42")]
    [InlineData("http://tracker.example/issues/42")]
    public void WorkQueueTable_WithIssueUrl_LinksTheIssue(string url)
    {
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueUrl = url }]);

        var cut = Render<Work>();

        var anchor = FirstCell(cut, queue: true).QuerySelector("a");
        anchor.Should().NotBeNull();
        anchor!.GetAttribute("href").Should().Be(url);
        anchor.GetAttribute("target").Should().Be("_blank");
        anchor.GetAttribute("rel").Should().Be("noopener");
        anchor.TextContent.Trim().Should().Be("#42 ↗");
    }

    [Fact]
    public void WorkTables_UrlThatIsNoWebAddress_IsNotALink()
    {
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), issueUrl: "javascript:alert(1)")]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueUrl = "javascript:alert(1)" }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().Be("#42");
        FirstCell(cut, queue: true).TextContent.Trim().Should().Be("#42");
        cut.FindAll("table.work-table a").Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WorkTables_WithoutIssueTitle_HaveNoMutedTitleSpan(string? title)
    {
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), issueTitle: title)]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueTitle = title }]);

        var cut = Render<Work>();

        foreach (var queue in new[] { false, true })
        {
            var cell = FirstCell(cut, queue);
            cell.TextContent.Trim().Should().Be("#42");
            cell.QuerySelector("span[style='color: var(--text-muted);']").Should().BeNull();
        }
    }

    [Fact]
    public void WorkTables_ConsolidationWithoutTemplateName_ShowsTemplateId()
    {
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), "RefactoringDetection:t1") with
            {
                TaskType = WorkItemTaskType.Consolidation,
                ConsolidationType = ConsolidationRunType.RefactoringDetection,
                ConsolidationTemplateId = "t1"
            }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with
            {
                TaskType = WorkItemTaskType.Consolidation,
                IssueIdentifier = "RefactoringDetection:t1",
                ConsolidationType = ConsolidationRunType.RefactoringDetection,
                ConsolidationTemplateId = "t1"
            }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().Be("Refactoring scan · t1");
        FirstCell(cut, queue: true).TextContent.Trim().Should().Be("Refactoring scan · t1");
    }

    [Fact]
    public void WorkTables_TriageWithoutTitle_ShowsTriage()
    {
        var identifier = TriageConstants.IssueIdentifierFor(Guid.NewGuid());
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), identifier) with { TaskType = WorkItemTaskType.Triage, IssueTitle = null }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { IssueIdentifier = identifier, TaskType = WorkItemTaskType.Triage, IssueTitle = null }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().Be("Triage");
        FirstCell(cut, queue: true).TextContent.Trim().Should().Be("Triage");
    }

    [Fact]
    public void WorkTables_TriageTitle_IsCutAt60Characters()
    {
        const string sixty = "012345678901234567890123456789012345678901234567890123456789";
        const string sixtyOne = sixty + "X";
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), TriageConstants.IssueIdentifierFor(Guid.NewGuid()), sixty) with { TaskType = WorkItemTaskType.Triage }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with
            {
                IssueIdentifier = TriageConstants.IssueIdentifierFor(Guid.NewGuid()),
                IssueTitle = sixtyOne,
                TaskType = WorkItemTaskType.Triage
            }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().Be(sixty);
        FirstCell(cut, queue: true).TextContent.Trim().Should().Be(sixty + "…");
    }

    [Fact]
    public void WorkTables_TrackerTriage_KeepsItsNumber()
    {
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(Guid.NewGuid(), "42") with { TaskType = WorkItemTaskType.Triage }]);
        _mockLists
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakePendingItem(Guid.NewGuid()) with { TaskType = WorkItemTaskType.Triage }]);

        var cut = Render<Work>();

        FirstCell(cut, queue: false).TextContent.Trim().Should().StartWith("#42");
        FirstCell(cut, queue: true).TextContent.Trim().Should().StartWith("#42");
    }

    [Fact]
    public void InFlightTable_TitleLink_StopsPropagation()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "42", issueUrl: "https://github.com/acme/repo/issues/42")]);

        var cut = Render<Work>();
        var nav = Services.GetRequiredService<NavigationManager>();
        var initialUri = nav.Uri;

        try
        {
            FirstCell(cut, queue: false).QuerySelector("a")!.Click();
        }
        catch (MissingEventHandlerException)
        {
            // The link has no Blazor click handler of its own; bUnit raises this instead of
            // bubbling to the row handler when propagation is stopped on the link.
            nav.Uri.Should().Be(initialUri, "clicking the title link must not trigger the row navigation");
        }

        nav.Uri.Should().Be(initialUri, "clicking the title link must not trigger the row navigation");

        cut.Find("table.work-table:not(.work-queue-table) tbody tr").Click();
        nav.Uri.Should().EndWith($"runs/{id}");
    }

    [Fact]
    public void InFlightCancel_ShowsNewConfirmQuestion()
    {
        var id = Guid.NewGuid();
        _mockLists
            .Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeActiveItem(id, "2937", "Live run")]);

        var cut = Render<Work>();

        cut.Find($"[data-testid='cancel-btn-{id}']").Click();

        cut.Find(".monitoring-table:not(.work-queue-table) tbody tr").TextContent.Should().Contain("Cancel this run?");
        cut.Markup.Should().NotContain("Cancel run #");
    }
}
