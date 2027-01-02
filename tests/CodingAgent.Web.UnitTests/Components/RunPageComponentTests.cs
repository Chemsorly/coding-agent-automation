using CodingAgent.Web.Ui;
using AwesomeAssertions;
using CodingAgent.Web.Auth;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Models;
using CodingAgent.Web.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for RunPage verifying that BuildRunModelFromSummary correctly propagates
/// RunType from the summary to the PipelineRun view model, so the PipelineSidebar renders
/// the correct phase groups for decomposition runs. See issue #2600.
/// Also covers issue #2948: output tail rendering and re-dispatch button flow.
/// </summary>
public class RunPageComponentTests : BunitContext
{
    // Spec 049: pages read CurrentAccess; a global admin renders every control as before.
    // Spec 051 2.2b: cancelling goes through /api/ui (IUiWorkItemClient), checked against the run's project.
    private readonly Mock<CodingAgent.Web.Ui.IUiWorkItemClient> _workItemActions = new();

    public RunPageComponentTests()
    {
        Services.AddTestAccess();
        Services.AddSingleton(_workItemActions.Object);
        Services.AddPipelineNames();
    }

    // ── Shared scaffolding ────────────────────────────────────────────────

    /// <summary>
    /// Registers all services required by RunPage into bUnit's service collection,
    /// configured so that GetRunAsync returns the provided summary and the page renders
    /// in a completed (non-live) state.
    /// </summary>
    private void RegisterServices(PipelineRunSummary summary)
        => RegisterServices(summary, new Mock<CodingAgent.Web.Ui.IUiRunClient>());

    /// <summary>
    /// Overload accepting a pre-configured run client mock, used by re-dispatch tests that
    /// set up and assert on RedispatchAsync.
    /// </summary>
    private void RegisterServices(
        PipelineRunSummary summary,
        Mock<CodingAgent.Web.Ui.IUiRunClient> mockRunHistory,
        Action<Mock<IUiHubConnection>>? configureHub = null)
    {
        var mockHub = new Mock<IUiHubConnection>();
        mockHub.Setup(h => h.State).Returns(HubConnectionState.Disconnected);
        mockHub.Setup(h => h.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockHub.Setup(h => h.On<It.IsAnyType, It.IsAnyType>(It.IsAny<string>(), It.IsAny<Action<It.IsAnyType, It.IsAnyType>>()))
            .Returns(Mock.Of<IDisposable>());
        mockHub.Setup(h => h.On<It.IsAnyType, It.IsAnyType, It.IsAnyType>(It.IsAny<string>(), It.IsAny<Action<It.IsAnyType, It.IsAnyType, It.IsAnyType>>()))
            .Returns(Mock.Of<IDisposable>());
        mockHub.Setup(h => h.DisposeAsync()).Returns(ValueTask.CompletedTask);
        configureHub?.Invoke(mockHub);

        mockRunHistory
            .Setup(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(summary, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)));

        var mockConfigClient = new Mock<IPipelineApiConfigClient>();
        mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        Services.AddSingleton(mockHub.Object);
        Services.AddSingleton(mockRunHistory.Object);
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiTriageClient>());
        Services.AddSingleton(mockConfigClient.Object);
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiConfigClient>(c =>
            c.GetPipelineSettingsAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new CodingAgent.Contracts.Ui.UiPipelineSettings(3, 30))));
        Services.AddSingleton(new CockpitState());
    }

    /// <summary>
    /// Builds a minimal completed PipelineRunSummary with the specified RunType and FinalStep.
    /// </summary>
    private static PipelineRunSummary MakeSummary(PipelineRunType runType, PipelineStep finalStep)
    {
        var runId = Guid.NewGuid().ToString();
        // TODO [WARNING]: BrainRepoUsed is left false (default), so BrainProviderConfigId will be null on the
        // resulting model, causing SyncingBrainRepoPreRun and SyncingBrainRepoPostRun steps to be hidden by
        // the brain-provider guard. This differs silently from a typical real decomp run. Consider adding a
        // MakeSummary overload or a separate test that exercises BrainRepoUsed = true.
        return new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = "2600",
            IssueTitle = "Decomp test issue",
            FinalStep = finalStep,
            RunType = runType,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            // TODO [WARNING]: DecompositionSubIssuesAttempted is left at 0. The acceptance criterion
            // "The sub-issues stat row renders when DecompositionSubIssuesAttempted > 0 on a decomp run"
            // is not covered. Add a test that sets DecompositionSubIssuesAttempted > 0 and asserts the
            // stat row is visible, and another that confirms it is absent when the value is 0.
        };
    }

    // ── Tests ─────────────────────────────────────────────────────────────

    /// <summary>A review and a rework run are about a pull request: its number, and a link to it.</summary>
    [Theory]
    [InlineData(PipelineRunType.Review, "run-type-review", "search", "Review", "PR under review ↗", "search")]
    [InlineData(PipelineRunType.Rework, "run-type-impl", "hammer", "Rework", "Pull request ↗", "link")]
    public void PullRequestRun_ShowsItsBadgeThePrHeadingAndTheLinkToThePullRequest(
        PipelineRunType runType, string badgeClass, string badgeIcon, string badgeText, string chipText, string chipIcon)
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "7",
            IssueTitle = "Bump deps",
            FinalStep = PipelineStep.Completed,
            RunType = runType,
            ReviewPrUrl = "https://github.com/org/repo/pull/7",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var badge = cut.Find(".cockpit-page-titles .run-type-badge");
        badge.ClassList.Should().Contain(badgeClass);
        badge.QuerySelector("svg")!.GetAttribute("data-icon").Should().Be(badgeIcon);
        badge.TextContent.Trim().Should().Be(badgeText);
        cut.Find(".cockpit-page-titles h1").TextContent.Should().Be("PR #7 Bump deps");

        var chip = cut.FindAll(".cockpit-links-rail .cockpit-link-chip").Should().ContainSingle().Subject;
        chip.GetAttribute("href").Should().Be("https://github.com/org/repo/pull/7");
        chip.QuerySelector("svg")!.GetAttribute("data-icon").Should().Be(chipIcon);
        chip.TextContent.Trim().Should().Be(chipText);
    }

    [Fact]
    public void EpicReviewRun_ShowsTheDecompositionBadge()
    {
        var summary = MakeSummary(PipelineRunType.EpicReview, PipelineStep.Completed);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var badge = cut.Find(".cockpit-page-titles .run-type-badge");
        badge.ClassList.Should().Contain("run-type-decomp");
        badge.TextContent.Trim().Should().Be("Decomp");
    }

    /// <summary>Spec 053 req 8.2: the Agent row names the profile, model and effort the run recorded.</summary>
    [Fact]
    public void TheAgentRow_NamesProfileModelAndEffort()
    {
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        runs.Setup(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(summary, new CodingAgent.Contracts.Ui.UiRunAgent("Claude dotnet", "claude-opus-5-5", "high")));
        Services.AddSingleton(runs.Object);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("[data-testid='run-agent'] .v").TextContent.Should().Be("Claude dotnet · claude-opus-5-5 · effort high");
    }

    private IRenderedComponent<RunPage> RenderAgentRow(CodingAgent.Contracts.Ui.UiRunAgent agent)
    {
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        runs.Setup(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(summary, agent));
        Services.AddSingleton(runs.Object);

        return Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));
    }

    [Fact]
    public void TheAgentRow_ShowsTheFallbackLine_Spec061Req5_9()
    {
        var cut = RenderAgentRow(new CodingAgent.Contracts.Ui.UiRunAgent("Claude dotnet", "claude-opus-5-5", "high")
        {
            FallbackText = "Switched to Claude API key at codegen, 14:02 UTC: Claude subscription refused the call (quota used up)",
        });

        cut.Find("[data-testid='run-agent-fallback']").TextContent.Should()
            .Be("Switched to Claude API key at codegen, 14:02 UTC: Claude subscription refused the call (quota used up)");
        cut.Find("[data-testid='run-agent'] .v").TextContent.Should().Be("Claude dotnet · claude-opus-5-5 · effort high");
    }

    [Fact]
    public void TheAgentRow_WithoutAFallback_HasNoFallbackLine_Spec061Req5_9()
    {
        var cut = RenderAgentRow(new CodingAgent.Contracts.Ui.UiRunAgent("Claude dotnet", "claude-opus-5-5", "high"));

        cut.FindAll("[data-testid='run-agent-fallback']").Should().BeEmpty();
    }

    /// <summary>Spec 053 req 8.2: a run recorded before agent routing has no profile; its model is shown with "—".</summary>
    [Fact]
    public void TheAgentRow_OfAnOlderRun_ShowsItsModelAndADash()
    {
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        runs.Setup(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(summary, new CodingAgent.Contracts.Ui.UiRunAgent(null, "sonnet", null)));
        Services.AddSingleton(runs.Object);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("[data-testid='run-agent'] .v").TextContent.Should().Be("— · sonnet");
    }

    /// <summary>
    /// When GetRunAsync returns a summary with RunType = DecompositionAnalysis,
    /// BuildRunModelFromSummary must propagate that RunType to the PipelineRun view model
    /// so PipelineSidebar renders the "Decomposition Analysis" phase group and hides the
    /// implementation-only phase groups.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithDecompositionAnalysisSummary_SetsRunTypeOnModel()
    {
        var summary = MakeSummary(PipelineRunType.DecompositionAnalysis, PipelineStep.PostingPlan);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Positive: decomposition-analysis phase must be visible
        // TODO [WARNING]: The positive assertion verifies sidebar rendering but does not directly assert
        // model.RunType == PipelineRunType.DecompositionAnalysis. If IsHiddenForDecompositionRun is later
        // changed, tests could continue to pass even if RunType propagation were broken. Consider also
        // asserting on the run-type badge element (AC-3: "Decomp" badge) for stronger coverage of the
        // stated acceptance criterion. The Preparation phase (Created, CloningRepository, etc.) is not
        // checked for absence — it correctly remains visible for decomp runs, but is not explicitly
        // asserted here.
        Assert.NotNull(cut.Find("[data-testid='phase-decomposition-analysis']"));

        // Negative: implementation-only phases must be hidden by IsHiddenForDecompositionRun
        Assert.Empty(cut.FindAll("[data-testid='phase-analysis']"));
        Assert.Empty(cut.FindAll("[data-testid='phase-code-generation']"));
    }

    /// <summary>
    /// When GetRunAsync returns a summary with RunType = Decomposition,
    /// BuildRunModelFromSummary must propagate that RunType to the PipelineRun view model
    /// so PipelineSidebar renders the "Decomposition" phase group and hides the
    /// implementation-only phase groups.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithDecompositionSummary_SetsRunTypeOnModel()
    {
        var summary = MakeSummary(PipelineRunType.Decomposition, PipelineStep.PostingSummary);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Positive: decomposition phase must be visible
        // TODO [WARNING]: Same as above — consider also asserting on the run-type badge (AC-3) and the
        // broader phase visibility (e.g., Preparation phase remains visible for decomp runs, which is
        // correct, but is not explicitly guarded here).
        Assert.NotNull(cut.Find("[data-testid='phase-decomposition']"));

        // Negative: implementation-only phases must be hidden by IsHiddenForDecompositionRun
        Assert.Empty(cut.FindAll("[data-testid='phase-analysis']"));
        Assert.Empty(cut.FindAll("[data-testid='phase-code-generation']"));
    }

    // ── BuildRunModelFromSummary seeding tests (issue #2936) ──────────────

    /// <summary>
    /// BuildRunModelFromSummary must seed CompletedAtOffset so the Duration detail item shows a
    /// formatted duration (e.g. "4h 32m") instead of "running" for a completed run.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithCompletedSummary_DurationIsNotRunning()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2936",
            IssueTitle = "Duration test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddHours(-4).AddMinutes(-32),
            CompletedAtOffset = now,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var durationText = cut.Find(".cockpit-detail-item .v").TextContent;
        Assert.NotEqual("running", durationText);
        // Should render in the "Xh Ym" format for a ~4h32m run.
        // TODO: [WARNING] .Find(".cockpit-detail-item .v") latches onto the *first* matching element.
        // If another detail item is inserted before Duration this silently targets the wrong element.
        // Add a data-testid to the Duration item and use FindByTestId() for an unambiguous selector.
        Assert.Matches(@"\d+h \d+m", durationText);
    }

    /// <summary>
    /// BuildRunModelFromSummary must seed BrainContextLoaded and BrainKnowledgeFileCount so the
    /// SyncingBrainRepoPreRun step shows "N knowledge files loaded" instead of "Brain context unavailable".
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithBrainContextLoaded_ShowsKnowledgeFileCount()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2936",
            IssueTitle = "Brain test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-5),
            CompletedAtOffset = now,
            BrainRepoUsed = true,
            BrainContextLoaded = true,
            BrainKnowledgeFileCount = 7,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var brainStepText = cut.Find("#step-SyncingBrainRepoPreRun").TextContent;
        // TODO: [WARNING] Confirm BuildRunModelFromSummary seeds BrainRepoUsed onto the model;
        // if it does not, PipelineSidebar won't render #step-SyncingBrainRepoPreRun and Find()
        // will throw — failing for the wrong reason (missing element) rather than the assertion.
        Assert.Contains("7 knowledge files loaded", brainStepText);
        Assert.DoesNotContain("Brain context unavailable", brainStepText);
    }

    /// <summary>
    /// A finished run whose pull request was merged or closed has that state as its final step. The sidebar seeds its
    /// mark with it and still shows every step of the run as completed.
    /// </summary>
    [Theory]
    [InlineData(PipelineStep.PrMerged)]
    [InlineData(PipelineStep.PrClosed)]
    public void BuildRunModelFromSummary_WithAMergedOrClosedPullRequest_ShowsAllStepsCompleted(PipelineStep finalStep)
    {
        var summary = MakeSummary(PipelineRunType.Implementation, finalStep);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var cards = cut.FindAll("[data-testid^='pipeline-step-']");
        cards.Select(c => c.GetAttribute("data-step-state")).Should().Equal(Enumerable.Repeat("completed", 15));
    }

    /// <summary>
    /// For a failed run with LastActiveStep set, BuildRunModelFromSummary must use that step as
    /// HighWaterMark so the sidebar marks the correct step as failed (not a fabricated one).
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithFailedRunAndLastActiveStep_ShowsCorrectFailureStep()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2936",
            IssueTitle = "Failure step test",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = PipelineStep.GeneratingCode,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-10),
            CompletedAtOffset = now,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // GeneratingCode must be marked as failed (it is the last persisted step).
        Assert.Contains("step-card-failed", cut.Find("#step-GeneratingCode").GetAttribute("class"));
        // ReviewingAnalysis must NOT be marked as failed — the pre-fix fabrication bug.
        // TODO: [WARNING] This negative assertion only guards ReviewingAnalysis. The pre-fix heuristic
        // could also fabricate AnalyzingCode or SyncingBrainRepoPreRun. Add negative assertions for
        // those steps, or assert that exactly one step (GeneratingCode) carries step-card-failed.
        Assert.DoesNotContain("step-card-failed", cut.Find("#step-ReviewingAnalysis").GetAttribute("class") ?? "");
    }

    /// <summary>
    /// A timed-out run that went back to an earlier step is marked at the step it was stopped in,
    /// not at the furthest step it reached.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithStoppedAtStep_MarksThatStepAsFailed()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5295",
            IssueTitle = "Stopped step test",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = PipelineStep.PreparingForPullRequest,
            StoppedAtStep = PipelineStep.ReviewingCode,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-10),
            CompletedAtOffset = now,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("#step-ReviewingCode").ClassList.Should().Contain("step-card-failed");
        cut.Find("#step-PreparingForPullRequest").ClassList.Should().NotContain("step-card-failed");
    }

    /// <summary>
    /// For a failed run with no LastActiveStep (old row), BuildRunModelFromSummary must not
    /// fabricate a failure at ReviewingAnalysis or other mid-pipeline steps.
    /// HighWaterMark is set to Created (ordinal 0) so GetLastReachedStep returns Created —
    /// the sidebar marks Created (the start) as failed, not an invented downstream step.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithFailedRunAndNoLastActiveStep_ShowsNoFabricatedFailureStep()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2936",
            IssueTitle = "No fabricated step test",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = null,  // old row: no persisted last step
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-10),
            CompletedAtOffset = now,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // With no LastActiveStep, HighWaterMark = Created, so no mid-pipeline step should be fabricated.
        // ReviewingAnalysis was the pre-fix fabrication — it must NOT be marked as failed.
        // TODO: [WARNING] These negative assertions don't confirm what IS marked. If HighWaterMark
        // falls back to Created, only the Created step should be failed. Add a positive assertion
        // that #step-Created carries step-card-failed to close this gap and prevent silent regressions.
        Assert.DoesNotContain("step-card-failed", cut.Find("#step-ReviewingAnalysis").GetAttribute("class") ?? "");
        Assert.DoesNotContain("step-card-failed", cut.Find("#step-GeneratingCode").GetAttribute("class") ?? "");
        Assert.DoesNotContain("step-card-failed", cut.Find("#step-RunningQualityGates").GetAttribute("class") ?? "");
    }

    /// <summary>Issue #4885: the file counts of a finished run come from its summary.</summary>
    [Fact]
    public void FinishedRun_ShowsTheStoredFileCounts()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "4885",
            IssueTitle = "File counts test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-10),
            CompletedAtOffset = now,
            FilesChangedCount = 7,
            LinesAdded = 200,
            LinesRemoved = 45,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("#step-GeneratingCode").TextContent.Should().Contain("Files changed: 7");
    }

    /// <summary>
    /// The stored file counts must not hide the persisted last step: a run that changed files and failed later
    /// is marked as failed at that later step, not at GeneratingCode.
    /// </summary>
    [Theory]
    [InlineData(PipelineStep.ReviewingCode)]
    [InlineData(PipelineStep.RunningQualityGates)]
    public void FinishedRun_ThatFailedAfterCodeGeneration_WithFileCounts_MarksTheLaterStep(PipelineStep lastActiveStep)
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "4885",
            IssueTitle = "Failure step with file counts test",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = lastActiveStep,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-10),
            CompletedAtOffset = now,
            FilesChangedCount = 7,
            LinesAdded = 200,
            LinesRemoved = 45,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find($"#step-{lastActiveStep}").ClassList.Should().Contain("step-card-failed");
        cut.Find("#step-GeneratingCode").ClassList.Should().Contain("step-card-completed");
    }

    /// <summary>
    /// BuildRunModelFromSummary must seed BranchName from the summary so that the PipelineSidebar
    /// renders the feature branch name in the CreatingBranch step.
    /// Issue #2947 regression: BranchName was not being seeded, leaving it null even when present.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithBranchName_SeedsBranchNameOnModel()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2947",
            IssueTitle = "Branch name seeding test",
            FinalStep = PipelineStep.Completed,
            LastActiveStep = PipelineStep.CreatingBranch,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-5),
            CompletedAtOffset = now,
            BranchName = "feature/issue-2947-branch-test",
            PullRequestUrl = "https://github.com/owner/repo/pull/123",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // The links rail must contain the PR link (PullRequestUrl is present).
        var markup = cut.Markup;
        Assert.Contains("Pull request", markup);
        // TODO: [WARNING] PullRequestUrl assertion belongs in BuildRunModelFromSummary_WithPullRequestUrlOnFailedRun_ShowsPrLinkInRail,
        // not here. This test should only verify BranchName seeding; conflating both properties
        // means a PullRequestUrl rendering regression fails with a misleading BranchName message.
        // Split into isolated tests so each failure is unambiguous. (TestQualityReviewer, issue #2947)
        Assert.Contains("https://github.com/owner/repo/pull/123", markup);

        // TODO: [WARNING] Assert.Contains on raw markup is fragile — the branch name could appear
        // anywhere (aria label, data attribute, debug dump) and still pass even if the intended
        // UI path (PipelineSidebar CreatingBranch step detail) is broken. Replace with a narrower
        // selector such as cut.Find("[data-testid='branch-name']").TextContent to pin the rendering
        // location. (TestQualityReviewer, issue #2947)
        // The branch name must be visible in the page markup (rendered by PipelineSidebar
        // inside the CreatingBranch step detail when BranchName is set on the model).
        Assert.Contains("feature/issue-2947-branch-test", markup);
    }

    /// <summary>
    /// When a run summary has PullRequestUrl set (e.g. a run that failed after PR creation),
    /// the links rail must show the PR link so operators can navigate to it.
    /// Issue #2947 regression: PullRequestUrl was already seeded but BranchName was not.
    /// This test locks in the PullRequestUrl seeding behavior.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithPullRequestUrlOnFailedRun_ShowsPrLinkInRail()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2947",
            IssueTitle = "PR link after failure test",
            FinalStep = PipelineStep.ConflictRestart,
            LastActiveStep = PipelineStep.RunningQualityGates,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = now.AddMinutes(-10),
            CompletedAtOffset = now,
            PullRequestUrl = "https://github.com/owner/repo/pull/99",
            FailureReason = "PR conflicted with main — restarting pipeline",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // The links rail must contain the PR link even for terminal non-Completed states.
        // TODO: [WARNING] Only PipelineStep.ConflictRestart is tested here. The null-preservation
        // fix in JobCompletionMapper.Apply is intended to protect all terminal paths that send
        // PullRequestUrl = null (e.g. Failed, Exhausted). A parameterised test over several
        // terminal PipelineStep values would provide broader coverage and prevent an accidentally
        // too-narrow fix (e.g. guard only on ConflictRestart) from going undetected.
        // (TestQualityReviewer, issue #2947)
        Assert.Contains("Pull request", cut.Markup);
        Assert.Contains("https://github.com/owner/repo/pull/99", cut.Markup);
    }

    /// <summary>
    /// For a completed run, both the Duration detail item and the elapsed display
    /// must reflect the real StartedAt→CompletedAt span, not a live DateTimeOffset.UtcNow-based value.
    /// </summary>
    [Fact]
    public void BuildRunModelFromSummary_WithCompletedRun_ElapsedMatchesDuration()
    {
        // Use a fixed window so the assertion is stable regardless of test execution time.
        var start = DateTimeOffset.UtcNow.AddHours(-4).AddMinutes(-32);
        var end = start.AddHours(4).AddMinutes(32);
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2936",
            IssueTitle = "Elapsed test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = start,
            CompletedAtOffset = end,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Duration detail item must show "4h 32m" (not "running").
        // TODO: [WARNING] .Find(".cockpit-detail-item .v") latches onto the *first* matching element —
        // fragile selector, same issue as BuildRunModelFromSummary_WithCompletedSummary_DurationIsNotRunning.
        // Add a data-testid to the Duration item and use FindByTestId() for an unambiguous selector.
        // TODO: [WARNING] No test covers the live-timer path (PeriodicTimer / StateHasChanged advancing
        // Elapsed on active runs). The acceptance criterion "Elapsed advances every second" has zero
        // automated coverage. Consider adding an abstraction over PeriodicTimer so bUnit tests can fake
        // tick progression and assert that the elapsed value changes.
        var durationText = cut.Find(".cockpit-detail-item .v").TextContent;
        Assert.Equal("4h 32m", durationText);
    }

    // ── Issue #2948: Output tail card ─────────────────────────────────────

    /// <summary>
    /// When a terminal run has an OutputTail in the summary, the page must render a
    /// "Agent output" card containing a pre.run-live-log element with the tail lines.
    /// </summary>
    [Fact]
    public void OutputTail_WithTerminalRunHavingOutputLines_RendersOutputCard()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "Output tail test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            OutputTail = ["first line", "second line", "third line"]
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var outputCard = cut.Find("[data-testid='output-tail-card']");
        Assert.NotNull(outputCard);
        var pre = cut.Find("pre.run-live-log");
        Assert.NotNull(pre);
        Assert.Contains("first line", pre.TextContent);
        Assert.Contains("third line", pre.TextContent);
    }

    /// <summary>
    /// When a terminal run has no OutputTail (null), the output card must not render.
    /// </summary>
    [Fact]
    public void OutputTail_WithTerminalRunHavingNoOutputTail_DoesNotRenderOutputCard()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "No output tail test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            OutputTail = null
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.Empty(cut.FindAll("[data-testid='output-tail-card']"));
        Assert.Empty(cut.FindAll("pre.run-live-log"));
    }

    // ── Issue #3588: Pod log tail card ────────────────────────────────────

    [Fact]
    public void WithPodLogTail_RendersCard()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3588",
            IssueTitle = "Pod log tail test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            PodLogTail = ["line1", "line2"]
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var card = cut.Find("[data-testid='pod-log-tail-card']");
        Assert.NotNull(card);
        Assert.Contains("line1", card.TextContent);
        Assert.Contains("line2", card.TextContent);
    }

    [Fact]
    public void WithoutPodLogTail_DoesNotRenderCard()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3588",
            IssueTitle = "No pod log test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            PodLogTail = null
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.Empty(cut.FindAll("[data-testid='pod-log-tail-card']"));
    }

    // ── Issue #2948: Re-dispatch button ──────────────────────────────────
    // TODO: [WARNING] Missing negative test: a Review or Decomposition run type with FinalStep=Failed and
    // provider IDs should NOT show the re-dispatch button (CanRedispatch gates on RunType==Implementation).
    // Without this test, broadening the run-type check would go undetected.
    // TODO: [WARNING] Missing positive test: a ConflictRestart run should show the re-dispatch button.
    // CanRedispatch includes PipelineStep.ConflictRestart but no bUnit test covers that branch.

    /// <summary>
    /// A failed Implementation run with provider IDs must show the re-dispatch button.
    /// </summary>
    [Fact]
    public void ReDispatch_FailedRun_ShowsReDispatchButton()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "Re-dispatch test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.NotEmpty(cut.FindAll("[data-testid='redispatch-btn']"));
    }

    /// <summary>
    /// A cancelled Implementation run with provider IDs must also show the re-dispatch button.
    /// </summary>
    [Fact]
    public void ReDispatch_CancelledRun_ShowsReDispatchButton()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "Cancelled re-dispatch test",
            FinalStep = PipelineStep.Cancelled,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.NotEmpty(cut.FindAll("[data-testid='redispatch-btn']"));
    }

    /// <summary>
    /// A completed run must NOT show the re-dispatch button.
    /// </summary>
    [Fact]
    public void ReDispatch_CompletedRun_HidesReDispatchButton()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "Completed run test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.Empty(cut.FindAll("[data-testid='redispatch-btn']"));
        Assert.Empty(cut.FindAll("[data-testid='redispatch-card']"));
    }

    /// <summary>
    /// A failed run with missing IssueProviderConfigId (old run, no provider IDs) must NOT
    /// show the re-dispatch button — cannot construct a valid dispatch request without them.
    /// </summary>
    [Fact]
    public void ReDispatch_FailedRunMissingProviderIds_NoReDispatchButton()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "Missing provider IDs test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = null,   // old run: no provider IDs
            RepoProviderConfigId = null,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.Empty(cut.FindAll("[data-testid='redispatch-btn']"));
        Assert.Empty(cut.FindAll("[data-testid='redispatch-card']"));
    }

    /// <summary>
    /// Clicking Re-dispatch then Confirm asks the API to queue the run again (spec 051 2.3c) and
    /// shows the message it answers.
    /// </summary>
    [Fact]
    public async Task ReDispatch_ClickConfirm_QueuesTheRunThroughTheApi_AndShowsItsMessage()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "org/repo#2948",
            IssueTitle = "Re-dispatch confirm test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        runs.Setup(r => r.RedispatchAsync(Guid.Parse(summary.RunId), It.IsAny<CancellationToken>()))
            .ReturnsAsync("⏳ Queued #org/repo#2948 — the job controller will start an agent pod for it");
        RegisterServices(summary, runs);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Click the "Re-dispatch" button to show the confirm section, then confirm
        await cut.InvokeAsync(() => cut.Find("[data-testid='redispatch-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='redispatch-confirm-btn']").Click());

        runs.Verify(r => r.RedispatchAsync(Guid.Parse(summary.RunId), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("⏳ Queued #org/repo#2948 — the job controller will start an agent pod for it",
            cut.Find("[data-testid='redispatch-success']").TextContent);
        Assert.Empty(cut.FindAll("[data-testid='redispatch-confirm-btn']"));
    }

    /// <summary>
    /// When the API refuses the re-dispatch, the page shows its reason and does not crash.
    /// </summary>
    [Fact]
    public async Task ReDispatch_ApiRefuses_ShowsTheReason()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2948",
            IssueTitle = "Dispatch failure test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        runs.Setup(r => r.RedispatchAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Issue #2948 already has queued or running work."));
        RegisterServices(summary, runs);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Click Re-dispatch → Confirm
        await cut.InvokeAsync(() => cut.Find("[data-testid='redispatch-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='redispatch-confirm-btn']").Click());

        var errorCallout = cut.Find(".summary-failure-callout");
        Assert.Contains("Re-dispatch failed", errorCallout.TextContent);
        Assert.Contains("already has queued or running work", errorCallout.TextContent);
        Assert.Empty(cut.FindAll("[data-testid='redispatch-success']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='redispatch-confirm-btn']"));
    }

    // ── Issue #2937: RunPage cancel confirmation ──────────────────────────────

    /// <summary>
    /// Helper to build a minimal active (in-flight) PipelineRunSummary for cancel tests.
    /// FinalStep = AnalyzingCode (not a terminal step) so _isLive becomes true and the sidebar's
    /// cancel button is rendered.
    /// </summary>
    private static PipelineRunSummary MakeActiveSummary(string runId)
        => new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = "2937",
            IssueTitle = "Active run cancel test",
            FinalStep = PipelineStep.AnalyzingCode,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = null,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };

    private static CodingAgent.Contracts.Ui.UiRunDetail Detail(PipelineRunSummary run) =>
        new(run, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null));

    /// <summary>One tick of the page's 15-second refresh, without waiting for the timer.</summary>
    private static Task TickAsync(IRenderedComponent<RunPage> cut) =>
        cut.InvokeAsync(() => cut.FindComponent<CodingAgent.Web.Components.Shared.AutoRefresh>().Instance.OnTick.InvokeAsync());

    /// <summary>The run of <see cref="MakeActiveSummary"/> after its end; a failed one hit the timeout.</summary>
    private static PipelineRunSummary MakeEndedSummary(string runId, PipelineStep finalStep, DateTimeOffset? completedAt) =>
        new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = "2937",
            IssueTitle = "Active run cancel test",
            FinalStep = finalStep,
            LastActiveStep = PipelineStep.GeneratingCode,
            FailureCategory = finalStep == PipelineStep.Failed ? FailureReason.Timeout : null,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = completedAt,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };

    /// <summary>
    /// On an active run, clicking "Cancel Pipeline" in the sidebar must show the confirmation
    /// prompt; CancelAsync must NOT be called until "Yes, cancel" is clicked.
    /// </summary>
    // TODO: [WARNING] This test does not assert that the original cancel-pipeline-btn is hidden
    // once the confirmation section is shown. A regression rendering both simultaneously would
    // pass this test. Consider adding: Assert.Empty(cut.FindAll("[data-testid='cancel-pipeline-btn']"))
    // after the confirmation section appears.
    [Fact]
    public void CancelRun_ClickCancelPipeline_ShowsConfirmation_NoCancelYet()
    {
        var runId = Guid.NewGuid().ToString();
        RegisterServices(MakeActiveSummary(runId));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        // The "Cancel Pipeline" button is rendered by PipelineSidebar when IsRunning=true
        cut.Find("[data-testid='cancel-pipeline-btn']").Click();

        // Confirmation section must appear; Yes/No buttons visible
        Assert.NotEmpty(cut.FindAll("[data-testid='cancel-pipeline-confirm-section']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='confirm-cancel-pipeline-btn']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='dismiss-cancel-pipeline-btn']"));

        // CancelAsync must NOT have been called yet
        _workItemActions.Verify(
            w => w.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Clicking "Yes, cancel" after the confirmation must call CancelAsync once with Cancelled.
    /// </summary>
    [Fact]
    public async Task CancelRun_ClickConfirm_CallsCancelOnce()
    {
        var runId = Guid.NewGuid().ToString();
        _workItemActions
            .Setup(w => w.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        RegisterServices(MakeActiveSummary(runId));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        // Show the confirmation
        await cut.InvokeAsync(() => cut.Find("[data-testid='cancel-pipeline-btn']").Click());

        // Confirm
        await cut.InvokeAsync(() => cut.Find("[data-testid='confirm-cancel-pipeline-btn']").Click());

        _workItemActions.Verify(
            w => w.CancelAsync(It.Is<Guid>(g => g.ToString() == runId), It.IsAny<CancellationToken>()),
            Times.Once,
            "CancelAsync must be called exactly once after confirming");
    }

    /// <summary>
    /// Clicking "No" (dismiss) must hide the confirmation and NOT call CancelAsync.
    /// </summary>
    [Fact]
    public void CancelRun_ClickDismiss_HidesConfirmation_NoCancelCalled()
    {
        var runId = Guid.NewGuid().ToString();
        RegisterServices(MakeActiveSummary(runId));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        cut.Find("[data-testid='cancel-pipeline-btn']").Click();

        // Dismiss
        cut.Find("[data-testid='dismiss-cancel-pipeline-btn']").Click();

        // Confirmation section must be gone; Cancel Pipeline button back
        Assert.Empty(cut.FindAll("[data-testid='cancel-pipeline-confirm-section']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='cancel-pipeline-btn']"));

        // CancelAsync must not have been called
        _workItemActions.Verify(
            w => w.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// When CancelAsync throws, an error callout must be rendered on the RunPage.
    /// </summary>
    [Fact]
    public async Task CancelRun_CancelFails_ShowsErrorCallout()
    {
        var runId = Guid.NewGuid().ToString();
        _workItemActions
            .Setup(w => w.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException("503 Service Unavailable"));
        RegisterServices(MakeActiveSummary(runId));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await cut.InvokeAsync(() => cut.Find("[data-testid='cancel-pipeline-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='confirm-cancel-pipeline-btn']").Click());

        // Error callout must be visible
        var callout = cut.Find("[data-testid='cancel-error-callout']");
        Assert.NotNull(callout);
        Assert.Contains("Cancel failed", callout.TextContent);
        Assert.Contains("503 Service Unavailable", callout.TextContent);
    }

    /// <summary>
    /// A failed cancel leaves a warning in the log that names the run, so the browser console shows
    /// which run the failure belongs to.
    /// </summary>
    [Fact]
    public async Task CancelRun_CancelFails_LogsAWarningNamingTheRun()
    {
        var runId = Guid.NewGuid().ToString();
        _workItemActions
            .Setup(w => w.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new System.Net.Http.HttpRequestException("503 Service Unavailable"));
        RegisterServices(MakeActiveSummary(runId));
        var logger = new CapturingLogger<RunPage>();
        Services.AddSingleton<ILogger<RunPage>>(logger);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        await cut.InvokeAsync(() => cut.Find("[data-testid='cancel-pipeline-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='confirm-cancel-pipeline-btn']").Click());

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("failed to cancel run"))
            .Which.RunId.Should().Be(runId);
    }

    /// <summary>
    /// A failed re-dispatch leaves a warning in the log that names the run.
    /// </summary>
    [Fact]
    public async Task ReDispatch_ApiRefuses_LogsAWarningNamingTheRun()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "2600",
            IssueTitle = "Re-dispatch log test",
            FinalStep = PipelineStep.Failed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        runs.Setup(r => r.RedispatchAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Issue #2600 already has queued or running work."));
        RegisterServices(summary, runs);
        var logger = new CapturingLogger<RunPage>();
        Services.AddSingleton<ILogger<RunPage>>(logger);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));
        await cut.InvokeAsync(() => cut.Find("[data-testid='redispatch-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='redispatch-confirm-btn']").Click());

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("failed to re-dispatch run"))
            .Which.RunId.Should().Be(summary.RunId);
    }

    // ── Issue #4986: one assertion per call site of the shared text helpers ────

    [Fact]
    public void RunHeader_ShowsTheFirst12CharactersOfTheRunIdWithEllipsis()
    {
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find(".cockpit-page-sub.mono").TextContent.Should().Be($"run {summary.RunId[..12]}…");
    }

    [Fact]
    public void Duration_OfALiveRun_CountsUpToNow()
    {
        var runId = Guid.NewGuid().ToString();
        RegisterServices(MakeActiveSummary(runId));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        cut.FindAll(".cockpit-detail-item")
            .Single(el => el.QuerySelector(".k")?.TextContent.Trim() == "Duration")
            .QuerySelector(".v")!.TextContent.Should().MatchRegex(@"^5m \d+s$");
    }

    /// <summary>A logger that keeps each entry's level, rendered message and RunId value.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message, string? RunId)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var runId = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.FirstOrDefault(p => p.Key == "RunId").Value?.ToString()
                : null;
            Entries.Enqueue((logLevel, formatter(state, exception), runId));
        }
    }

    // ── Issue #5055: the high-water mark follows the step order of the run type ──

    /// <summary>A run with a brain, live until <paramref name="completedAt"/> is set.</summary>
    private static PipelineRunSummary MakeBrainRunSummary(string runId, PipelineRunType runType, PipelineStep finalStep,
        DateTimeOffset? completedAt = null, PipelineStep? lastActiveStep = null) =>
        new()
        {
            RunId = runId,
            IssueIdentifier = "5055",
            IssueTitle = "Step order test",
            FinalStep = finalStep,
            LastActiveStep = lastActiveStep,
            RunType = runType,
            BrainRepoUsed = true,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = completedAt,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };

    private static string? StepStateOf(IRenderedComponent<RunPage> cut, PipelineStep step) =>
        cut.Find($"[data-testid='pipeline-step-{step}']").GetAttribute("data-step-state");

    /// <summary>
    /// The open issues download comes after the brain sync in a triage run, so it raises the mark: a later report of
    /// the brain sync leaves the download revisited, not pending.
    /// </summary>
    [Fact]
    public async Task LiveRun_StepReport_AdvancesTheMarkInTheOrderOfTheRunType()
    {
        var runId = Guid.NewGuid().ToString();
        Action<string, PipelineStep, DateTimeOffset>? reportStep = null;
        RegisterServices(
            MakeBrainRunSummary(runId, PipelineRunType.Triage, PipelineStep.SyncingBrainRepoPreRun),
            new Mock<CodingAgent.Web.Ui.IUiRunClient>(),
            hub => hub
                .Setup(h => h.On<string, PipelineStep, DateTimeOffset>(
                    HubMethodNames.OnStepTransition, It.IsAny<Action<string, PipelineStep, DateTimeOffset>>()))
                .Callback<string, Action<string, PipelineStep, DateTimeOffset>>((_, handler) => reportStep = handler)
                .Returns(Mock.Of<IDisposable>()));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        cut.WaitForAssertion(() => Assert.NotNull(reportStep));

        await cut.InvokeAsync(() => reportStep!(runId, PipelineStep.DownloadingOpenIssues, DateTimeOffset.UtcNow));
        await cut.InvokeAsync(() => reportStep!(runId, PipelineStep.SyncingBrainRepoPreRun, DateTimeOffset.UtcNow));

        cut.WaitForAssertion(() =>
        {
            StepStateOf(cut, PipelineStep.SyncingBrainRepoPreRun).Should().Be("active");
            StepStateOf(cut, PipelineStep.DownloadingOpenIssues).Should().Be("revisited");
        });
    }

    /// <summary>The page missed the step reports: the finished run's last active step raises the mark.</summary>
    [Fact]
    public async Task LiveRun_Ended_AdvancesTheMarkToTheLastActiveStepInTheOrderOfTheRunType()
    {
        var runId = Guid.NewGuid().ToString();
        var live = MakeBrainRunSummary(runId, PipelineRunType.Triage, PipelineStep.SyncingBrainRepoPreRun);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(live, runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(live))
            .ReturnsAsync(Detail(MakeBrainRunSummary(runId, PipelineRunType.Triage, PipelineStep.Failed,
                completedAt: DateTimeOffset.UtcNow, lastActiveStep: PipelineStep.DownloadingOpenIssues)));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await TickAsync(cut);

        StepStateOf(cut, PipelineStep.DownloadingOpenIssues).Should().Be("failed");
        StepStateOf(cut, PipelineStep.SyncingBrainRepoPreRun).Should().Be("completed");
    }

    /// <summary>A run that ended waits for no baseline any more: its final step raises the mark past the wait.</summary>
    [Fact]
    public async Task LiveRun_Completed_AdvancesTheMarkToTheFinalStep()
    {
        var runId = Guid.NewGuid().ToString();
        var live = MakeBrainRunSummary(runId, PipelineRunType.Implementation, PipelineStep.AwaitingBaseline);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(live, runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(live))
            .ReturnsAsync(Detail(MakeBrainRunSummary(runId, PipelineRunType.Implementation, PipelineStep.Completed,
                completedAt: DateTimeOffset.UtcNow)));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        StepStateOf(cut, PipelineStep.AwaitingBaseline).Should().Be("active");

        await TickAsync(cut);

        cut.FindAll("[data-testid='pipeline-step-AwaitingBaseline']").Should().BeEmpty();
        StepStateOf(cut, PipelineStep.PostingAnalysis).Should().Be("completed");
    }

    // ── Issue #5167: the sidebar tells a skipped RCA review from the run's phases ──

    /// <summary>
    /// A triage run that reached its report, live until <paramref name="completedAt"/> is set. Without
    /// <paramref name="phases"/> the summary has no phase data.
    /// </summary>
    private static PipelineRunSummary MakeTriageSummary(string runId, DateTimeOffset? completedAt, params string[] phases) =>
        new()
        {
            RunId = runId,
            IssueIdentifier = "5167",
            IssueTitle = "Skipped RCA review",
            RunType = PipelineRunType.Triage,
            FinalStep = completedAt is null ? PipelineStep.ReportingRca : PipelineStep.Completed,
            LastActiveStep = PipelineStep.ReportingRca,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = completedAt,
            PhaseBreakdown = phases.Length == 0
                ? null
                : phases.ToDictionary(phase => phase, _ => new PhaseUsage(1000, 0.05m)),
        };

    [Fact]
    public void FinishedTriage_WithoutReviewPhase_ShowsNoRcaReviewStep()
    {
        var summary = MakeTriageSummary(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow, "triage");
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        StepStateOf(cut, PipelineStep.ReportingRca).Should().Be("completed");
        cut.FindAll("[data-testid='pipeline-step-ReviewingRca']").Should().BeEmpty();
        // The page's table is the only place that lists the phases: the sidebar does not repeat it.
        cut.FindAll(".phase-breakdown").Should().ContainSingle();
        cut.FindAll("#pipelineSidebar .phase-breakdown").Should().BeEmpty();
    }

    [Fact]
    public void FinishedTriage_WithReviewPhase_ShowsTheRcaReviewStep()
    {
        var summary = MakeTriageSummary(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow, "triage", "triage_review");
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        StepStateOf(cut, PipelineStep.ReviewingRca).Should().Be("completed");
    }

    /// <summary>Without phase data nothing says that the review was skipped, so the step stays.</summary>
    [Fact]
    public void FinishedTriage_WithoutPhaseData_ShowsTheRcaReviewStep()
    {
        var summary = MakeTriageSummary(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        StepStateOf(cut, PipelineStep.ReviewingRca).Should().Be("completed");
    }

    /// <summary>A live run has no phase data yet: the summary of the ended run brings it.</summary>
    [Fact]
    public async Task LiveTriage_EndingWithoutReviewPhase_RemovesTheRcaReviewStep()
    {
        var runId = Guid.NewGuid().ToString();
        var live = MakeTriageSummary(runId, completedAt: null);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(live, runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(live))
            .ReturnsAsync(Detail(MakeTriageSummary(runId, DateTimeOffset.UtcNow, "triage")));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        StepStateOf(cut, PipelineStep.ReviewingRca).Should().Be("completed");

        await TickAsync(cut);

        cut.FindAll("[data-testid='pipeline-step-ReviewingRca']").Should().BeEmpty();
    }

    /// <summary>The phases of the ended run replace those of the model; they are not merged into them.</summary>
    [Fact]
    public async Task LiveTriage_Ending_ReplacesThePhasesOfTheSidebar()
    {
        var runId = Guid.NewGuid().ToString();
        var live = MakeTriageSummary(runId, completedAt: null, "triage", "triage_review");
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(live, runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(live))
            .ReturnsAsync(Detail(MakeTriageSummary(runId, DateTimeOffset.UtcNow, "triage")));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        cut.FindComponent<PipelineSidebar>().Instance.Run.PhaseBreakdown.Keys
            .Should().BeEquivalentTo("triage", "triage_review");

        await TickAsync(cut);

        cut.FindComponent<PipelineSidebar>().Instance.Run.PhaseBreakdown.Keys.Should().Equal("triage");
    }

    // ── Issue #4824: a live run that ends without OnRunCompleted ──────────────

    /// <summary>A timeout sends no OnRunCompleted: the refresh alone must switch to the finished view.</summary>
    [Fact]
    public async Task LiveRun_EndedWithoutHubEvent_RefreshShowsTheFinishedView()
    {
        var runId = Guid.NewGuid().ToString();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runId)))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(
                MakeEndedSummary(runId, PipelineStep.Failed, DateTimeOffset.UtcNow),
                new CodingAgent.Contracts.Ui.UiRunAgent("Claude dotnet", "claude-opus-5-5", "high")));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await TickAsync(cut);

        cut.Find(".step-badge").TextContent.Trim().Should().Be("Failed");
        cut.Find("[data-testid='run-agent'] .v").TextContent.Should().Be("Claude dotnet · claude-opus-5-5 · effort high");
        cut.Find("[data-testid='diagnosis-title']").TextContent.Should().Be("The run hit the agent timeout");
        cut.FindAll("[data-testid='redispatch-btn']").Should().ContainSingle();
        cut.FindAll("[data-testid='cancel-pipeline-btn']").Should().BeEmpty();
        cut.FindAll("[data-hub-subscribed]").Should().BeEmpty("the live output card belongs to a live run");
        cut.FindComponents<CodingAgent.Web.Components.Shared.AutoRefresh>().Should().BeEmpty();
        // The active summary stood at AnalyzingCode; the page missed the later step events.
        cut.Find("#step-GeneratingCode").ClassList.Should().Contain("step-card-failed");
        cut.Find("#step-AnalyzingCode").ClassList.Should().NotContain("step-card-failed");
    }

    /// <summary>
    /// A timed-out run that went back to an earlier step sends no OnRunCompleted: the refresh must mark the
    /// step it was stopped in, not the furthest step it reached.
    /// </summary>
    [Fact]
    public async Task LiveRun_EndedWithoutHubEvent_RefreshMarksTheStepItWasStoppedIn()
    {
        var runId = Guid.NewGuid().ToString();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        var ended = new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = "2937",
            IssueTitle = "Active run cancel test",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = PipelineStep.PreparingForPullRequest,
            StoppedAtStep = PipelineStep.ReviewingCode,
            FailureCategory = FailureReason.Timeout,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runId)))
            .ReturnsAsync(Detail(ended));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await TickAsync(cut);

        cut.Find("#step-ReviewingCode").ClassList.Should().Contain("step-card-failed");
        cut.Find("#step-PreparingForPullRequest").ClassList.Should().NotContain("step-card-failed");
    }

    [Fact]
    public async Task LiveRun_StillRunning_RefreshKeepsTheLiveViewAndTheOpenCancelPrompt()
    {
        var runId = Guid.NewGuid().ToString();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        await cut.InvokeAsync(() => cut.Find("[data-testid='cancel-pipeline-btn']").Click());

        await TickAsync(cut);

        runs.Verify(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(2),
            "the page load and the refresh each read the run");
        cut.FindAll("[data-testid='cancel-pipeline-confirm-section']").Should().ContainSingle();
        cut.FindAll("[data-hub-subscribed]").Should().ContainSingle();
        cut.FindComponents<CodingAgent.Web.Components.Shared.AutoRefresh>().Should().ContainSingle();
    }

    /// <summary>
    /// Between the end of a run and its history row the API answers 404; that and a failed request
    /// must leave the live view in place for the next refresh.
    /// </summary>
    [Fact]
    public async Task LiveRun_RefreshFindsNoRunOrFails_KeepsTheLiveViewAndTriesAgain()
    {
        var runId = Guid.NewGuid().ToString();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runId)))
            .ReturnsAsync((CodingAgent.Contracts.Ui.UiRunDetail?)null)
            .ThrowsAsync(new System.Net.Http.HttpRequestException("503"))
            .ReturnsAsync(Detail(MakeEndedSummary(runId, PipelineStep.Cancelled, DateTimeOffset.UtcNow)));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await TickAsync(cut);

        cut.FindAll("[data-hub-subscribed]").Should().ContainSingle();
        cut.Markup.Should().NotContain("Run not found.");

        await TickAsync(cut);

        cut.FindAll("[data-hub-subscribed]").Should().ContainSingle();
        cut.Markup.Should().NotContain("Run not found.");

        await TickAsync(cut);

        cut.Find(".step-badge").TextContent.Trim().Should().Be("Cancelled");
    }

    /// <summary>The agent reports the terminal step before its final result: the page waits for the completion time.</summary>
    [Fact]
    public async Task LiveRun_TerminalStepWithoutCompletionTime_StaysLive()
    {
        var runId = Guid.NewGuid().ToString();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runId)))
            .ReturnsAsync(Detail(MakeEndedSummary(runId, PipelineStep.Completed, completedAt: null)));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await TickAsync(cut);

        runs.Verify(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(2),
            "the page load and the refresh each read the run");
        cut.FindAll("[data-hub-subscribed]").Should().ContainSingle();
        cut.Find(".step-badge").TextContent.Trim().Should().Be("Running");
    }

    /// <summary>A slow answer for the run the user has left must not replace the run they navigated to.</summary>
    [Fact]
    public async Task LiveRun_RefreshAnswersAfterNavigatingToAnotherRun_KeepsTheOtherRun()
    {
        var runA = Guid.NewGuid().ToString();
        var runB = Guid.NewGuid().ToString();
        var pending = new TaskCompletionSource<CodingAgent.Contracts.Ui.UiRunDetail?>();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runA), runs);
        runs.SetupSequence(c => c.GetRunAsync(Guid.Parse(runA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runA)))
            .Returns(pending.Task);
        runs.Setup(c => c.GetRunAsync(Guid.Parse(runB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runB)));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runA));
        var tick = TickAsync(cut);
        cut.Render(ps => ps.Add(p => p.RunId, runB));
        tick.IsCompleted.Should().BeFalse("the refresh of the first run is still waiting for its answer");

        pending.SetResult(Detail(MakeEndedSummary(runA, PipelineStep.Failed, DateTimeOffset.UtcNow)));
        await tick;

        cut.Find(".cockpit-page-sub.mono").TextContent.Should().Contain(runB[..12]);
        cut.Find(".step-badge").TextContent.Trim().Should().Be("Running");
        cut.FindAll("[data-hub-subscribed]").Should().ContainSingle();
    }

    /// <summary>The timer, the hub event and a cancel can read at the same time: only one of them switches the view.</summary>
    [Fact]
    public async Task LiveRun_OverlappingRefreshes_SwitchToTheFinishedViewOnce()
    {
        var runId = Guid.NewGuid().ToString();
        var pending = new TaskCompletionSource<CodingAgent.Contracts.Ui.UiRunDetail?>();
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runId)))
            .Returns(pending.Task)
            .Returns(pending.Task);
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));
        var first = TickAsync(cut);
        var second = TickAsync(cut);

        pending.SetResult(Detail(MakeEndedSummary(runId, PipelineStep.Failed, DateTimeOffset.UtcNow)));
        await Task.WhenAll(first, second);

        runs.Verify(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(3),
            "the page load and both refreshes read the run");
        runs.Verify(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once, "the failure history belongs to the switch to the finished view");
    }

    [Fact]
    public void FinishedRun_HasNoRefresh()
    {
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find(".step-badge").TextContent.Trim().Should().Be("Completed");
        cut.FindComponents<CodingAgent.Web.Components.Shared.AutoRefresh>().Should().BeEmpty();
    }

    /// <summary>A cancel sends no OnRunCompleted: the page reads the run again as soon as the cancel is done.</summary>
    [Fact]
    public async Task CancelRun_Confirmed_ShowsTheCancelledRunAtOnce()
    {
        var runId = Guid.NewGuid().ToString();
        _workItemActions
            .Setup(w => w.CancelAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var runs = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        RegisterServices(MakeActiveSummary(runId), runs);
        runs.SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detail(MakeActiveSummary(runId)))
            .ReturnsAsync(Detail(MakeEndedSummary(runId, PipelineStep.Cancelled, DateTimeOffset.UtcNow)));
        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        await cut.InvokeAsync(() => cut.Find("[data-testid='cancel-pipeline-btn']").Click());
        await cut.InvokeAsync(() => cut.Find("[data-testid='confirm-cancel-pipeline-btn']").Click());

        cut.Find(".step-badge").TextContent.Trim().Should().Be("Cancelled");
        cut.FindAll("[data-testid='cancel-pipeline-btn']").Should().BeEmpty();
    }

    // ── Terminal-like final steps ─────────────────────────────────────────

    /// <summary>
    /// Restarted, merged and closed runs are finished: the page must show their outcome badge and must
    /// not offer "Cancel Pipeline" or a live-output panel that waits forever.
    /// </summary>
    [Theory]
    [InlineData(PipelineStep.ConflictRestart, "Restarted")]
    [InlineData(PipelineStep.PrMerged, "Merged")]
    [InlineData(PipelineStep.PrClosed, "Closed")]
    public void TerminalLikeRun_ShowsOutcome_WithoutCancelOrLiveOutput(PipelineStep finalStep, string expectedBadge)
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3019",
            IssueTitle = "Terminal-like run",
            FinalStep = finalStep,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-2),
            CompletedAtOffset = DateTimeOffset.UtcNow.AddHours(-1),
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.Equal(expectedBadge, cut.Find(".cockpit-page-header .step-badge").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='cancel-pipeline-btn']"));
        Assert.DoesNotContain(cut.FindAll("h2"), h => h.TextContent.Trim() == "Live output");
    }

    /// <summary>
    /// A conflict-restarted Implementation run can be re-dispatched, and the button uses an app button
    /// style (it used the undefined .btn-primary class and rendered as a bare browser button).
    /// </summary>
    [Fact]
    public void ReDispatch_ConflictRestartRun_ShowsStyledReDispatchButton()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3019",
            IssueTitle = "Restarted run",
            FinalStep = PipelineStep.ConflictRestart,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var button = cut.Find("[data-testid='redispatch-btn']");
        Assert.Contains("btn-trigger", button.ClassList);
        button.Click();
        Assert.Contains("btn-save", cut.Find("[data-testid='redispatch-confirm-btn']").ClassList);
    }


    // ── Spec 049: run visibility and actions follow the run's project ─────────

    private const string AccessProjectP = "6f1c2a9e-0000-0000-0000-00000000000a";
    private const string AccessProjectQ = "6f1c2a9e-0000-0000-0000-00000000000b";

    private static PipelineRunSummary FailedImplementationRun(string? projectId) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "3001",
        IssueTitle = "Access test",
        FinalStep = PipelineStep.Failed,
        RunType = PipelineRunType.Implementation,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAtOffset = DateTimeOffset.UtcNow,
        IssueProviderConfigId = "ip-1",
        RepoProviderConfigId = "rp-1",
        ProjectId = projectId,
    };

    [Theory]
    [InlineData(AccessProjectQ)]
    [InlineData(null)]
    public void Access_RunOfUnreadableProject_LooksLikeAMissingRun(string? runProjectId)
    {
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.Operator)));
        var summary = FailedImplementationRun(runProjectId);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Markup.Should().Contain("Run not found.");
        cut.Markup.Should().NotContain("Access test");
    }

    [Fact]
    public void Access_ReadOnlyOnTheRunsProject_SeesTheRunWithoutRedispatch()
    {
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.ReadOnly)));
        var summary = FailedImplementationRun(AccessProjectP);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Markup.Should().Contain("Access test");
        cut.FindAll("[data-testid='redispatch-btn']").Should().BeEmpty();
    }

    [Fact]
    public void Access_OperatorOnTheRunsProject_CanRedispatch()
    {
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.Operator)));
        var summary = FailedImplementationRun(AccessProjectP);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.FindAll("[data-testid='redispatch-btn']").Should().ContainSingle();
    }

    // ── Issue #3565: consolidation run identity ────────────────────────────

    /// <summary>
    /// A completed consolidation run must show the kind chip, a human-readable title without the
    /// dedup key, a result section, and a "Consolidation page →" link.
    /// </summary>
    [Fact]
    public void ConsolidationRun_ShowsKindTitleResultAndConsolidationLink_WithoutIssueNumber()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            ConsolidationTemplateName = "my-template",
            ConsolidationTemplateId = "tpl-1",
            IssueIdentifier = "RefactoringDetection:tpl-1",
            IssueTitle = "RefactoringDetection:tpl-1",
            ConsolidationResultSummary = "Created 3 refactoring issue(s): #1, #2, #3",
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Title must be the human-readable kind+template form (not the dedup key).
        cut.Find("h1").TextContent.Should().Be("Refactoring scan · my-template");

        // The raw dedup key must not appear in the rendered markup.
        cut.Markup.Should().NotContain("#RefactoringDetection");

        // Kind chip must show the specific type.
        cut.Find("[data-testid='consolidation-type-chip']").TextContent.Should().Be("Refactoring Scan");

        // Result section must be present and contain the summary.
        cut.Find("[data-testid='consolidation-result']").TextContent.Should().Contain("Created 3 refactoring issue(s): #1, #2, #3");

        // Consolidation link must point to the internal Consolidation page.
        cut.Find("[data-testid='consolidation-page-link']").GetAttribute("href").Should().Be("consolidation");
    }

    /// <summary>
    /// When ConsolidationResultSummary is null, the result section must be absent from the page.
    /// </summary>
    [Fact]
    public void ConsolidationRun_WithoutResultSummary_HasNoResultSection()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            ConsolidationTemplateName = "my-template",
            ConsolidationTemplateId = "tpl-1",
            IssueIdentifier = "RefactoringDetection:tpl-1",
            IssueTitle = "RefactoringDetection:tpl-1",
            ConsolidationResultSummary = null,
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.FindAll("[data-testid='consolidation-result']").Should().BeEmpty();
    }

    /// <summary>
    /// A completed brain consolidation summary must render the consolidation phase in the sidebar
    /// and must not render the code-generation phase.
    /// Verifies that BuildRunModelFromSummary propagates ConsolidationType to the PipelineRun model.
    /// Issue #3566.
    /// </summary>
    [Fact]
    public void ConsolidationSummary_RendersTheKindsPhases()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.BrainConsolidation,
            IssueIdentifier = "BrainConsolidation:global",
            IssueTitle = "BrainConsolidation:global",
            FinalStep = PipelineStep.Completed,
            LastActiveStep = PipelineStep.PushingBrainChanges,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("[data-testid='phase-consolidation']").Should().NotBeNull();
        cut.FindAll("[data-testid='phase-code-generation']").Should().BeEmpty();
    }

    // ── Issue #3589: failure diagnosis card ───────────────────────────────────

    /// <summary>
    /// A failed run with ExitCodeFailure + OOMKilled must show the diagnosis card
    /// with verdict "Configuration".
    /// </summary>
    [Fact]
    public void RunPage_FailedRunWithOomKilled_ShowsDiagnosisCard()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3589",
            IssueTitle = "OOM run",
            FinalStep = PipelineStep.Failed,
            FailureCategory = FailureReason.ExitCodeFailure,
            FailureReason = "OOMKilled",
            StartedAtOffset = new DateTimeOffset(2026, 10, 1, 11, 55, 0, TimeSpan.Zero),
            CompletedAtOffset = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        };

        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        RegisterServices(summary, mockRunClient);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.NotEmpty(cut.FindAll("[data-testid='diagnosis-card']"));
        Assert.Equal("Configuration", cut.Find("[data-testid='diagnosis-verdict']").TextContent.Trim());
    }

    /// <summary>
    /// A completed run must NOT show the diagnosis card.
    /// </summary>
    [Fact]
    public void RunPage_CompletedRun_ShowsNoDiagnosisCard()
    {
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.Empty(cut.FindAll("[data-testid='diagnosis-card']"));
    }

    /// <summary>
    /// When GetRunHistoryAsync throws, the diagnosis card must still appear because
    /// the diagnoser falls back to single-run rules (OOMKilled → Configuration).
    /// </summary>
    [Fact]
    public void RunPage_FailedRun_GetRunHistoryThrows_StillShowsDiagnosisCard()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3589",
            IssueTitle = "OOM run with history error",
            FinalStep = PipelineStep.Failed,
            FailureCategory = FailureReason.ExitCodeFailure,
            FailureReason = "OOMKilled",
            StartedAtOffset = new DateTimeOffset(2026, 10, 1, 11, 55, 0, TimeSpan.Zero),
            CompletedAtOffset = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        };

        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("simulated history failure"));
        RegisterServices(summary, mockRunClient);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        Assert.NotEmpty(cut.FindAll("[data-testid='diagnosis-card']"));
        Assert.Equal("Configuration", cut.Find("[data-testid='diagnosis-verdict']").TextContent.Trim());
    }

    /// <summary>
    /// Issue #4666: a project-scoped user cannot ask for an unscoped run list (403), so the diagnosis
    /// history query must ask for the run's own project.
    /// </summary>
    [Fact]
    public void Diagnosis_ProjectScopedUser_AsksForTheRunsProject()
    {
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.ReadOnly)));
        var summary = FailedImplementationRun(AccessProjectP);
        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        RegisterServices(summary, mockRunClient);

        Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        mockRunClient.Verify(c => c.GetRunHistoryAsync(
            It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Failed && q.ProjectId == AccessProjectP),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    /// <summary>
    /// Issue #4666: a global reader keeps the unscoped query so a platform incident crosses projects.
    /// </summary>
    [Fact]
    public void Diagnosis_GlobalReader_AsksForAllProjects()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        var summary = FailedImplementationRun(AccessProjectP);
        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        RegisterServices(summary, mockRunClient);

        Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        mockRunClient.Verify(c => c.GetRunHistoryAsync(
            It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Failed && q.ProjectId == null),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce());
    }

    /// <summary>
    /// Issue #4666 (review follow-up): the live-completion reload path must also scope the diagnosis
    /// history query to the run's project for a project-scoped user.
    /// </summary>
    [Fact]
    public async Task Diagnosis_ProjectScopedUser_LiveCompletion_AsksForTheRunsProject()
    {
        Services.AddTestAccess(TestAccess.Scoped((AccessProjectP, AccessRole.ReadOnly)));
        var failed = FailedImplementationRun(AccessProjectP);
        var active = new PipelineRunSummary
        {
            RunId = failed.RunId,
            IssueIdentifier = failed.IssueIdentifier,
            IssueTitle = failed.IssueTitle,
            FinalStep = PipelineStep.AnalyzingCode,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = failed.StartedAtOffset,
            CompletedAtOffset = null,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            ProjectId = AccessProjectP,
        };
        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        Action<string, JobCompletionPayload>? completedHandler = null;
        RegisterServices(failed, mockRunClient, hub =>
        {
            hub.Setup(h => h.InvokeAsync(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            hub.Setup(h => h.On<string, JobCompletionPayload>(
                    HubMethodNames.OnRunCompleted, It.IsAny<Action<string, JobCompletionPayload>>()))
                .Callback<string, Action<string, JobCompletionPayload>>((_, handler) => completedHandler = handler)
                .Returns(Mock.Of<IDisposable>());
        });
        mockRunClient
            .SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(active, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(failed, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, failed.RunId));

        cut.WaitForAssertion(
            () =>
            {
                Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed"));
                Assert.NotNull(completedHandler);
            },
            timeout: TimeSpan.FromSeconds(5));

        await cut.InvokeAsync(() => completedHandler!(failed.RunId, new JobCompletionPayload
        {
            FinalStep = PipelineStep.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
        }));

        cut.WaitForAssertion(
            () => mockRunClient.Verify(
                c => c.GetRunHistoryAsync(
                    It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Failed && q.ProjectId == AccessProjectP),
                    It.IsAny<CancellationToken>()),
                Times.Once()),
            timeout: TimeSpan.FromSeconds(5));
        mockRunClient.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    /// <summary>
    /// Issue #4200: when RunDiagnoser produces a non-null diagnosis (e.g. OOMKilled → Configuration),
    /// the initial summary-failure-callout at line 95 of RunPage.razor must not be rendered.
    /// The diagnosis card already surfaces the failure reason, so the callout adds nothing.
    /// See also <see cref="FailureCallout_ShownWhenDiagnosisIsNull"/> for the opposite branch.
    /// </summary>
    [Fact]
    public void FailureCallout_ShownOnlyWithoutDiagnosis()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "4200",
            IssueTitle = "Failure callout suppression test",
            FinalStep = PipelineStep.Failed,
            FailureCategory = FailureReason.ExitCodeFailure,
            FailureReason = "OOMKilled",
            StartedAtOffset = new DateTimeOffset(2026, 10, 1, 11, 55, 0, TimeSpan.Zero),
            CompletedAtOffset = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        };

        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        RegisterServices(summary, mockRunClient);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Precondition: the diagnosis card is present (RunDiagnoser Rule 2 matched).
        Assert.NotEmpty(cut.FindAll("[data-testid='diagnosis-card']"));

        // The initial failure callout must be suppressed when _diagnosis is not null.
        Assert.Empty(cut.FindAll(".summary-failure-callout[role='alert']"));
    }

    /// <summary>
    /// Issue #4200 (opposite branch): a GateRejected (NeedsRefinement) run has
    /// FinalStep == Failed but RunDiagnoser.Diagnose returns null for it (early-return on GateRejected).
    /// With _diagnosis null and FailureReason non-empty, the callout must still render so the
    /// rejection reason is visible to the user.
    /// See also <see cref="FailureCallout_ShownOnlyWithoutDiagnosis"/> for the suppression branch.
    /// </summary>
    [Fact]
    public void FailureCallout_ShownWhenDiagnosisIsNull()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "4200",
            IssueTitle = "Failure callout visible test",
            FinalStep = PipelineStep.Failed,
            FailureCategory = FailureReason.GateRejected,
            FailureReason = "Analysis gate: needs refinement — issue not ready",
            StartedAtOffset = new DateTimeOffset(2026, 10, 1, 11, 55, 0, TimeSpan.Zero),
            CompletedAtOffset = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        };

        var mockRunClient = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunClient
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        RegisterServices(summary, mockRunClient);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // RunDiagnoser.Diagnose returns null for GateRejected → no diagnosis card.
        Assert.Empty(cut.FindAll("[data-testid='diagnosis-card']"));

        // With _diagnosis null and a non-empty FailureReason, the callout must render.
        var callout = cut.Find(".summary-failure-callout[role='alert']");
        Assert.Contains("needs refinement", callout.TextContent);
    }

    // ── Issue #3571: consolidation outcome display ─────────────────────────

    /// <summary>
    /// A finished refactoring scan with a RefactoringScanOutcome must render the created
    /// issues, dropped proposal, scan settings, grid counts, and the commit SHA. The plain
    /// "Result" section must be absent.
    /// </summary>
    [Fact]
    public void ScanOutcome_RendersCreatedDroppedAndSettings()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            IssueIdentifier = "RefactoringDetection:tpl-1",
            IssueTitle = "RefactoringDetection:tpl-1",
            ConsolidationTemplateName = "my-template",
            ConsolidationTemplateId = "tpl-1",
            FinalStep = PipelineStep.Completed,
            LastActiveStep = PipelineStep.CreatingRefactoringIssues,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            RefactoringScanOutcome = new RefactoringScanOutcome
            {
                ProposalCount = 3,
                AnalyzedCommitSha = "d080c437e1a2b3",
                MaxIssues = 3,
                HotspotLookbackDays = 90,
                ReviewEnabled = true,
                AutoDispatch = false,
                CreatedIssues =
                [
                    new CreatedIssueInfo { Identifier = "101", Title = "Refactor X", Url = "https://github.com/org/repo/issues/101" },
                    new CreatedIssueInfo { Identifier = "102", Title = "Fix Y", Url = "https://github.com/org/repo/issues/102", Category = "bug" },
                ],
                DroppedProposals =
                [
                    new RefactoringProposalNote { Title = "Duplicate proposal", Reason = "title of an open issue" },
                ],
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Created issues section with 2 links pointing to the correct URLs
        var createdSection = cut.Find("[data-testid='scan-created-issues']");
        var links = createdSection.QuerySelectorAll("a");
        links.Length.Should().Be(2);
        links[0].GetAttribute("href").Should().Be("https://github.com/org/repo/issues/101");
        links[1].GetAttribute("href").Should().Be("https://github.com/org/repo/issues/102");
        cut.Markup.Should().Contain("#101");
        cut.Markup.Should().Contain("#102");
        createdSection.TextContent.Should().Contain("bug");

        // Dropped proposals section with reason
        cut.Find("[data-testid='scan-dropped-proposals']").TextContent.Should().Contain("title of an open issue");

        // Scan settings
        var settingsSection = cut.Find("[data-testid='scan-settings']");
        settingsSection.TextContent.Should().Contain("Max issues 3");
        settingsSection.TextContent.Should().Contain("Hotspot lookback 90 days");

        // Grid items: "2 of 3 proposals" and truncated commit SHA "d080c437e1a2"
        cut.Markup.Should().Contain("2 of 3 proposals");
        cut.Markup.Should().Contain("d080c437e1a2");

        // Plain "Result" section must be absent when outcome is present
        cut.FindAll("[data-testid='consolidation-result']").Should().BeEmpty();
    }

    /// <summary>
    /// A failed scan with an unfiled proposal must render the unfiled proposals section
    /// with the footer note. The created-issues section must be absent.
    /// </summary>
    [Fact]
    public void ScanOutcome_WithUnfiledProposals_RendersThem()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            IssueIdentifier = "RefactoringDetection:tpl-2",
            IssueTitle = "RefactoringDetection:tpl-2",
            ConsolidationTemplateName = "my-template",
            ConsolidationTemplateId = "tpl-2",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = PipelineStep.CreatingRefactoringIssues,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            RefactoringScanOutcome = new RefactoringScanOutcome
            {
                ProposalCount = 1,
                MaxIssues = 5,
                HotspotLookbackDays = 30,
                UnfiledProposals =
                [
                    new RefactoringProposalNote { Title = "Orphaned proposal", Category = "design" },
                ],
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var unfiledSection = cut.Find("[data-testid='scan-unfiled-proposals']");
        unfiledSection.TextContent.Should().Contain("Orphaned proposal");
        unfiledSection.TextContent.Should().Contain("These proposals exist only in this run.");

        // No created-issues section when CreatedIssues is empty
        cut.FindAll("[data-testid='scan-created-issues']").Should().BeEmpty();
    }

    /// <summary>
    /// A finished brain consolidation must render the four v2 count tiles (Promoted/Appended/Retired/Missed again),
    /// the pushed commit line, and the "Brain commit ↗" chip in the links rail.
    /// Spec 054, 8B.3.
    /// </summary>
    [Fact]
    public void BrainOutcome_RendersTilesAndCommitLink()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.BrainConsolidation,
            IssueIdentifier = "BrainConsolidation:global",
            IssueTitle = "BrainConsolidation:global",
            FinalStep = PipelineStep.Completed,
            LastActiveStep = PipelineStep.PushingBrainChanges,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            BrainConsolidationOutcome = new BrainConsolidationOutcome
            {
                Promoted = 7,
                Appended = 3,
                Retired = 2,
                MissedAgain = 1,
                PushedCommitSha = "3f9b2c1d0e",
                PushedCommitUrl = "https://github.com/org/brain/commit/3f9b2c1d0e",
                PushAttempts = 2,
                BaseBranch = "main",
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // brain-changes section with v2 count tiles (brain-review-counts)
        var brainSection = cut.Find("[data-testid='brain-changes']");
        var countsDiv = cut.Find("[data-testid='brain-review-counts']");
        countsDiv.TextContent.Should().Contain("7");
        countsDiv.TextContent.Should().Contain("Promoted");
        countsDiv.TextContent.Should().Contain("3");
        countsDiv.TextContent.Should().Contain("Appended");
        countsDiv.TextContent.Should().Contain("2");
        countsDiv.TextContent.Should().Contain("Retired");
        countsDiv.TextContent.Should().Contain("1");
        countsDiv.TextContent.Should().Contain("Missed again");
        brainSection.TextContent.Should().Contain("merged onto newer brain commits (attempt 2)");
        // Pushed commit line inside the brain-changes card
        brainSection.TextContent.Should().Contain("Pushed 3f9b2c1");
        brainSection.TextContent.Should().Contain("to main");

        // Brain commit link in the links rail
        var commitLink = cut.Find("[data-testid='brain-commit-link']");
        commitLink.GetAttribute("href").Should().Be("https://github.com/org/brain/commit/3f9b2c1d0e");
        commitLink.TextContent.Should().Contain("Brain commit 3f9b2c1");
    }

    /// <summary>
    /// A consolidation run with ConsolidationResultSummary and no structured outcomes
    /// must still show the plain "Result" section.
    /// </summary>
    [Fact]
    public void ConsolidationRunWithSummaryOnly_KeepsResultSection()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.BrainConsolidation,
            IssueIdentifier = "BrainConsolidation:global",
            IssueTitle = "BrainConsolidation:global",
            FinalStep = PipelineStep.Completed,
            LastActiveStep = PipelineStep.PushingBrainChanges,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            ConsolidationResultSummary = "Consolidated 4 brain updates.",
            // No RefactoringScanOutcome, no BrainConsolidationOutcome
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("[data-testid='consolidation-result']").TextContent.Should().Contain("Consolidated 4 brain updates.");
    }

    /// <summary>
    /// Agent-supplied proposal titles must be HTML-encoded: a title containing script-injection
    /// characters must appear as entities in the markup, never as raw HTML.
    /// </summary>
    [Fact]
    public void MaliciousProposalTitle_IsEncoded()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            IssueIdentifier = "RefactoringDetection:tpl-3",
            IssueTitle = "RefactoringDetection:tpl-3",
            ConsolidationTemplateName = "my-template",
            ConsolidationTemplateId = "tpl-3",
            FinalStep = PipelineStep.Failed,
            LastActiveStep = PipelineStep.CreatingRefactoringIssues,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            RefactoringScanOutcome = new RefactoringScanOutcome
            {
                ProposalCount = 1,
                MaxIssues = 5,
                HotspotLookbackDays = 30,
                UnfiledProposals =
                [
                    new RefactoringProposalNote { Title = "<img src=x onerror=alert(1)>" },
                ],
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Markup.Should().Contain("&lt;img");
        cut.Markup.Should().NotContain("<img src=x");
    }

    // ── Issue #3823: MCP & web tools block and Tools column ───────────────

    [Fact]
    public void RunToolsBlock_RendersRowPerServerWithCallsAndFailures()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3823",
            IssueTitle = "MCP tools test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            McpServers = ["sonarqube"],
            PhaseBreakdown = new Dictionary<string, PhaseUsage>
            {
                ["analysis"] = new PhaseUsage(1000, 0.05m) with
                {
                    ToolCalls = new Dictionary<string, McpCallCounts>
                    {
                        ["sonarqube/get_issues"] = new McpCallCounts { Calls = 10, FailedOther = 2 },
                    },
                },
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var block = cut.Find("[data-testid='run-tools']");
        var row = cut.Find("[data-testid='run-tools-server-sonarqube']");
        row.TextContent.Should().Contain("10 call(s)");
        row.TextContent.Should().Contain("2 failed");
        // The failure span's title should contain the breakdown
        var failureSpan = row.QuerySelector("[title]");
        failureSpan.Should().NotBeNull();
        failureSpan!.GetAttribute("title").Should().Contain("other 2");
        // Tools line appears below the call count
        block.TextContent.Should().Contain("get_issues ×10");
    }

    [Fact]
    public void RunToolsBlock_RendersNotCalledForConfiguredServerWithZeroCalls()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3823",
            IssueTitle = "MCP not called test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            McpServers = ["grafana"],
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var row = cut.Find("[data-testid='run-tools-server-grafana']");
        row.TextContent.Should().Contain("not called");
        cut.FindAll("[data-testid='run-tools-unavailable-grafana']").Should().BeEmpty();
    }

    [Fact]
    public void RunToolsBlock_PutsASpaceAfterTheServerName()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3823",
            IssueTitle = "MCP spacing test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            McpServers = ["grafana", "sonarqube"],
            PhaseBreakdown = new Dictionary<string, PhaseUsage>
            {
                ["analysis"] = new PhaseUsage(0, null) with
                {
                    ToolCalls = new Dictionary<string, McpCallCounts>
                    {
                        ["sonarqube/get_issues"] = new McpCallCounts { Calls = 3 },
                    },
                    UnavailableMcpServers = new Dictionary<string, string>
                    {
                        ["sonarqube"] = "needs-auth",
                    },
                },
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find("[data-testid='run-tools-server-grafana']").TextContent
            .Should().MatchRegex(@"grafana\s+not called");
        // A server with calls that is also unavailable: the chip must not run into "call(s)".
        cut.Find("[data-testid='run-tools-server-sonarqube']").TextContent
            .Should().MatchRegex(@"sonarqube\s+3 call\(s\)\s+unavailable");
    }

    [Fact]
    public void RunToolsBlock_RendersUnavailableChip()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3823",
            IssueTitle = "MCP unavailable test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            McpServers = ["sonarqube"],
            PhaseBreakdown = new Dictionary<string, PhaseUsage>
            {
                ["analysis"] = new PhaseUsage(0, null) with
                {
                    UnavailableMcpServers = new Dictionary<string, string>
                    {
                        ["sonarqube"] = "needs-auth",
                    },
                },
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var chip = cut.Find("[data-testid='run-tools-unavailable-sonarqube']");
        chip.TextContent.Should().Contain("unavailable (needs-auth)");
        chip.GetAttribute("class").Should().Contain("cockpit-chip");
    }

    [Fact]
    public void RunToolsBlock_AbsentForOldRunWithNullMcpServersAndNoToolCalls()
    {
        // MakeSummary produces McpServers = null and PhaseBreakdown = null — an old run
        var summary = MakeSummary(PipelineRunType.Implementation, PipelineStep.Completed);
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.FindAll("[data-testid='run-tools']").Should().BeEmpty();
    }

    [Fact]
    public void PhaseBreakdownTable_HasToolsColumnAndShowsDashWhenNoToolCalls()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3823",
            IssueTitle = "Phase tools column test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            PhaseBreakdown = new Dictionary<string, PhaseUsage>
            {
                ["analysis"] = new PhaseUsage(1000, 0.05m),
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Expand the collapsible
        cut.Find(".phase-breakdown-header").Click();

        var thead = cut.Find(".monitoring-table thead");
        thead.TextContent.Should().Contain("Tools");
        // Row shows "—" when there are no tool calls
        var tbody = cut.Find(".monitoring-table tbody");
        tbody.TextContent.Should().Contain("—");
    }

    [Fact]
    public void PhaseBreakdownTable_ToolsColumnShowsSummaryWhenCallsPresent()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3823",
            IssueTitle = "Phase tools summary test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            PhaseBreakdown = new Dictionary<string, PhaseUsage>
            {
                ["analysis"] = new PhaseUsage(1000, 0.05m) with
                {
                    ToolCalls = new Dictionary<string, McpCallCounts>
                    {
                        ["sonarqube/get_issues"] = new McpCallCounts { Calls = 20 },
                        ["web/search"] = new McpCallCounts { Calls = 2 },
                    },
                },
            },
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.Find(".phase-breakdown-header").Click();

        var tbody = cut.Find(".monitoring-table tbody");
        tbody.TextContent.Should().Contain("sonarqube 20");
        tbody.TextContent.Should().Contain("web 2");
    }

    // ── Context peak ──────────────────────────────────────────────────────────

    private static PipelineRunSummary MakeContextSummary(Dictionary<string, PhaseUsage> phases) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "4263",
        IssueTitle = "Context peak test",
        FinalStep = PipelineStep.Completed,
        RunType = PipelineRunType.Implementation,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAtOffset = DateTimeOffset.UtcNow,
        PhaseBreakdown = phases,
    };

    [Fact]
    public void PhaseBreakdownTable_WhenAPhaseReportsItsContext_ShouldShowAContextColumn()
    {
        var summary = MakeContextSummary(new Dictionary<string, PhaseUsage>
        {
            ["analysis"] = new PhaseUsage(1000, 0.05m) { PeakContextTokens = 142_000, ContextWindowTokens = 200_000 },
            ["review"] = new PhaseUsage(500, 0.01m),
        });
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));
        cut.Find(".phase-breakdown-header").Click();

        cut.Find(".monitoring-table thead").TextContent.Should().Contain("Peak context");
        var rows = cut.FindAll(".monitoring-table tbody tr");
        rows[0].TextContent.Should().Contain("142.0K / 200.0K (71%)");
        rows[1].QuerySelector("[data-testid='phase-context']")!.TextContent.Trim().Should().Be("—");
    }

    [Fact]
    public void PhaseBreakdownTable_WhenNoPhaseReportsContext_ShouldHaveNoContextColumn()
    {
        var summary = MakeContextSummary(new Dictionary<string, PhaseUsage>
        {
            ["analysis"] = new PhaseUsage(1000, 0.05m),
        });
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));
        cut.Find(".phase-breakdown-header").Click();

        cut.Find(".monitoring-table thead").TextContent.Should().NotContain("Peak context");
        cut.FindAll("[data-testid='run-context']").Should().BeEmpty();
    }

    [Fact]
    public void RunDetails_WhenPhasesReportContext_ShouldShowTheFullestPhase()
    {
        var summary = MakeContextSummary(new Dictionary<string, PhaseUsage>
        {
            ["analysis"] = new PhaseUsage(1000, 0.05m) { PeakContextTokens = 60_000, ContextWindowTokens = 200_000 },
            ["code_review"] = new PhaseUsage(1000, 0.05m) { PeakContextTokens = 180_000, ContextWindowTokens = 200_000 },
        });
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var item = cut.Find("[data-testid='run-context']");
        item.QuerySelector(".k")!.TextContent.Should().Be("Peak context");
        item.QuerySelector(".v")!.TextContent.Should().Be("180.0K / 200.0K (90%)");
        item.TextContent.Should().Contain(PhaseNameFormatter.HumanizePhase("code_review"));
    }

    // ── Issue #3856: cost figure with token breakdown ─────────────────────────

    /// <summary>
    /// A run with cost, tokens and cache tokens must render one "run-usage" detail item
    /// showing the cost figure, a breakdown line containing "Cache read", and no items
    /// labelled "Tokens" or "Cache tokens".
    /// </summary>
    [Fact]
    public void RunPage_WithCostAndCacheTokens_ShowsOneCostItemWithBreakdown()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "3856",
            IssueTitle = "Cost breakdown test",
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            TotalCost = 17.36m,
            TotalTokens = 229_452,
            CacheReadTokens = 32_180_429,
            PhaseBreakdown = new Dictionary<string, PhaseUsage>
            {
                ["analysis"] = new PhaseUsage(229_452, 17.36m) { BillingMode = AgentBillingModes.Api },
            },
            InitiatedBy = "manual",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        // Exactly one run-usage item.
        var usageItems = cut.FindAll("[data-testid='run-usage']");
        usageItems.Should().ContainSingle();

        // The value cell starts with "$" (cost figure).
        usageItems[0].QuerySelector(".v")!.TextContent.Trim().Should().StartWith("$");

        // The breakdown line is visible and contains "Cache read".
        var breakdownLine = cut.Find("[data-testid='run-usage-breakdown']");
        breakdownLine.TextContent.Should().Contain("Cache read");

        // No detail item labelled "Tokens" or "Cache tokens".
        var detailLabels = cut.FindAll(".cockpit-detail-item .k").Select(e => e.TextContent.Trim()).ToList();
        detailLabels.Should().NotContain("Tokens");
        detailLabels.Should().NotContain("Cache tokens");
    }

    // ── Issue #5233 — pipeline on the run detail grid ──────────────────────

    [Fact]
    public void DetailGrid_ShowsThePipelineAndItsProject()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5233",
            IssueTitle = "Pipeline detail test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip",
            ProjectName = "Beta",
        };
        RegisterServices(summary);
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, "Alpha", "ip", "rp"));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var item = cut.Find("[data-testid='run-pipeline']");
        item.QuerySelector(".k")!.TextContent.Trim().Should().Be("Pipeline");
        item.QuerySelector(".v")!.TextContent.Should().Contain("alpha-api");
        item.QuerySelector(".pipeline-cell-project")!.TextContent.Should().Be("Beta");
        var labels = cut.FindAll(".cockpit-detail-item .k").Select(e => e.TextContent.Trim()).ToList();
        labels[0].Should().Be("Duration");
        labels.IndexOf("Pipeline").Should().Be(labels.IndexOf("Initiated by") + 1);
    }

    [Fact]
    public void DetailGrid_WithoutPipelineAndProject_HasNoPipelineItem()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5233",
            IssueTitle = "No pipeline test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.FindAll("[data-testid='run-pipeline']").Should().BeEmpty();
        cut.FindAll(".cockpit-detail-item .k").Select(e => e.TextContent.Trim())
            .Should().NotContain("Pipeline");
    }

    [Fact]
    public void DetailGrid_WithEmptyProjectNameAndNoPipeline_HasNoPipelineItem()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5233",
            IssueTitle = "Empty project test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            ProjectName = "",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        cut.FindAll("[data-testid='run-pipeline']").Should().BeEmpty();
        cut.FindAll(".cockpit-detail-item .k").Select(e => e.TextContent.Trim())
            .Should().NotContain("Pipeline");
    }

    [Fact]
    public async Task RunPage_LoadsPipelineNamesWithThePageCancellationToken()
    {
        CancellationToken? received = null;
        var config = new Mock<IUiConfigClient>();
        config.Setup(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct => received = ct)
            .ReturnsAsync(Array.Empty<UiPipelineName>());
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5233",
            IssueTitle = "Cancellation token test",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        RegisterServices(summary);
        Services.AddSingleton(new PipelineNames(config.Object, NullLogger<PipelineNames>.Instance));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        received.Should().NotBeNull();
        received!.Value.IsCancellationRequested.Should().BeFalse();
        await DisposeComponentsAsync();
        received.Value.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void DetailGrid_WithPipelineButNoRunProject_ShowsThePipelinesProject()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5233",
            IssueTitle = "Pipeline without run project",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            IssueProviderConfigId = "ip",
        };
        RegisterServices(summary);
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, "Alpha", "ip", "rp"));

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var item = cut.Find("[data-testid='run-pipeline']");
        item.QuerySelector(".v")!.TextContent.Should().Contain("alpha-api");
        item.QuerySelector(".pipeline-cell-project")!.TextContent.Should().Be("Alpha");
    }

    [Fact]
    public void DetailGrid_WithProjectButNoPipeline_ShowsTheProjectAlone()
    {
        var summary = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "5233",
            IssueTitle = "Project without pipeline",
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            ProjectName = "Gamma",
        };
        RegisterServices(summary);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));

        var item = cut.Find("[data-testid='run-pipeline']");
        item.QuerySelector(".v")!.TextContent.Trim().Should().Be("Gamma");
        item.QuerySelector(".pipeline-cell-project").Should().BeNull();
    }

    [Fact]
    public void ApplyQualityGateResult_SetsLatestReportAndAppendsHistory()
    {
        var model = new RunSidebarModel
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "4655",
        };
        var first = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "compile failed" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "not run" },
        };
        var second = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "OK" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "x" },
        };

        RunPage.ApplyQualityGateResult(model, first);
        RunPage.ApplyQualityGateResult(model, second);

        model.LatestQualityReport.Should().BeSameAs(second);
        model.QualityGateHistory.Should().Equal(first, second);
    }
}

/// <summary>
/// Tests the live connection of RunPage to the UI hub.
/// Issue #3551: hub group membership is lost on reconnect; IUiHubConnection.Reconnected
/// must be used to re-invoke SubscribeToRun so output lines keep arriving.
/// Issue #5054: the handlers of the live messages update the open run and ignore other runs.
/// </summary>
public class RunPageReconnectTests : BunitContext
{
    public RunPageReconnectTests()
    {
        Services.AddTestAccess();
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiWorkItemClient>());
    }

    // ── Shared scaffolding ────────────────────────────────────────────────

    /// <summary>
    /// Builds a mock IUiHubConnection whose State transitions to Connected after StartAsync,
    /// matching the real behaviour. Returns the mock so tests can raise Reconnected and verify
    /// InvokeAsync call counts.
    /// </summary>
    private static Mock<IUiHubConnection> MakeConnectedHubMock()
    {
        var mockHub = new Mock<IUiHubConnection>();
        var connected = false;
        mockHub.Setup(h => h.State)
            .Returns(() => connected ? HubConnectionState.Connected : HubConnectionState.Disconnected);
        mockHub.Setup(h => h.StartAsync(It.IsAny<CancellationToken>()))
            .Callback(() => connected = true)
            .Returns(Task.CompletedTask);
        mockHub.Setup(h => h.InvokeAsync(It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockHub.Setup(h => h.On<It.IsAnyType, It.IsAnyType>(It.IsAny<string>(), It.IsAny<Action<It.IsAnyType, It.IsAnyType>>()))
            .Returns(Mock.Of<IDisposable>());
        mockHub.Setup(h => h.On<It.IsAnyType, It.IsAnyType, It.IsAnyType>(It.IsAny<string>(), It.IsAny<Action<It.IsAnyType, It.IsAnyType, It.IsAnyType>>()))
            .Returns(Mock.Of<IDisposable>());
        mockHub.Setup(h => h.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return mockHub;
    }

    private Mock<CodingAgent.Web.Ui.IUiRunClient> RegisterServices(PipelineRunSummary summary, Mock<IUiHubConnection> mockHub)
    {
        var mockRunHistory = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        mockRunHistory
            .Setup(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(summary, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)));

        var mockConfigClient = new Mock<IPipelineApiConfigClient>();
        mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        Services.AddSingleton(mockHub.Object);
        Services.AddSingleton(mockRunHistory.Object);
        Services.AddSingleton(new Mock<IPipelineApiWorkItemClient>().Object);
        Services.AddSingleton(mockConfigClient.Object);
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiConfigClient>(c =>
            c.GetPipelineSettingsAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new CodingAgent.Contracts.Ui.UiPipelineSettings(3, 30))));
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiTriageClient>());
        Services.AddSingleton(new CockpitState());
        Services.AddPipelineNames();
        return mockRunHistory;
    }

    // ── Tests ─────────────────────────────────────────────────────────────

    /// <summary>
    /// After a hub Reconnected event fires, RunPage must call SubscribeToRun again with the
    /// same run ID so it rejoins the server-side group and resumes receiving live output.
    /// </summary>
    [Fact]
    public async Task RunPage_ReconnectsToRunGroup_AfterReconnectedEvent()
    {
        var runId = Guid.NewGuid().ToString();
        var mockHub = MakeConnectedHubMock();
        RegisterServices(MakeActiveSummary(runId), mockHub);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        // Wait until SubscribeLiveAsync has completed the initial SubscribeToRun round-trip
        // (data-hub-subscribed flips to "true").
        cut.WaitForAssertion(
            () => Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed")),
            timeout: TimeSpan.FromSeconds(5));

        // Simulate hub reconnect
        mockHub.Raise(m => m.Reconnected += null, "conn-2");

        // SubscribeToRun must be called a second time — once on init, once after reconnect
        cut.WaitForAssertion(
            () => mockHub.Verify(
                h => h.InvokeAsync(HubMethodNames.SubscribeToRun, runId, It.IsAny<CancellationToken>()),
                Times.Exactly(2),
                "SubscribeToRun must be called twice: once on init, once after reconnect"),
            timeout: TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Output lines received before a reconnect must not be shown twice after the server
    /// pushes the backlog again. The reconnect handler clears _liveOutput before calling
    /// SubscribeToRun so the backlog replaces rather than appends to the existing lines.
    /// </summary>
    [Fact]
    public async Task RunPage_DoesNotDuplicateOutputLines_AfterReconnect()
    {
        var runId = Guid.NewGuid().ToString();
        var mockHub = MakeConnectedHubMock();

        // Capture the OnOutputLines handler so we can simulate server pushes directly.
        Action<string, IReadOnlyList<string>>? capturedOutputHandler = null;
        mockHub
            .Setup(h => h.On<string, IReadOnlyList<string>>(
                HubMethodNames.OnOutputLines, It.IsAny<Action<string, IReadOnlyList<string>>>()))
            .Callback<string, Action<string, IReadOnlyList<string>>>((_, handler) => capturedOutputHandler = handler)
            .Returns(Mock.Of<IDisposable>());

        RegisterServices(MakeActiveSummary(runId), mockHub);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        // Wait for subscription to complete and the captured handler to be set
        cut.WaitForAssertion(
            () =>
            {
                Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed"));
                Assert.NotNull(capturedOutputHandler);
            },
            timeout: TimeSpan.FromSeconds(5));

        // Push initial lines (simulating the server's initial backlog)
        await cut.InvokeAsync(() => capturedOutputHandler!(runId, ["line-a", "line-b"]));
        cut.WaitForAssertion(
            () => Assert.Contains("line-a", cut.Find("pre.run-live-log").TextContent),
            timeout: TimeSpan.FromSeconds(5));

        // Simulate reconnect — the handler must clear _liveOutput and re-call SubscribeToRun
        mockHub.Raise(m => m.Reconnected += null, "conn-2");

        // Push the same lines again as the backlog after reconnect
        cut.WaitForAssertion(
            () => mockHub.Verify(
                h => h.InvokeAsync(HubMethodNames.SubscribeToRun, runId, It.IsAny<CancellationToken>()),
                Times.Exactly(2)),
            timeout: TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(() => capturedOutputHandler!(runId, ["line-a", "line-b"]));

        // Assert each line appears exactly once — no duplication
        cut.WaitForAssertion(() =>
        {
            var text = cut.Find("pre.run-live-log").TextContent;
            var countLineA = text.Split("line-a").Length - 1;
            var countLineB = text.Split("line-b").Length - 1;
            Assert.Equal(1, countLineA);
            Assert.Equal(1, countLineB);
        }, timeout: TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// New output keeps the log at its newest line through the followLogTail script. The log must not
    /// get the keyboard focus: the browser scrolls a focused element into view, which moved the whole page.
    /// </summary>
    [Fact]
    public async Task RunPage_NewOutput_FollowsTheLog_WithoutFocusingIt()
    {
        JSInterop.SetupVoid("followLogTail", _ => true).SetVoidResult();
        var runId = Guid.NewGuid().ToString();
        var mockHub = MakeConnectedHubMock();

        Action<string, IReadOnlyList<string>>? capturedOutputHandler = null;
        mockHub
            .Setup(h => h.On<string, IReadOnlyList<string>>(
                HubMethodNames.OnOutputLines, It.IsAny<Action<string, IReadOnlyList<string>>>()))
            .Callback<string, Action<string, IReadOnlyList<string>>>((_, handler) => capturedOutputHandler = handler)
            .Returns(Mock.Of<IDisposable>());

        RegisterServices(MakeActiveSummary(runId), mockHub);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        cut.WaitForAssertion(
            () =>
            {
                Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed"));
                Assert.NotNull(capturedOutputHandler);
            },
            timeout: TimeSpan.FromSeconds(5));

        await cut.InvokeAsync(() => capturedOutputHandler!(runId, ["line-a", "line-b"]));
        cut.WaitForAssertion(
            () =>
            {
                var text = cut.Find("pre.run-live-log").TextContent;
                Assert.Contains("line-a", text);
                Assert.Contains("line-b", text);
            },
            timeout: TimeSpan.FromSeconds(5));

        Assert.Multiple(
            () => Assert.NotEmpty(JSInterop.Invocations["followLogTail"]),
            () => Assert.Empty(JSInterop.Invocations["Blazor._internal.domWrapper.focus"]));
    }

    /// <summary>
    /// Once a run completes (_isLive = false), raising Reconnected must not call SubscribeToRun
    /// again — there is nothing left to receive for a finished run.
    /// </summary>
    [Fact]
    public async Task RunPage_DoesNotResubscribeAfterCompletion()
    {
        var runId = Guid.NewGuid().ToString();
        var mockHub = MakeConnectedHubMock();

        // Capture the OnRunCompleted handler so we can simulate completion.
        Action<string, JobCompletionPayload>? capturedCompletedHandler = null;
        mockHub
            .Setup(h => h.On<string, JobCompletionPayload>(
                HubMethodNames.OnRunCompleted, It.IsAny<Action<string, JobCompletionPayload>>()))
            .Callback<string, Action<string, JobCompletionPayload>>((_, handler) => capturedCompletedHandler = handler)
            .Returns(Mock.Of<IDisposable>());

        // ReloadCompletedRunAsync calls GetRunAsync again; return a terminal summary.
        var activeSummary = MakeActiveSummary(runId);
        var completedSummary = new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = activeSummary.IssueIdentifier,
            IssueTitle = activeSummary.IssueTitle,
            FinalStep = PipelineStep.Completed,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = activeSummary.StartedAtOffset,
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        var mockRunHistory = new Mock<CodingAgent.Web.Ui.IUiRunClient>();
        // First call returns the active summary (page load); subsequent calls return completed.
        mockRunHistory
            .SetupSequence(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(activeSummary, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(completedSummary, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)));

        var mockConfigClient = new Mock<IPipelineApiConfigClient>();
        mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        Services.AddSingleton(mockHub.Object);
        Services.AddSingleton(mockRunHistory.Object);
        Services.AddSingleton(new Mock<IPipelineApiWorkItemClient>().Object);
        Services.AddSingleton(mockConfigClient.Object);
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiConfigClient>(c =>
            c.GetPipelineSettingsAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new CodingAgent.Contracts.Ui.UiPipelineSettings(3, 30))));
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiTriageClient>());
        Services.AddSingleton(new CockpitState());
        Services.AddPipelineNames();

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        // Wait for initial subscription
        cut.WaitForAssertion(
            () =>
            {
                Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed"));
                Assert.NotNull(capturedCompletedHandler);
            },
            timeout: TimeSpan.FromSeconds(5));

        // Simulate the run completing — sets _isLive = false
        await cut.InvokeAsync(() => capturedCompletedHandler!(runId, new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        }));

        // Wait for the page to transition to completed state (live output card gone)
        cut.WaitForAssertion(
            () => Assert.Empty(cut.FindAll("[data-hub-subscribed]")),
            timeout: TimeSpan.FromSeconds(5));

        // Now raise Reconnected — the guard must prevent a second SubscribeToRun call
        mockHub.Raise(m => m.Reconnected += null, "conn-2");

        // Brief wait then verify call count is still 1 (only the initial subscribe)
        await Task.Delay(200);
        mockHub.Verify(
            h => h.InvokeAsync(HubMethodNames.SubscribeToRun, runId, It.IsAny<CancellationToken>()),
            Times.Once,
            "SubscribeToRun must not be called again after run completion");
    }

    /// <summary>
    /// After DisposeAsync, raising Reconnected must not trigger a second SubscribeToRun call —
    /// the handler must have been detached from HubConnection.Reconnected.
    /// </summary>
    [Fact]
    public async Task RunPage_RemovesReconnectedHandlerOnDispose()
    {
        var runId = Guid.NewGuid().ToString();
        var mockHub = MakeConnectedHubMock();
        RegisterServices(MakeActiveSummary(runId), mockHub);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, runId));

        // Wait for initial subscription
        cut.WaitForAssertion(
            () => Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed")),
            timeout: TimeSpan.FromSeconds(5));

        // Dispose the component
        await cut.Instance.DisposeAsync();

        // Raise Reconnected after disposal — must not invoke SubscribeToRun again
        mockHub.Raise(m => m.Reconnected += null, "conn-2");

        await Task.Delay(200);
        mockHub.Verify(
            h => h.InvokeAsync(HubMethodNames.SubscribeToRun, runId, It.IsAny<CancellationToken>()),
            Times.Once,
            "SubscribeToRun must not be called after the component is disposed");
    }

    // ── Live messages ─────────────────────────────────────────────────────

    /// <summary>
    /// A step message moves the current step and raises the high-water mark. Environment setup has a higher enum value
    /// than the code generation step but runs before it, so arriving late it must not become the mark.
    /// </summary>
    [Fact]
    public async Task RunPage_StepMessage_MovesTheCurrentStep_AndKeepsTheFurthestStepReached()
    {
        var runId = Guid.NewGuid().ToString();
        var (cut, hub, _) = OpenLiveRun(MakeActiveSummary(runId));
        var model = SidebarModel(cut);

        await cut.InvokeAsync(() => hub.Step(Guid.NewGuid().ToString(), PipelineStep.RunningQualityGates, DateTimeOffset.UtcNow));

        model.CurrentStep.Should().Be(PipelineStep.AnalyzingCode);
        model.HighWaterMark.Should().Be(PipelineStep.AnalyzingCode);
        HeaderStep(cut).Should().Be("at Analyzing Code");

        await cut.InvokeAsync(() => hub.Step(runId, PipelineStep.GeneratingCode, DateTimeOffset.UtcNow));

        model.CurrentStep.Should().Be(PipelineStep.GeneratingCode);
        model.HighWaterMark.Should().Be(PipelineStep.GeneratingCode);
        HeaderStep(cut).Should().Be("at Generating Code");
        cut.Find("#step-GeneratingCode").ClassList.Should().Contain("step-card-active");

        await cut.InvokeAsync(() => hub.Step(runId, PipelineStep.RunningEnvironmentSetup, DateTimeOffset.UtcNow));

        model.CurrentStep.Should().Be(PipelineStep.RunningEnvironmentSetup);
        model.HighWaterMark.Should().Be(PipelineStep.GeneratingCode);
        HeaderStep(cut).Should().Be("at Environment Setup");
        cut.Find("#step-GeneratingCode").ClassList.Should().Contain("step-card-revisited");
    }

    /// <summary>
    /// A snapshot fills the sidebar model and keeps the known start time when it has none. The next snapshot (sent again
    /// after a reconnect) replaces the gate history instead of adding to it.
    /// </summary>
    [Fact]
    public async Task RunPage_SnapshotMessage_FillsTheSidebar_AndTheNextOneReplacesTheGateHistory()
    {
        var runId = Guid.NewGuid().ToString();
        var summary = MakeActiveSummary(runId);
        var (cut, hub, _) = OpenLiveRun(summary);
        var model = SidebarModel(cut);
        var first = MakeSnapshot();

        await cut.InvokeAsync(() => hub.Snapshot(Guid.NewGuid().ToString(), first));

        model.CurrentStep.Should().Be(PipelineStep.AnalyzingCode);
        model.HighWaterMark.Should().Be(PipelineStep.AnalyzingCode);
        model.BranchName.Should().BeNull();
        model.PullRequestUrl.Should().BeNull();
        model.CodeReviewCriticalCount.Should().Be(0);
        model.QualityGateHistory.Should().BeEmpty();
        HeaderStep(cut).Should().Be("at Analyzing Code");

        await cut.InvokeAsync(() => hub.Snapshot(runId, first));

        // Every field the page takes over, so that a dropped one fails here. The gate history is compared in order below.
        model.Should().BeEquivalentTo(first, options => options
            .Excluding(s => s.QualityGateHistory)
            .Excluding(s => s.StartedAtOffset)
            // Not on the sidebar model.
            .Excluding(s => s.BrainRepoUsed)
            .Excluding(s => s.FinalStep)
            // Fixed when the model is built, here from the run summary.
            .Excluding(s => s.RunType)
            .Excluding(s => s.IssueIdentifier)
            .Excluding(s => s.IssueTitle)
            .Excluding(s => s.BrainProviderConfigId));
        model.QualityGateHistory.Should().Equal(first.QualityGateHistory);
        model.StartedAtOffset.Should().Be(summary.StartedAtOffset);
        HeaderStep(cut).Should().Be("at Reviewing Code");

        var second = first with
        {
            QualityGateHistory = [MakeReport(compiles: true)],
            StartedAtOffset = summary.StartedAtOffset.AddMinutes(-7),
        };
        await cut.InvokeAsync(() => hub.Snapshot(runId, second));

        model.QualityGateHistory.Should().Equal(second.QualityGateHistory);
        model.StartedAtOffset.Should().Be(second.StartedAtOffset);
    }

    [Fact]
    public async Task RunPage_QualityGateMessages_AreAddedInTheOrderTheyArrive()
    {
        var runId = Guid.NewGuid().ToString();
        var (cut, hub, _) = OpenLiveRun(MakeActiveSummary(runId));
        var model = SidebarModel(cut);
        // The step card shows the gate results while its step is the current one.
        await cut.InvokeAsync(() => hub.Step(runId, PipelineStep.RunningQualityGates, DateTimeOffset.UtcNow));

        await cut.InvokeAsync(() => hub.QualityGate(Guid.NewGuid().ToString(), MakeReport(compiles: false)));

        model.LatestQualityReport.Should().BeNull();
        model.QualityGateHistory.Should().BeEmpty();
        cut.FindAll("#step-RunningQualityGates .step-detail-box").Should().BeEmpty();

        var failed = MakeReport(compiles: false);
        var passed = MakeReport(compiles: true);
        await cut.InvokeAsync(() => hub.QualityGate(runId, failed));
        await cut.InvokeAsync(() => hub.QualityGate(runId, passed));

        model.QualityGateHistory.Should().Equal(failed, passed);
        model.LatestQualityReport.Should().BeSameAs(passed);
        cut.Find("#step-RunningQualityGates .qg-header-pass").TextContent.Trim().Should().StartWith("All gates passed");
        cut.FindAll("#step-RunningQualityGates .qg-history-item").Should().ContainSingle()
            .Which.TextContent.Trim().Should().StartWith("#1: Failed");
    }

    [Fact]
    public async Task RunPage_LiveOutput_KeepsTheLast2000Lines()
    {
        JSInterop.SetupVoid("followLogTail", _ => true).SetVoidResult();
        var runId = Guid.NewGuid().ToString();
        var (cut, hub, _) = OpenLiveRun(MakeActiveSummary(runId));

        await cut.InvokeAsync(() => hub.Output(Guid.NewGuid().ToString(), ["another run"]));

        cut.FindAll("pre.run-live-log").Should().BeEmpty();

        await cut.InvokeAsync(() => hub.Output(runId, [.. Enumerable.Range(1, 2000).Select(i => $"line-{i:0000}")]));

        var atTheLimit = LiveOutputLines(cut);
        atTheLimit.Should().HaveCount(2000);
        atTheLimit[0].Should().Be("line-0001");

        await cut.InvokeAsync(() => hub.Output(runId, ["line-2001"]));

        var overTheLimit = LiveOutputLines(cut);
        overTheLimit.Should().HaveCount(2000);
        overTheLimit[0].Should().Be("line-0002");
        overTheLimit[^1].Should().Be("line-2001");
    }

    [Fact]
    public async Task RunPage_CompletionMessage_ShowsTheFinishedRun_OnlyForTheOpenRun()
    {
        var runId = Guid.NewGuid().ToString();
        var active = MakeActiveSummary(runId);
        var (cut, hub, runs) = OpenLiveRun(active);
        var finished = new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = active.IssueIdentifier,
            IssueTitle = active.IssueTitle,
            FinalStep = PipelineStep.Completed,
            RunType = active.RunType,
            StartedAtOffset = active.StartedAtOffset,
            CompletedAtOffset = DateTimeOffset.UtcNow,
        };
        runs.Setup(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Contracts.Ui.UiRunDetail(finished, new CodingAgent.Contracts.Ui.UiRunAgent(null, null, null)));
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };

        await cut.InvokeAsync(() => hub.Completed(Guid.NewGuid().ToString(), payload));

        cut.FindAll("[data-hub-subscribed]").Should().ContainSingle();
        runs.Verify(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);

        await cut.InvokeAsync(() => hub.Completed(runId, payload));

        cut.FindAll("[data-hub-subscribed]").Should().BeEmpty();
        runs.Verify(c => c.GetRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RunPage_DisposesEveryHubSubscription()
    {
        var (_, hub, _) = OpenLiveRun(MakeActiveSummary(Guid.NewGuid().ToString()));

        await DisposeComponentsAsync();

        foreach (var (method, subscription) in hub.Subscriptions)
            subscription.Verify(s => s.Dispose(), Times.Once, $"the {method} subscription must be disposed");
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    /// <summary>The handlers the page registered on the hub, and the subscription each registration returned.</summary>
    private sealed class LiveHandlers
    {
        public Action<string, IReadOnlyList<string>> Output { get; set; } = null!;
        public Action<string, PipelineStep, DateTimeOffset> Step { get; set; } = null!;
        public Action<string, RunStateSnapshot> Snapshot { get; set; } = null!;
        public Action<string, JobCompletionPayload> Completed { get; set; } = null!;
        public Action<string, QualityGateReport> QualityGate { get; set; } = null!;
        public Dictionary<string, Mock<IDisposable>> Subscriptions { get; } = [];
    }

    /// <summary>Must run after <see cref="MakeConnectedHubMock"/>: the later, specific setups win over its catch-all ones.</summary>
    private static LiveHandlers CaptureHandlers(Mock<IUiHubConnection> mockHub)
    {
        var hub = new LiveHandlers();
        Capture<string, IReadOnlyList<string>>(mockHub, hub, HubMethodNames.OnOutputLines, h => hub.Output = h);
        Capture<string, PipelineStep, DateTimeOffset>(mockHub, hub, HubMethodNames.OnStepTransition, h => hub.Step = h);
        Capture<string, RunStateSnapshot>(mockHub, hub, HubMethodNames.OnRunStateSnapshot, h => hub.Snapshot = h);
        Capture<string, JobCompletionPayload>(mockHub, hub, HubMethodNames.OnRunCompleted, h => hub.Completed = h);
        Capture<string, QualityGateReport>(mockHub, hub, HubMethodNames.OnQualityGateResult, h => hub.QualityGate = h);
        return hub;
    }

    private static void Capture<T1, T2>(
        Mock<IUiHubConnection> mockHub, LiveHandlers hub, string method, Action<Action<T1, T2>> keep)
    {
        var subscription = hub.Subscriptions[method] = new Mock<IDisposable>();
        mockHub.Setup(h => h.On(method, It.IsAny<Action<T1, T2>>()))
            .Callback<string, Action<T1, T2>>((_, handler) => keep(handler))
            .Returns(subscription.Object);
    }

    private static void Capture<T1, T2, T3>(
        Mock<IUiHubConnection> mockHub, LiveHandlers hub, string method, Action<Action<T1, T2, T3>> keep)
    {
        var subscription = hub.Subscriptions[method] = new Mock<IDisposable>();
        mockHub.Setup(h => h.On(method, It.IsAny<Action<T1, T2, T3>>()))
            .Callback<string, Action<T1, T2, T3>>((_, handler) => keep(handler))
            .Returns(subscription.Object);
    }

    /// <summary>Opens a live run and waits until the page joined its run group, so every handler is registered.</summary>
    private (IRenderedComponent<RunPage> Cut, LiveHandlers Hub, Mock<CodingAgent.Web.Ui.IUiRunClient> Runs) OpenLiveRun(
        PipelineRunSummary summary)
    {
        var mockHub = MakeConnectedHubMock();
        var hub = CaptureHandlers(mockHub);
        var runs = RegisterServices(summary, mockHub);

        var cut = Render<RunPage>(ps => ps.Add(p => p.RunId, summary.RunId));
        cut.WaitForAssertion(
            () => Assert.Equal("true", cut.Find("[data-hub-subscribed]").GetAttribute("data-hub-subscribed")),
            timeout: TimeSpan.FromSeconds(5));

        return (cut, hub, runs);
    }

    private static RunSidebarModel SidebarModel(IRenderedComponent<RunPage> cut) =>
        cut.FindComponent<PipelineSidebar>().Instance.Run;

    private static string HeaderStep(IRenderedComponent<RunPage> cut) =>
        cut.Find(".cockpit-page-header .cockpit-page-sub:not(.mono)").TextContent.Trim();

    private static string[] LiveOutputLines(IRenderedComponent<RunPage> cut) =>
        cut.Find("pre.run-live-log").TextContent.Split('\n');

    private static QualityGateReport MakeReport(bool compiles) => new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = compiles },
        Tests = new GateResult { GateName = "Tests", Passed = true },
    };

    /// <summary>
    /// A snapshot whose fields all differ from the model seeded from <see cref="MakeActiveSummary"/>. It has no start time.
    /// </summary>
    private static RunStateSnapshot MakeSnapshot() => new()
    {
        CurrentStep = PipelineStep.ReviewingCode,
        HighWaterMark = PipelineStep.RunningQualityGates,
        RetryCount = 2,
        BranchName = "feature/auto-3551",
        BaselineHealthPassed = true,
        BrainContextLoaded = true,
        BrainKnowledgeFileCount = 4,
        IssueLabels = ["bug"],
        AnalysisSkipped = true,
        AnalysisRecommendation = AnalysisGateResult.NotReady,
        FilesChangedCount = 11,
        LinesAdded = 120,
        LinesRemoved = 45,
        CodeReviewIterationsCompleted = 1,
        CodeReviewIterationInProgress = 2,
        CodeReviewIterationsTotal = 4,
        CodeReviewAgentsRun = ["correctness"],
        CodeReviewCriticalCount = 3,
        CodeReviewWarningCount = 5,
        CodeReviewSuggestionCount = 7,
        LatestQualityReport = MakeReport(compiles: true),
        QualityGateHistory = [MakeReport(compiles: false), MakeReport(compiles: true)],
        PullRequestUrl = "https://github.com/owner/repo/pull/77",
        PullRequestNumber = "77",
        IsDraftPr = true,
        BlacklistedFilesDetected = [".env"],
        OpenIssuesDownloaded = 9,
        BrainUpdatesPushed = true,
        BrainInboxFileUrl = "https://github.com/owner/brain/blob/main/inbox.md",
        BrainSkillsResult = "injected",
        DecompositionSubIssuesCreated = 6,
        DecompositionSubIssuesAttempted = 8,
        FailureReason = "quality gates failed",
        ModelName = "claude-test",
        RepositoryName = "owner/repo",
    };

    private static PipelineRunSummary MakeActiveSummary(string runId)
        => new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = "3551",
            IssueTitle = "Reconnect test run",
            FinalStep = PipelineStep.AnalyzingCode,
            RunType = PipelineRunType.Implementation,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = null,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
        };
}
