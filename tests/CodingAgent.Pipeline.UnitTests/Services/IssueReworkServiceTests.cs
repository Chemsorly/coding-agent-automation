using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using Serilog;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="IssueReworkService"/> extracted from HousekeepingService.
/// Tests exercise <see cref="IssueReworkService.TriggerConflictReworkAsync"/> directly.
/// </summary>
public class IssueReworkServiceTests
{
    private const string RepoId = "rp-rework";
    private const string IssueProviderId = "ip-rework";

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static IssueReworkService Create() => new(Log.Logger);

    private static PullRequestSummary MakePr(int number, string branch = "feature/pr-42", bool isDraft = false,
        string description = "")
        => new()
        {
            Number = number,
            Identifier = number.ToString(),
            Title = $"PR #{number}",
            Description = description,
            Labels = Array.Empty<string>(),
            BranchName = branch,
            TargetBranch = "main",
            Url = $"https://example.com/pr/{number}",
            IsDraft = isDraft,
        };

    private static IssueDetail MakeIssue(string id, params string[] labels) => new()
    {
        IsAuthorVerified = true,
        Identifier = id,
        Title = $"Issue {id}",
        Description = string.Empty,
        Labels = labels
    };

    private static readonly KeyValuePair<string, object?> RepoTag =
        new("repo_provider_id", RepoId);

    private static Task InvokeAsync(
        IssueReworkService svc,
        IReadOnlyList<PullRequestSummary> sorted,
        Mock<IRepositoryProvider> repo,
        Mock<IIssueProvider> issues,
        IReadOnlyDictionary<int, PrMergeabilityStatus> mergeabilityMap,
        IReadOnlySet<string>? activeRunBranches = null,
        bool activeRunBranchesUnavailable = false)
    {
        return svc.TriggerConflictReworkAsync(
            new ConflictReworkRequest
            {
                Sorted = sorted,
                MergeabilityMap = mergeabilityMap,
                ActiveRunBranches = activeRunBranches ?? new HashSet<string>(),
                ActiveRunBranchesUnavailable = activeRunBranchesUnavailable,
                RepoProvider = repo.Object,
                IssueProvider = issues.Object,
                IssueProviderId = IssueProviderId,
                RepoTag = RepoTag
            },
            CancellationToken.None);
    }

    private static IReadOnlyDictionary<int, PrMergeabilityStatus> MakeMap(
        params (int prNumber, PrMergeabilityStatus status)[] entries)
    {
        var dict = new Dictionary<int, PrMergeabilityStatus>();
        foreach (var (n, s) in entries)
            dict[n] = s;
        return dict;
    }

    // ── An issue by an outside author needs a person's approval of its current text ──

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task WhenAnOutsideIssueWasEditedSinceItsApproval_ShouldNotRequeueIt(int editedMinutesAfter, bool requeued)
    {
        var approved = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(["42"]);
        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { Identifier = "42", Title = "T", Description = "", Labels = [AgentLabels.Done], IsAuthorVerified = false });
        issues.Setup(i => i.GetAcceptanceAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueAcceptance(approved, approved.AddMinutes(editedMinutesAfter)));

        await InvokeAsync(Create(), [MakePr(1)], repo, issues, MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), AgentLabels.Next, It.IsAny<CancellationToken>()),
            requeued ? Times.Once() : Times.Never());
    }

    // ── Non-conflicted PR → no rework ────────────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_NonConflictedPr_NoRework()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        var issues = new Mock<IIssueProvider>();

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Behind)));

        repo.Verify(p => p.ExtractLinkedIssuesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Active run on branch → skip ───────────────────────────────────────────

    // TODO: When the active-run branch guard fires, the test verifies ExtractLinkedIssuesAsync
    // is never called (correct) but does not verify GetIssueAsync is never called either. If a
    // future refactor accidentally calls GetIssueAsync before the branch guard, this test would
    // not detect it. Consider adding a GetIssueAsync(Times.Never) assertion to fully pin the
    // guard boundary (no issue fetch occurs before the branch check). Same gap exists in
    // TriggerConflictReworkAsync_UnavailableActiveRuns_Skipped.
    [Fact]
    public async Task TriggerConflictReworkAsync_ActiveRunOnBranch_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        var issues = new Mock<IIssueProvider>();

        var activeBranches = new HashSet<string> { "feature/pr-42" };

        await InvokeAsync(svc, [MakePr(1, "feature/pr-42")], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)),
            activeRunBranches: activeBranches);

        repo.Verify(p => p.ExtractLinkedIssuesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "branch has an active run — TriggerReworkAsync must not be called");
        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Active-run data unavailable → skip all ────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_UnavailableActiveRuns_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        var issues = new Mock<IIssueProvider>();

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)),
            activeRunBranchesUnavailable: true);

        repo.Verify(p => p.ExtractLinkedIssuesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never,
            "active-run data unavailable — all rework must be skipped conservatively");
    }

    // ── Conflicted + agent:state:done → swap to agent:next ──────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_AgentDoneIssue_SwapsToNext()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Done));
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Next, It.IsAny<CancellationToken>()), Times.Once,
            "agent:state:done issue must be re-queued — open conflicted PR needs rework");
        issues.Verify(i => i.RemoveLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Done, It.IsAny<CancellationToken>()), Times.Once,
            "agent:state:done label must be removed as part of the swap");
    }

    // ── Conflicted + agent:state:error → swap to agent:next ─────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_AgentErrorIssue_SwapsToNext()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Error));
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Next, It.IsAny<CancellationToken>()), Times.Once,
            "agent:state:error is a valid rework target — open conflicted PR always needs another run");
        issues.Verify(i => i.RemoveLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Conflicted + agent:next → skip ───────────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_AgentNextIssue_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Next));

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "agent:next is an active label — must not re-queue");
    }

    // ── Conflicted + agent:state:in-progress → skip ────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_AgentInProgressIssue_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.InProgress));

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "agent:state:in-progress is an active label — must not re-queue");
    }

    // ── Conflicted + agent:state:wont-do → skip (terminal rework blocker) ───────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_WontDoIssue_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.WontDo));

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "agent:state:wont-do is an abandonment label — must not re-queue");
        issues.Verify(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Conflicted + agent:state:cancelled → skip (terminal rework blocker) ─────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_CancelledIssue_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Cancelled));

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "agent:state:cancelled is an abandonment label — must not re-queue");
        issues.Verify(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Conflicted + agent:state:review → skip (active label) ─────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_EpicReviewIssue_Skipped()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Review));

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "agent:state:review is an active label — must not re-queue");
    }

    // ── Conflicted + agent:state:needs-refinement → swap proceeds ──────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_NeedsRefinementIssue_SwapsToNext()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.NeedsRefinement));
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Next, It.IsAny<CancellationToken>()), Times.Once,
            "agent:state:needs-refinement is an intentional rework target — label swap must proceed");
    }

    // ── ExtractLinkedIssues fails → no crash ─────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ExtractLinkedIssuesFails_NoSwap()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API error"));

        var issues = new Mock<IIssueProvider>();

        var ex = await Record.ExceptionAsync(() =>
            InvokeAsync(svc, [MakePr(1)], repo, issues,
                MakeMap((1, PrMergeabilityStatus.Conflicted))));

        ex.Should().BeNull("ExtractLinkedIssues failure must be swallowed");
        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── No linked issues → no swap, no crash ─────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_NoLinkedIssues_NoSwap()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[]);

        var issues = new Mock<IIssueProvider>();

        var ex = await Record.ExceptionAsync(() =>
            InvokeAsync(svc, [MakePr(1)], repo, issues,
                MakeMap((1, PrMergeabilityStatus.Conflicted))));

        ex.Should().BeNull();
        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Issue the pipeline never finished a run on → not re-queued ───────────

    [Theory]
    [InlineData(null)]
    [InlineData("bug")]
    [InlineData(AgentLabels.Triage)]
    [InlineData(AgentLabels.Review)]
    [InlineData(AgentLabels.Generated)]
    public async Task TriggerConflictReworkAsync_ConflictedPr_IssueWithoutAFinishedRunLabel_NotRequeued(string? label)
    {
        // Anyone can link an issue to a PR (closing keywords, or by mentioning the PR in the issue). Only an issue
        // a finished run left at agent:state:done, agent:state:error or agent:state:needs-refinement is the pipeline's to re-queue.
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(label is null ? MakeIssue("42") : MakeIssue("42", label));

        await InvokeAsync(svc, [MakePr(1, "feature/auto-42-fix")], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never, "an issue without a label a finished run leaves must not be re-queued");
        issues.Verify(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Label-swap fails → swallowed, no crash ────────────────────────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_LabelSwapFails_Swallowed()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Error));
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .ThrowsAsync(new InvalidOperationException("API error on add"));

        var ex = await Record.ExceptionAsync(() =>
            InvokeAsync(svc, [MakePr(1)], repo, issues,
                MakeMap((1, PrMergeabilityStatus.Conflicted))));

        ex.Should().BeNull("label-swap failure must be swallowed");
    }

    // ── Different branch active → only that PR's branch is guarded ──────────

    [Fact]
    public async Task TriggerConflictReworkAsync_DifferentBranchActive_ProceedsForConflictedPr()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Error));
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        // Active run is on a DIFFERENT branch
        var activeBranches = new HashSet<string> { "feature/pr-99-other" };

        await InvokeAsync(svc, [MakePr(1, "feature/pr-42")], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)),
            activeRunBranches: activeBranches);

        issues.Verify(i => i.AddLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Next, It.IsAny<CancellationToken>()), Times.Once,
            "active run on a different branch must not block the swap for this PR");
    }

    // ── currentLabels scoping: only present labels are removed ────────────

    [Fact]
    public async Task TriggerConflictReworkAsync_ConflictedPr_AgentErrorIssue_OnlyRemovesErrorLabel()
    {
        // Issue has only agent:state:error. The swap must remove only agent:state:error, not all agent:* labels.
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", AgentLabels.Error));
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        // Exactly one remove: agent:state:error (the only present label, and not the new label agent:next).
        issues.Verify(i => i.RemoveLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Once,
            "agent:state:error is the only label present — must be removed exactly once");

        // No other agent:* label should have been removed.
        issues.Verify(i => i.RemoveLabelAsync(
            It.Is<IssueIdentifier>(id => id.Value == "42"),
            It.Is<string>(l => l != AgentLabels.Error), It.IsAny<CancellationToken>()), Times.Never,
            "no label other than agent:state:error should be removed");
    }

    // TODO: No span-emission tests exist for Housekeeping.ConflictRework (added in issue #2977).
    // Add tests to verify: (1) Housekeeping.ConflictRework is emitted with issue_id and pr_number
    // tags when an issue is re-queued for rework; (2) no span is emitted when the rework is skipped.

    // ── Case-insensitivity regression (issue #3366) ───────────────────────────

    /// <summary>
    /// An issue bearing a mixed-case active label (e.g. "Agent:State:In-Progress" as GitHub may
    /// preserve it from creation time) must be recognised as active and must not be re-queued.
    /// Before the fix: HousekeepingActiveLabels used StringComparer.Ordinal, so the mixed-case
    /// value was not found and the service incorrectly called AddLabelAsync. After the fix:
    /// OrdinalIgnoreCase detects the label and the swap is skipped.
    /// </summary>
    [Fact]
    public async Task TriggerConflictReworkAsync_MixedCaseActiveLabel_NotRequeued()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        // "Agent:State:In-Progress" — same value as AgentLabels.InProgress but with different casing,
        // simulating a label name preserved from creation time by the issue tracker.
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", "Agent:State:In-Progress"));
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(
            It.IsAny<IssueIdentifier>(), AgentLabels.Next, It.IsAny<CancellationToken>()), Times.Never,
            "mixed-case Agent:State:In-Progress must be treated as active — must not re-queue for rework");
        // TODO: Also verify RemoveLabelAsync is never called (Times.Never) to catch a partial re-queue
        // that removes the existing label without adding agent:next — currently only AddLabelAsync is asserted.
        // TODO: Also verify GetIssueAsync was called exactly once to pin the test to the intended code path;
        // a future guard that short-circuits before the issue fetch would let this test pass vacuously.
        // TODO: Consider using a label string that differs in a middle character (e.g. "agent:state:In-Progress")
        // rather than only the leading "A", so the test cannot pass under a comparator that happens to match
        // on the stored constant's own casing.
    }

    /// <summary>
    /// An issue bearing a mixed-case rework-blocker label (e.g. "Agent:State:Wont-Do") must be
    /// recognised as an abandonment label and must not be re-queued.
    /// Before the fix: HousekeepingTerminalReworkBlockers used StringComparer.Ordinal, so the
    /// mixed-case value was not found and the service incorrectly called AddLabelAsync.
    /// After the fix: OrdinalIgnoreCase catches it and the swap is skipped.
    /// </summary>
    [Fact]
    public async Task TriggerConflictReworkAsync_MixedCaseTerminalReworkBlocker_NotRequeued()
    {
        var svc = Create();
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)["42"]);

        var issues = new Mock<IIssueProvider>();
        // "Agent:State:Wont-Do" — same value as AgentLabels.WontDo but with different casing.
        issues.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
              .ReturnsAsync(MakeIssue("42", "Agent:State:Wont-Do"));
        // Explicit setups so any pre-fix assertion failure is clean (not a secondary Moq error).
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);

        await InvokeAsync(svc, [MakePr(1)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));

        issues.Verify(i => i.AddLabelAsync(
            It.IsAny<IssueIdentifier>(), AgentLabels.Next, It.IsAny<CancellationToken>()), Times.Never,
            "mixed-case Agent:State:Wont-Do must be treated as an abandonment label — must not re-queue for rework");
        // TODO: Also verify RemoveLabelAsync is never called (Times.Never) to catch a partial re-queue
        // that removes the existing label without adding agent:next — currently only AddLabelAsync is asserted.
        // TODO: Consider using a label string that differs in a middle character (e.g. "agent:state:Wont-Do")
        // rather than only the leading "A", so the test cannot pass under a comparator that happens to match
        // on the stored constant's own casing.
    }

    // ── References that name their repository (#4985) ────────────────────────
    // The run's tracker is acme/issues, another repository than the code repository.

    [Theory]
    [InlineData("Closes acme/issues#42")]
    [InlineData("Closes https://github.com/acme/issues/issues/42")]
    public async Task TriggerConflictReworkAsync_QualifiedReferenceToTheTracker_SwapsToNext(string description)
    {
        var issues = TrackerWithDoneIssues();

        await ReworkPrAsync(issues, description);

        VerifySwappedToNext(issues, "42", Times.Once());
    }

    [Fact]
    public async Task TriggerConflictReworkAsync_ForeignRepositoryReference_ChangesNoLabel()
    {
        var issues = TrackerWithDoneIssues();

        await ReworkPrAsync(issues, "Closes other/repo#42");

        issues.Verify(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()), Times.Once,
            "the tracker issue with that number is loaded and compared, not skipped");
        VerifySwappedToNext(issues, "42", Times.Never());
    }

    [Fact]
    public async Task TriggerConflictReworkAsync_QualifiedReferenceToAnIssueWithoutUrl_ChangesNoLabel()
    {
        var issues = TrackerWithDoneIssues(withUrl: false);

        await ReworkPrAsync(issues, "Closes acme/issues#42");

        issues.Verify(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()), Times.Once);
        VerifySwappedToNext(issues, "42", Times.Never());
    }

    [Fact]
    public async Task TriggerConflictReworkAsync_TrackerAndForeignReferences_SwapsOnlyTheTrackerIssue()
    {
        var issues = TrackerWithDoneIssues();

        await ReworkPrAsync(issues, "Closes other/repo#7\nCloses acme/issues#42");

        VerifySwappedToNext(issues, "7", Times.Never());
        VerifySwappedToNext(issues, "42", Times.Once());
    }

    [Theory]
    [InlineData("Closes other/repo#42\nCloses acme/issues#42")]
    [InlineData("Closes acme/issues#42\nFixes https://github.com/acme/issues/issues/42")]
    public async Task TriggerConflictReworkAsync_SeveralReferencesWithOneNumber_SwapsOnce(string description)
    {
        var issues = TrackerWithDoneIssues();

        await ReworkPrAsync(issues, description);

        VerifySwappedToNext(issues, "42", Times.Once());
    }

    [Fact]
    public async Task TriggerConflictReworkAsync_NumberFromBothSources_SwapsOnce()
    {
        var issues = TrackerWithDoneIssues();

        await ReworkPrAsync(issues, "Closes acme/issues#42", extracted: ["42"]);

        VerifySwappedToNext(issues, "42", Times.Once());
    }

    [Fact]
    public async Task TriggerConflictReworkAsync_ExtractedNumber_IsNotComparedWithTheIssueUrl()
    {
        var issues = TrackerWithDoneIssues(withUrl: false);

        await ReworkPrAsync(issues, "Closes other/repo#42", extracted: ["42"]);

        VerifySwappedToNext(issues, "42", Times.Once());
    }

    /// <summary>A tracker whose every issue is <c>agent:state:done</c>, with its URL in acme/issues.</summary>
    private static Mock<IIssueProvider> TrackerWithDoneIssues(bool withUrl = true)
    {
        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync((IssueIdentifier id, CancellationToken _) => new IssueDetail
              {
                  IsAuthorVerified = true,
                  Identifier = id.Value,
                  Title = $"Issue {id}",
                  Description = string.Empty,
                  Labels = [AgentLabels.Done],
                  Url = withUrl ? $"https://github.com/acme/issues/issues/{id}" : null
              });
        issues.Setup(i => i.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        issues.Setup(i => i.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
              .Returns(Task.CompletedTask);
        return issues;
    }

    /// <summary>Reworks one conflicted PR with this description and these already extracted issue numbers.</summary>
    private static Task ReworkPrAsync(
        Mock<IIssueProvider> issues, string description, IReadOnlyList<string>? extracted = null)
    {
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(p => p.ExtractLinkedIssuesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(extracted ?? []);

        return InvokeAsync(Create(), [MakePr(1, description: description)], repo, issues,
            MakeMap((1, PrMergeabilityStatus.Conflicted)));
    }

    private static void VerifySwappedToNext(Mock<IIssueProvider> issues, string issueId, Times times)
    {
        issues.Verify(i => i.AddLabelAsync(
            new IssueIdentifier(issueId), AgentLabels.Next, It.IsAny<CancellationToken>()), times);
        issues.Verify(i => i.RemoveLabelAsync(
            new IssueIdentifier(issueId), AgentLabels.Done, It.IsAny<CancellationToken>()), times);
    }
}
