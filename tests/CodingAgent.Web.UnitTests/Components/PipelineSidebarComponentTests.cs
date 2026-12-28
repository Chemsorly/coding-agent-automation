using CodingAgent.Web.Models;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the PipelineSidebar component.
/// </summary>
// TODO: Add test assertions for remaining icon substitutions (phase state icons, step state icons for Completed/Active/Failed/Cancelled, quality gate pass/fail icons, chevron toggles) to catch misspelled icon names that would silently render empty SVGs.
public class PipelineSidebarComponentTests : BunitContext
{
    private static RunSidebarModel CreateRun(
        PipelineStep currentStep = PipelineStep.GeneratingCode,
        PipelineStep highWaterMark = PipelineStep.Created,
        PipelineRunType runType = PipelineRunType.Implementation) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentStep = currentStep,
            HighWaterMark = highWaterMark,
            RunType = runType
        };

    // --- Header ---

    [Theory]
    [InlineData(PipelineRunType.Review, "run-type-review", "search", "Review")]
    [InlineData(PipelineRunType.Rework, "run-type-impl", "hammer", "Rework")]
    public void Header_OfAPullRequestRun_ShowsItsBadgeAndThePrNumber(
        PipelineRunType runType, string badgeClass, string icon, string text)
    {
        var run = CreateRun(runType: runType);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var header = cut.Find(".sidebar-issue");
        var badge = header.QuerySelector(".run-type-badge")!;
        badge.ClassList.Should().Contain(badgeClass);
        badge.QuerySelector("svg")!.GetAttribute("data-icon").Should().Be(icon);
        badge.TextContent.Trim().Should().Be(text);
        header.TextContent.Should().Contain("PR #42").And.NotContain("Issue #");
    }

    // --- Linear progression (no retry) ---

    [Fact]
    public void LinearProgression_StepsBeforeCurrent_AreCompleted()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-completed", cut.Find("#step-Created").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-CloningRepository").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-CreatingBranch").GetAttribute("class"));
    }

    [Fact]
    public void LinearProgression_CurrentStep_IsActive()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-active", cut.Find("#step-GeneratingCode").GetAttribute("class"));
    }

    [Fact]
    public void LinearProgression_StepsAfterCurrent_ArePending()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-pending", cut.Find("#step-ReviewingCode").GetAttribute("class"));
        Assert.Contains("step-card-pending", cut.Find("#step-RunningQualityGates").GetAttribute("class"));
        Assert.Contains("step-card-pending", cut.Find("#step-FinalizingPullRequest").GetAttribute("class"));
    }

    // --- Retry scenario (HighWaterMark > CurrentStep) ---

    [Fact]
    public void RetryScenario_StepsBetweenCurrentAndHighWaterMark_AreRevisited()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-revisited", cut.Find("#step-ReviewingCode").GetAttribute("class"));
        Assert.Contains("step-card-revisited", cut.Find("#step-RunningQualityGates").GetAttribute("class"));
    }

    [Fact]
    public void RetryScenario_RevisitedSteps_ShowRevisitedIcon()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.NotNull(cut.Find("#step-ReviewingCode .step-card-icon [data-icon=\"refresh-cw\"]"));
        Assert.NotNull(cut.Find("#step-RunningQualityGates .step-card-icon [data-icon=\"refresh-cw\"]"));
    }

    [Fact]
    public void RetryScenario_RevisitedSteps_AreAutoExpanded()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        run.CodeReviewIterationsCompleted = 1;
        run.CodeReviewIterationsTotal = 1;
        run.LatestQualityReport = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "2 failed" }
        };

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Revisited steps with data should have step-card-details rendered
        Assert.NotEmpty(cut.FindAll("#step-ReviewingCode .step-card-details"));
        Assert.NotEmpty(cut.FindAll("#step-RunningQualityGates .step-card-details"));
    }

    [Fact]
    public void RetryScenario_StepsBeyondHighWaterMark_ArePending()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-pending", cut.Find("#step-FinalizingPullRequest").GetAttribute("class"));
    }

    [Fact]
    public void RetryScenario_CurrentStep_RemainsActive()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-active", cut.Find("#step-GeneratingCode").GetAttribute("class"));
    }

    [Fact]
    public void RetryScenario_StepsBeforeCurrent_AreCompleted()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-completed", cut.Find("#step-Created").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-CreatingBranch").GetAttribute("class"));
    }

    // --- Terminal states unchanged ---

    [Fact]
    public void FailedState_UsesGetLastReachedStep_NotHighWaterMark()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.RunningQualityGates);
        run.LatestQualityReport = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true },
            Tests = new GateResult { GateName = "Tests", Passed = false }
        };
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("step-card-failed", cut.Find("#step-RunningQualityGates").GetAttribute("class"));
    }

    [Fact]
    public void CompletedState_AllWorkflowSteps_AreCompleted()
    {
        var run = CreateRun(PipelineStep.Completed, PipelineStep.Completed);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("step-card-completed", cut.Find("#step-GeneratingCode").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-RunningQualityGates").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-PreparingForPullRequest").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-FinalizingPullRequest").GetAttribute("class"));
    }

    // --- GeneratingCode file counts of a finished run (#4885) ---

    [Fact]
    public void GeneratingCode_FinishedRunWithCounts_ShowsThem()
    {
        var step = RenderFinishedGeneratingCodeStep(filesChanged: 7, linesAdded: 200, linesRemoved: 45);

        step.Should().Contain("Files changed: 7").And.Contain("+200 -45");
    }

    [Fact]
    public void GeneratingCode_FinishedRunWithoutCounts_SaysNotRecorded()
    {
        var step = RenderFinishedGeneratingCodeStep(filesChanged: null, linesAdded: null, linesRemoved: null);

        step.Should().Contain("File changes: not recorded").And.NotContain("No file changes recorded");
    }

    [Fact]
    public void GeneratingCode_FinishedRunThatChangedNothing_SaysSo()
    {
        var step = RenderFinishedGeneratingCodeStep(filesChanged: 0, linesAdded: 0, linesRemoved: 0);

        step.Should().Contain("No file changes recorded").And.NotContain("File changes: not recorded");
    }

    private string RenderFinishedGeneratingCodeStep(int? filesChanged, int? linesAdded, int? linesRemoved)
    {
        var run = CreateRun(PipelineStep.Completed, PipelineStep.Completed);
        run.FilesChangedCount = filesChanged;
        run.LinesAdded = linesAdded;
        run.LinesRemoved = linesRemoved;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, false));

        return cut.Find("#step-GeneratingCode").TextContent;
    }

    // --- PreparingForPullRequest step ---

    [Fact]
    public void FailedDuringCleanup_MarksPreparingForPullRequestAsFailed()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.PreparingForPullRequest);
        run.LatestQualityReport = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true },
            Tests = new GateResult { GateName = "Tests", Passed = true }
        };
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("step-card-failed", cut.Find("#step-PreparingForPullRequest").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-RunningQualityGates").GetAttribute("class"));
    }

    [Fact]
    public void PreparingForPullRequest_ShownBetweenQualityGatesAndPullRequest()
    {
        var run = CreateRun(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("step-card-active", cut.Find("#step-PreparingForPullRequest").GetAttribute("class"));
        Assert.Contains("step-card-completed", cut.Find("#step-RunningQualityGates").GetAttribute("class"));
        Assert.Contains("step-card-pending", cut.Find("#step-FinalizingPullRequest").GetAttribute("class"));
    }

    [Fact]
    public void PreparingForPullRequest_DisplaysCorrectName()
    {
        var run = CreateRun(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("Preparing for Pull Request", cut.Find("#step-PreparingForPullRequest .step-card-name").TextContent);
    }

    // --- PreparingForPullRequest rework detail rendering ---

    [Fact]
    public void PreparingForPullRequest_ReworkRun_ActiveStep_ShowsDetailBoxWithLink()
    {
        // Exercises the RenderStepDetails fix (active step path).
        // step-card-details wrapper is always rendered for active steps; we assert on .step-detail-box
        // (inner content) and the anchor to confirm the new render fragment fires.
        var run = CreateRun(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest);
        run.PullRequestUrl = "https://github.com/org/repo/pull/47";
        run.PullRequestNumber = "47";

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Inner content div must be present
        Assert.NotNull(cut.Find("#step-PreparingForPullRequest .step-detail-box"));
        // Link must point to the PR URL
        var anchor = cut.Find("#step-PreparingForPullRequest a[href='https://github.com/org/repo/pull/47']");
        Assert.NotNull(anchor);
        Assert.Contains("View on GitHub", anchor.TextContent);
        // PR number and draft/final status must be shown
        var stepText = cut.Find("#step-PreparingForPullRequest").TextContent;
        Assert.Contains("#47", stepText);
        Assert.Contains("(final)", stepText);
    }

    [Fact]
    public void PreparingForPullRequest_FirstPassRun_ActiveStep_ShowsNoDetailBox()
    {
        // First-pass run: PullRequestUrl is null. step-card-details wrapper renders (active step),
        // but .step-detail-box must NOT be present — no inner content emitted.
        var run = CreateRun(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest);
        // PullRequestUrl is null by default

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Empty(cut.FindAll("#step-PreparingForPullRequest .step-detail-box"));
    }

    [Fact]
    public void PreparingForPullRequest_ReworkRun_CompletedStep_IsExpandable()
    {
        // Exercises the HasDetails fix (completed step path).
        // When run has moved past PreparingForPullRequest, the step must be expandable and show the detail box.
        var run = CreateRun(PipelineStep.FinalizingPullRequest, PipelineStep.FinalizingPullRequest);
        run.PullRequestUrl = "https://github.com/org/repo/pull/47";
        run.PullRequestNumber = "47";

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // PreparingForPullRequest is Completed with HasDetails=true, so isExpanded=true and step-card-details renders
        Assert.NotNull(cut.Find("#step-PreparingForPullRequest .step-detail-box"));
        Assert.NotNull(cut.Find("#step-PreparingForPullRequest a[href='https://github.com/org/repo/pull/47']"));
    }

    // --- AnalysisRecommendation badge rendering ---

    [Fact]
    public void AnalyzingCode_NotReady_ShowsNeedsRefinementBadge()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.AnalysisRecommendation = AnalysisGateResult.NotReady;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("Needs refinement", cut.Find("#step-AnalyzingCode").TextContent);
        Assert.NotNull(cut.Find("#step-AnalyzingCode [data-icon=\"alert-triangle\"]"));
    }

    [Fact]
    public void AnalyzingCode_WontDo_ShowsWontDoBadge()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.AnalysisRecommendation = AnalysisGateResult.WontDo;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("Won't do", cut.Find("#step-AnalyzingCode").TextContent);
        Assert.NotNull(cut.Find("#step-AnalyzingCode [data-icon=\"ban\"]"));
    }

    [Fact]
    public void AnalyzingCode_Ready_ShowsNoBadge()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.AnalysisRecommendation = AnalysisGateResult.Ready;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Empty(cut.FindAll("#step-AnalyzingCode [data-icon=\"alert-triangle\"]"));
        Assert.Empty(cut.FindAll("#step-AnalyzingCode [data-icon=\"ban\"]"));
    }

    [Fact]
    public void AnalyzingCode_NullRecommendation_ShowsNoBadge()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.AnalysisRecommendation = null;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Empty(cut.FindAll("#step-AnalyzingCode [data-icon=\"alert-triangle\"]"));
        Assert.Empty(cut.FindAll("#step-AnalyzingCode [data-icon=\"ban\"]"));
    }

    // --- Brain sync step rendering ---

    private static RunSidebarModel CreateBrainRun(
        PipelineStep currentStep,
        PipelineStep highWaterMark) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentStep = currentStep,
            HighWaterMark = highWaterMark,
            BrainProviderConfigId = "brain-1"
        };

    [Fact]
    public void BrainSyncPostRun_WhenActive_ShowsSyncing()
    {
        var run = CreateBrainRun(PipelineStep.SyncingBrainRepoPostRun, PipelineStep.SyncingBrainRepoPostRun);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var stepMarkup = cut.Find("#step-SyncingBrainRepoPostRun").TextContent;
        Assert.Contains("Syncing...", stepMarkup);
        Assert.Empty(cut.FindAll("#step-SyncingBrainRepoPostRun [data-icon=\"alert-triangle\"]"));
    }

    [Fact]
    public void BrainSyncPostRun_WhenCompleted_WithSuccess_ShowsFileCount()
    {
        var run = CreateBrainRun(PipelineStep.Completed, PipelineStep.Completed);
        run.BrainUpdatesPushed = true;
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("Inbox pushed", cut.Find("#step-SyncingBrainRepoPostRun").TextContent);
    }

    [Fact]
    public void BrainSyncPostRun_WhenCompleted_WithFailure_ShowsWarning()
    {
        var run = CreateBrainRun(PipelineStep.Completed, PipelineStep.Completed);
        run.BrainUpdatesPushed = false;
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("No inbox", cut.Find("#step-SyncingBrainRepoPostRun").TextContent);
    }

    [Fact]
    public void BrainSyncPreRun_WhenActive_ShowsSyncing()
    {
        var run = CreateBrainRun(PipelineStep.SyncingBrainRepoPreRun, PipelineStep.SyncingBrainRepoPreRun);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var stepMarkup = cut.Find("#step-SyncingBrainRepoPreRun").TextContent;
        Assert.Contains("Syncing...", stepMarkup);
        Assert.Empty(cut.FindAll("#step-SyncingBrainRepoPreRun [data-icon=\"alert-triangle\"]"));
    }

    [Fact]
    public void BrainSyncPreRun_WhenCompleted_WithSuccess_ShowsKnowledgeFileCount()
    {
        var run = CreateBrainRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.BrainContextLoaded = true;
        run.BrainKnowledgeFileCount = 5;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("5 knowledge files loaded", cut.Find("#step-SyncingBrainRepoPreRun").TextContent);
    }

    [Fact]
    public void BrainSyncPreRun_WhenCompleted_WithFailure_ShowsWarning()
    {
        var run = CreateBrainRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.BrainContextLoaded = false;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("Brain context unavailable", cut.Find("#step-SyncingBrainRepoPreRun").TextContent);
    }

    // --- Reflecting on Run step rendering ---

    [Fact]
    public void ReflectingOnRun_WhenActive_ShowsReflecting()
    {
        var run = CreateBrainRun(PipelineStep.ReflectingOnRun, PipelineStep.ReflectingOnRun);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Contains("Reflecting on run...", cut.Find("#step-ReflectingOnRun").TextContent);
    }

    [Fact]
    public void ReflectingOnRun_WhenCompleted_ShowsComplete()
    {
        var run = CreateBrainRun(PipelineStep.Completed, PipelineStep.Completed);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("Reflection complete", cut.Find("#step-ReflectingOnRun").TextContent);
    }

    [Fact]
    public void ReflectingOnRun_WhenNoBrainProvider_DoesNotExpand()
    {
        var run = new RunSidebarModel
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentStep = PipelineStep.Completed,
            HighWaterMark = PipelineStep.Completed,
            CompletedAtOffset = DateTimeOffset.UtcNow,
            BrainProviderConfigId = null
        };

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var stepEl = cut.Find("#step-ReflectingOnRun");
        Assert.Null(stepEl.QuerySelector(".step-card-details"));
    }

    // --- Cost Breakdown section ---

    [Fact]
    public void CostBreakdown_WhenPhaseBreakdownEmpty_NotRendered()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        // PhaseBreakdown is empty by default

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Empty(cut.FindAll(".phase-breakdown"));
    }

    [Fact]
    public void CostBreakdown_WhenPhaseBreakdownHasEntries_IsRendered()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.PhaseBreakdown.TryAdd("analysis", new PhaseUsage(5000, 0.03m));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // TODO [WARNING]: This test only asserts that the `.phase-breakdown` container element exists in the DOM.
        // It does not verify that the collapsible header displays "Cost Breakdown" text or that any phase row
        // is actually rendered inside the component. A collapsible rendered completely empty would still pass
        // this assertion. Strengthen the test to also assert on the header text content and/or that tbody
        // contains at least one row after expanding, to confirm phase data is actually displayed.
        Assert.NotEmpty(cut.FindAll(".phase-breakdown"));
    }

    [Fact]
    public void CostBreakdown_RendersPhaseRows_WithFormattedValues()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.PhaseBreakdown.TryAdd("analysis", new PhaseUsage(5000, 0.03m));
        run.PhaseBreakdown.TryAdd("codegen", new PhaseUsage(10000, 0.08m));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Expand the collapsible to make the body visible
        cut.Find(".phase-breakdown-header").Click();

        var rows = cut.FindAll(".phase-breakdown tbody tr");
        Assert.Equal(2, rows.Count);

        // Extract all text from the table rows
        var allText = cut.Find(".phase-breakdown tbody").TextContent;
        Assert.Contains("Analysis", allText);
        Assert.Contains("Codegen", allText);
        // Cost values are still visible as text in the span.
        Assert.Contains("$0.03", allText);
        Assert.Contains("$0.08", allText);
        // Token counts now appear in the title attribute of [data-testid=usage-cost] spans.
        var usageCostSpans = cut.FindAll(".phase-breakdown tbody [data-testid='usage-cost']");
        Assert.Equal(2, usageCostSpans.Count);
        // Sorted descending by cost: codegen ($0.08) first, analysis ($0.03) second.
        Assert.Contains("New tokens 10.0K", usageCostSpans[0].GetAttribute("title") ?? "");
        Assert.Contains("New tokens 5.0K", usageCostSpans[1].GetAttribute("title") ?? "");
    }

    [Fact]
    public void CostBreakdown_IsSortedByCostDescending()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.PhaseBreakdown.TryAdd("analysis", new PhaseUsage(1000, 0.01m));
        run.PhaseBreakdown.TryAdd("codegen", new PhaseUsage(8000, 0.05m));
        run.PhaseBreakdown.TryAdd("review_Correctness", new PhaseUsage(3000, 0.03m));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        cut.Find(".phase-breakdown-header").Click();

        var rows = cut.FindAll(".phase-breakdown tbody tr");
        Assert.Equal(3, rows.Count);

        // Rows should be ordered: codegen ($0.05), Review: Correctness ($0.03), analysis ($0.01)
        Assert.Contains("Codegen", rows[0].TextContent);
        Assert.Contains("Review: Correctness", rows[1].TextContent);
        Assert.Contains("Analysis", rows[2].TextContent);
    }

    [Fact]
    public void CostBreakdown_WhenCostIsNull_SortsByTokensDescendingAndShowsTokens()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.PhaseBreakdown.TryAdd("analysis", new PhaseUsage(2000, null));
        run.PhaseBreakdown.TryAdd("codegen", new PhaseUsage(8000, null));
        run.PhaseBreakdown.TryAdd("reflection", new PhaseUsage(500, null));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        cut.Find(".phase-breakdown-header").Click();

        var rows = cut.FindAll(".phase-breakdown tbody tr");
        Assert.Equal(3, rows.Count);

        // When cost is null, secondary sort is by tokens descending: codegen (8000), analysis (2000), reflection (500)
        Assert.Contains("Codegen", rows[0].TextContent);
        Assert.Contains("Analysis", rows[1].TextContent);
        Assert.Contains("Reflection", rows[2].TextContent);

        // No dollar signs (all costs are null)
        var allText = cut.Find(".phase-breakdown tbody").TextContent;
        Assert.DoesNotContain("$", allText);
        // Top row (codegen, 8000 tokens) renders as "8.0K tokens"
        Assert.Contains("8.0K tokens", allText);
    }

    [Fact]
    public void CostBreakdown_IsCollapsedByDefault_CanBeExpanded()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        run.PhaseBreakdown.TryAdd("analysis", new PhaseUsage(5000, 0.03m));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Collapsed by default — body is not in DOM
        Assert.Empty(cut.FindAll(".phase-breakdown-body"));

        // Click header to expand
        cut.Find(".phase-breakdown-header").Click();

        // Body is now in DOM
        // TODO [WARNING]: This assertion only confirms that the `.phase-breakdown-body` element exists in the DOM
        // after clicking, but does not verify that the phase row is rendered inside the body. An empty body element
        // would satisfy this assertion. Strengthen by also asserting that the expanded body contains at least one
        // `tbody tr` row, confirming that phase data is actually displayed after expansion.
        Assert.NotEmpty(cut.FindAll(".phase-breakdown-body"));
    }

    [Fact]
    public async Task CostBreakdown_ExpandedStatePreservedAcrossRerender()
    {
        var run = new RunSidebarModel
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentStep = PipelineStep.GeneratingCode,
            HighWaterMark = PipelineStep.GeneratingCode
        };
        run.PhaseBreakdown.TryAdd("analysis", new PhaseUsage(5000, 0.03m));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Expand the collapsible — this sets _costBreakdownExpanded = true on the component
        cut.Find(".phase-breakdown-header").Click();
        Assert.NotEmpty(cut.FindAll(".phase-breakdown-body"));

        // Simulate a live update: add a new phase to the same RunSidebarModel object and force re-render.
        // In production, StateHasChanged is called on the parent (RunPage.razor) which passes
        // the same RunSidebarModel reference. Here we trigger StateHasChanged directly on the component
        // via reflection (it is protected on ComponentBase).
        run.PhaseBreakdown.TryAdd("codegen", new PhaseUsage(10000, 0.08m));
        run.CurrentStep = PipelineStep.ReviewingCode;

        var stateHasChangedMethod = typeof(Microsoft.AspNetCore.Components.ComponentBase)
            // TODO [WARNING]: This uses private reflection into Blazor's ComponentBase to trigger StateHasChanged.
            // If the Blazor SDK renames, moves, or inlines this method the `!` null-forgiving operator will
            // cause a NullReferenceException rather than a clear test failure (no diagnostic pointing to this line).
            // Replace with the official bUnit API: `cut.SetParametersAndRender(p => p.Add(s => s.Run, run))`
            // to achieve the same re-render without coupling to Blazor framework internals.
            .GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await cut.InvokeAsync(() => stateHasChangedMethod.Invoke(cut.Instance, null));

        // Body should still be visible — expanded state preserved via _costBreakdownExpanded field
        Assert.NotEmpty(cut.FindAll(".phase-breakdown-body"));
        // Both phases should now be rendered
        var allText = cut.Find(".phase-breakdown tbody").TextContent;
        Assert.Contains("Analysis", allText);
        Assert.Contains("Codegen", allText);
    }

    // TODO [WARNING]: Missing test — PhaseBreakdown transitions from empty to populated during a live re-render.
    // The existing CostBreakdown_ExpandedStatePreservedAcrossRerender test starts with a pre-populated entry.
    // A test that renders PipelineSidebar with an empty PhaseBreakdown (Cost Breakdown hidden), then mutates
    // PhaseBreakdown to add an entry and triggers a re-render, should assert that the Cost Breakdown section
    // appears after the update. This covers the initial-appearance edge case for the @if guard condition.

    // TODO [WARNING]: Missing test — _costBreakdownExpanded is reset to false when Run.RunId changes.
    // OnParametersSet resets _costBreakdownExpanded when _lastRunId != Run.RunId (a new run replaces the current one).
    // Add a test that: (1) renders with run A (populated breakdown, expand it), (2) calls SetParametersAndRender
    // with run B (a different RunId), and asserts that the cost breakdown collapsible is collapsed (body absent)
    // for the new run. This verifies the reset logic in OnParametersSet.

    // ── Issue #3565: consolidation header ─────────────────────────────────

    /// <summary>
    /// A consolidation run's sidebar header must show the human-readable kind+template title
    /// instead of "Issue #…".
    /// </summary>
    [Fact]
    public void ConsolidationRun_HeaderShowsKindAndTemplate()
    {
        // RunType is init-only on RunSidebarModel — build inline; cannot use CreateRun().
        var run = new RunSidebarModel
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentStep = PipelineStep.Completed,
            HighWaterMark = PipelineStep.Created,
            RunType = PipelineRunType.Consolidation,
        };
        run.ConsolidationType = ConsolidationRunType.BrainConsolidation;
        run.ConsolidationTemplateName = "tpl";

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var headerText = cut.Find(".sidebar-issue").TextContent.Trim();
        Assert.Contains("Brain consolidation · tpl", headerText);
        Assert.DoesNotContain("Issue #", headerText);
    }

    // ── Issue #3566: consolidation step ladder ─────────────────────────────

    private static RunSidebarModel CreateConsolidationRun(
        ConsolidationRunType consolidationType,
        PipelineStep currentStep = PipelineStep.Created,
        PipelineStep highWaterMark = PipelineStep.Created) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CurrentStep = currentStep,
            HighWaterMark = highWaterMark,
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = consolidationType
        };

    [Fact]
    public void RefactoringScan_ShowsOnlyScanPhasesAndSteps()
    {
        var run = CreateConsolidationRun(ConsolidationRunType.RefactoringDetection);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        // Expected phases exist
        Assert.NotNull(cut.Find("[data-testid='phase-preparation']"));
        Assert.NotNull(cut.Find("[data-testid='phase-analysis']"));
        Assert.NotNull(cut.Find("[data-testid='phase-review']"));
        Assert.NotNull(cut.Find("[data-testid='phase-finalization']"));

        // Scan-specific steps exist
        Assert.NotNull(cut.Find("#step-DetectingFindings"));
        Assert.NotNull(cut.Find("#step-CreatingRefactoringIssues"));

        // Implementation steps must not appear
        Assert.Empty(cut.FindAll("#step-CreatingBranch"));
        Assert.Empty(cut.FindAll("#step-GeneratingCode"));
        Assert.Empty(cut.FindAll("#step-RunningQualityGates"));
        Assert.Empty(cut.FindAll("#step-ExtractingLinkedIssues"));
        Assert.Empty(cut.FindAll("#step-FinalizingPullRequest"));
    }

    [Fact]
    public void RefactoringScan_InProgress_MarksStepsBeforeCurrentCompleted()
    {
        var run = CreateConsolidationRun(
            ConsolidationRunType.RefactoringDetection,
            currentStep: PipelineStep.DetectingFindings,
            highWaterMark: PipelineStep.DetectingFindings);

        var cut = Render<PipelineSidebar>(p =>
        {
            p.Add(s => s.Run, run);
            p.Add(s => s.IsRunning, true);
        });

        Assert.Contains("step-card-completed", cut.Find("#step-ExtractingConventions").GetAttribute("class") ?? "");
        Assert.Contains("step-card-active", cut.Find("#step-DetectingFindings").GetAttribute("class") ?? "");
        Assert.Contains("step-card-pending", cut.Find("#step-AggregatingProposals").GetAttribute("class") ?? "");
    }

    [Fact]
    public void RefactoringScan_Failed_MarksLastReachedStepFailed()
    {
        var run = CreateConsolidationRun(
            ConsolidationRunType.RefactoringDetection,
            currentStep: PipelineStep.Failed,
            highWaterMark: PipelineStep.CreatingRefactoringIssues);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("step-card-failed", cut.Find("#step-CreatingRefactoringIssues").GetAttribute("class") ?? "");
        Assert.Contains("step-card-completed", cut.Find("#step-ReviewingProposals").GetAttribute("class") ?? "");
    }

    [Fact]
    public void BrainConsolidation_ShowsConsolidationPhase()
    {
        var run = CreateConsolidationRun(ConsolidationRunType.BrainConsolidation);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.NotNull(cut.Find("[data-testid='phase-consolidation']"));
        Assert.NotNull(cut.Find("#step-PushingBrainChanges"));
        Assert.Empty(cut.FindAll("#step-DetectingFindings"));
    }

    [Fact]
    public void BrainConsolidation_InProgress_MarksStepsBeforeCurrentCompleted()
    {
        var run = CreateConsolidationRun(
            ConsolidationRunType.BrainConsolidation,
            currentStep: PipelineStep.ReviewingBrainChanges,
            highWaterMark: PipelineStep.ReviewingBrainChanges);

        var cut = Render<PipelineSidebar>(p =>
        {
            p.Add(s => s.Run, run);
            p.Add(s => s.IsRunning, true);
        });

        Assert.Contains("step-card-completed", cut.Find("#step-ConsolidatingKnowledge").GetAttribute("class") ?? "");
        Assert.Contains("step-card-active", cut.Find("#step-ReviewingBrainChanges").GetAttribute("class") ?? "");
        Assert.Contains("step-card-pending", cut.Find("#step-PushingBrainChanges").GetAttribute("class") ?? "");
    }

    [Fact]
    public void ConsolidationRun_Completed_TicksOnlyItsOwnSteps()
    {
        var run = CreateConsolidationRun(
            ConsolidationRunType.RefactoringDetection,
            currentStep: PipelineStep.Completed,
            highWaterMark: PipelineStep.CreatingRefactoringIssues);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        // Every rendered step must be completed
        var stepCards = cut.FindAll("[data-testid^='pipeline-step-']");
        Assert.NotEmpty(stepCards);
        foreach (var card in stepCards)
        {
            Assert.Contains("step-card-completed", card.GetAttribute("class") ?? "",
                StringComparison.Ordinal);
        }

        // Implementation step must not be rendered
        Assert.Empty(cut.FindAll("#step-GeneratingCode"));
    }

    // ── Issue #3571: consolidation step outcome details ────────────────────

    /// <summary>
    /// A completed refactoring scan with detectors and issued/dropped proposal counts
    /// must show per-detector lines under DetectingFindings and the summary count under
    /// CreatingRefactoringIssues.
    /// </summary>
    [Fact]
    public void ScanOutcome_ShowsDetectorAndIssueDetails()
    {
        var run = CreateConsolidationRun(
            ConsolidationRunType.RefactoringDetection,
            currentStep: PipelineStep.Completed,
            highWaterMark: PipelineStep.CreatingRefactoringIssues);

        run.RefactoringScanOutcome = new RefactoringScanOutcome
        {
            Detectors =
            [
                new RefactoringDetectorOutcome { Name = "Structural debt", Succeeded = true, FindingCount = 6 },
                new RefactoringDetectorOutcome { Name = "Correctness and hygiene", Succeeded = false, FindingCount = null },
                new RefactoringDetectorOutcome { Name = "Design consistency", Succeeded = true, FindingCount = 3 },
            ],
            ProposalCount = 3,
            CreatedIssues =
            [
                new CreatedIssueInfo { Identifier = "201", Title = "Issue A", Url = "https://example.com/201" },
                new CreatedIssueInfo { Identifier = "202", Title = "Issue B", Url = "https://example.com/202" },
            ],
            DroppedProposals =
            [
                new RefactoringProposalNote { Title = "Dropped proposal", Reason = "duplicate" },
            ],
            MaxIssues = 5,
            HotspotLookbackDays = 30,
        };

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var detectingStep = cut.Find("#step-DetectingFindings");
        detectingStep.TextContent.Should().Contain("Structural debt · 6 findings");
        detectingStep.TextContent.Should().Contain("Correctness and hygiene · failed");

        var creatingStep = cut.Find("#step-CreatingRefactoringIssues");
        creatingStep.TextContent.Should().Contain("2/2 created");
        creatingStep.TextContent.Should().Contain("1 dropped by validation");
    }

    /// <summary>
    /// A completed brain consolidation with an outcome must show promoted/retired counts under
    /// ConsolidatingKnowledge and the pushed SHA with "merged onto newer commits" under
    /// PushingBrainChanges (spec 054, 8B.3).
    /// </summary>
    [Fact]
    public void BrainOutcome_ShowsPushDetails()
    {
        var run = CreateConsolidationRun(
            ConsolidationRunType.BrainConsolidation,
            currentStep: PipelineStep.Completed,
            highWaterMark: PipelineStep.PushingBrainChanges);

        run.BrainConsolidationOutcome = new BrainConsolidationOutcome
        {
            Promoted = 5,
            Retired = 3,
            PushedCommitSha = "3f9b2c1d0e",
            PushedCommitUrl = "https://github.com/org/brain/commit/3f9b2c1d0e",
            PushAttempts = 2,
            BaseBranch = "main",
        };

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        // v2: shows promoted and retired counts (spec 054 8B.3)
        cut.Find("#step-ConsolidatingKnowledge").TextContent.Should().Contain("5 promoted, 3 retired");

        var pushingStep = cut.Find("#step-PushingBrainChanges");
        pushingStep.TextContent.Should().Contain("pushed 3f9b2c1");
        pushingStep.TextContent.Should().Contain("merged onto newer commits");
    }
}

