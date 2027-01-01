using CodingAgent.Web.Models;
using Bunit;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for the phase grouping behavior in PipelineSidebar.
/// Covers phase state aggregation, expansion/collapse, counters, and edge cases.
/// </summary>
public class PipelineSidebarPhaseTests : BunitContext
{
    private static RunSidebarModel CreateRun(
        PipelineStep currentStep,
        PipelineStep highWaterMark,
        string? brainProviderConfigId = null,
        PipelineRunType runType = PipelineRunType.Implementation) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "99",
            IssueTitle = "Phase Test",
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-3),
            CurrentStep = currentStep,
            HighWaterMark = highWaterMark,
            BrainProviderConfigId = brainProviderConfigId,
            RunType = runType
        };

    // ─── Phase state aggregation ─────────────────────────────────────────

    [Fact]
    public void PhaseState_AllStepsCompleted_ShowsCompleted()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phase = cut.Find("[data-testid='phase-preparation']");
        Assert.Contains("phase-group-completed", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_OneStepActive_ShowsActive()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phase = cut.Find("[data-testid='phase-code-generation']");
        Assert.Contains("phase-group-active", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_AllStepsPending_ShowsPending()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phase = cut.Find("[data-testid='phase-finalization']");
        Assert.Contains("phase-group-pending", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_OneStepFailed_ShowsFailed()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.RunningQualityGates);
        run.LatestQualityReport = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true },
            Tests = new GateResult { GateName = "Tests", Passed = false }
        };
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var phase = cut.Find("[data-testid='phase-code-generation']");
        Assert.Contains("phase-group-failed", phase.GetAttribute("class"));
    }

    /// <summary>
    /// A conflict restart is not a failure: the phase holding the restarted step is shown as restarted
    /// (neutral), not "N/M failed" in red.
    /// </summary>
    [Fact]
    public void PhaseState_ConflictRestart_ShowsRestartedNotFailed()
    {
        var run = CreateRun(PipelineStep.ConflictRestart, PipelineStep.FinalizingPullRequest);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var phase = cut.Find("[data-testid='phase-finalization']");
        Assert.Equal("restart", phase.GetAttribute("data-phase-state"));
        Assert.Contains("restarted", phase.QuerySelector(".phase-counter")!.TextContent);
        Assert.DoesNotContain(cut.FindAll(".phase-group"), g => g.GetAttribute("data-phase-state") == "failed");
    }

    [Fact]
    public void PhaseState_RevisitedSteps_ShowsRetry()
    {
        // CurrentStep=GeneratingCode, HighWaterMark=RunningQualityGates
        // → ReviewingCode and RunningQualityGates are Revisited within Code Generation phase
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Code Generation has Active + Revisited → Active takes priority over Retry
        var phase = cut.Find("[data-testid='phase-code-generation']");
        Assert.Contains("phase-group-active", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_OnlyRevisitedSteps_WithRetryCount_ShowsRetry()
    {
        // CurrentStep=GeneratingCode, HighWaterMark=PreparingForPullRequest, RetryCount=1
        // → Finalization phase has PreparingForPullRequest=Revisited, rest=Pending
        // → With RetryCount > 0, this is a genuine retry
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.PreparingForPullRequest);
        run.RetryCount = 1;
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phase = cut.Find("[data-testid='phase-finalization']");
        Assert.Contains("phase-group-retry", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_OnlyRevisitedSteps_WithoutRetry_ShowsActive()
    {
        // CurrentStep=RunningQualityGates, HighWaterMark=PreparingForPullRequest, RetryCount=0
        // → Finalization phase has PreparingForPullRequest=Revisited, rest=Pending
        // → Without RetryCount, this is a sub-operation (final QG run), not a retry
        var run = CreateRun(PipelineStep.RunningQualityGates, PipelineStep.PreparingForPullRequest);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phase = cut.Find("[data-testid='phase-finalization']");
        Assert.Contains("phase-group-active", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_MixOfCompletedAndPending_ShowsActive()
    {
        // CurrentStep=AnalyzingCode → Analysis phase has AnalyzingCode=Active, rest=Pending
        // But Preparation phase has all completed
        var run = CreateRun(PipelineStep.PostingAnalysis, PipelineStep.PostingAnalysis);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Analysis phase: AnalyzingCode=Completed, ReviewingAnalysis=Completed, PostingAnalysis=Active
        var phase = cut.Find("[data-testid='phase-analysis']");
        Assert.Contains("phase-group-active", phase.GetAttribute("class"));
    }

    [Fact]
    public void PhaseState_CompletedRun_AllPhasesCompleted()
    {
        var run = CreateRun(PipelineStep.Completed, PipelineStep.Completed);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        Assert.Contains("phase-group-completed", cut.Find("[data-testid='phase-preparation']").GetAttribute("class"));
        Assert.Contains("phase-group-completed", cut.Find("[data-testid='phase-analysis']").GetAttribute("class"));
        Assert.Contains("phase-group-completed", cut.Find("[data-testid='phase-code-generation']").GetAttribute("class"));
        Assert.Contains("phase-group-completed", cut.Find("[data-testid='phase-finalization']").GetAttribute("class"));
    }

    // ─── Phase visibility (always expanded in horizontal layout) ─────────
    // TODO: CompletedPhase_BodyIsAlwaysVisible, PendingPhase_BodyIsAlwaysVisible,
    // ClickingPhaseHeader_DoesNotAffectBodyVisibility, and AllPhases_AlwaysHaveVisibleBody all render the
    // same fixture and assert DoesNotContain("phase-body-collapsed") on .phase-body elements — they are
    // near-duplicates. A genuine regression would produce four simultaneous failures with no additional
    // diagnostic signal. Consider consolidating into a single parameterized test to reduce maintenance overhead.

    [Fact]
    public void ActivePhase_IsExpandedByDefault()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phaseBody = cut.Find("[data-testid='phase-code-generation'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", phaseBody.GetAttribute("class"));
    }

    [Fact]
    public void CompletedPhase_BodyIsAlwaysVisible()
    {
        // Phase bodies are always shown in the horizontal layout — no collapse for completed phases.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phaseBody = cut.Find("[data-testid='phase-preparation'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", phaseBody.GetAttribute("class"));
    }

    [Fact]
    public void PendingPhase_BodyIsAlwaysVisible()
    {
        // Phase bodies are always shown in the horizontal layout — no collapse for pending phases.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phaseBody = cut.Find("[data-testid='phase-finalization'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", phaseBody.GetAttribute("class"));
    }

    [Fact]
    public void FailedPhase_IsExpandedByDefault()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.RunningQualityGates);
        run.LatestQualityReport = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true },
            Tests = new GateResult { GateName = "Tests", Passed = false }
        };
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var phaseBody = cut.Find("[data-testid='phase-code-generation'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", phaseBody.GetAttribute("class"));
    }

    [Fact]
    public void ClickingPhaseHeader_DoesNotAffectBodyVisibility()
    {
        // Phase headers have no click handler — the body is always visible regardless.
        // bUnit throws MissingEventHandlerException if we try to click a handler-less element,
        // so we verify the body visibility without dispatching a click event.
        // TODO: This test cannot detect a regression where @onclick is re-added to the phase header and
        // collapse logic is reintroduced. If click-toggle behavior returns, add a test that dispatches
        // a click and asserts the body remains visible (or that MissingEventHandlerException is NOT thrown
        // and the body is still not collapsed). Consider also asserting the header lacks an onclick attribute.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Completed phase body is visible without any interaction
        var completedBody = cut.Find("[data-testid='phase-preparation'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", completedBody.GetAttribute("class") ?? "");

        // Active phase body is visible without any interaction
        var activeBody = cut.Find("[data-testid='phase-code-generation'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", activeBody.GetAttribute("class") ?? "");

        // Pending phase body is visible without any interaction
        var pendingBody = cut.Find("[data-testid='phase-finalization'] .phase-body");
        Assert.DoesNotContain("phase-body-collapsed", pendingBody.GetAttribute("class") ?? "");
    }

    // ─── Phase counters ──────────────────────────────────────────────────

    [Fact]
    public void CompletedPhase_ShowsCorrectCounter()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // Preparation has 5 visible steps (no brain provider → SyncingBrainRepoPreRun hidden)
        var counter = cut.Find("[data-testid='phase-preparation'] .phase-counter").TextContent;
        Assert.Contains("5/5 ✓", counter);
    }

    [Fact]
    public void ActivePhase_ShowsInProgressCounter()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var counter = cut.Find("[data-testid='phase-code-generation'] .phase-counter").TextContent;
        Assert.Equal("in progress", counter);
    }

    [Fact]
    public void PendingPhase_ShowsZeroCounter()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var counter = cut.Find("[data-testid='phase-finalization'] .phase-counter").TextContent;
        Assert.StartsWith("0/", counter);
    }

    [Fact]
    public void RetryPhase_ShowsRetryCounter()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.PreparingForPullRequest);
        run.RetryCount = 1;
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var counter = cut.Find("[data-testid='phase-finalization'] .phase-counter").TextContent;
        Assert.Contains("(retry)", counter);
    }

    // ─── Dynamic step visibility ─────────────────────────────────────────

    [Fact]
    public void BrainStepsHidden_WhenNoBrainProvider_AffectsCounter()
    {
        // No brain provider → SyncingBrainRepoPreRun hidden → Preparation has 5 steps
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var counter = cut.Find("[data-testid='phase-preparation'] .phase-counter").TextContent;
        Assert.Contains("5/5", counter);
    }

    [Fact]
    public void BrainStepsVisible_WhenBrainProviderConfigured_AffectsCounter()
    {
        // Brain provider set → SyncingBrainRepoPreRun visible → Preparation has 6 steps
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode, brainProviderConfigId: "brain-1");
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var counter = cut.Find("[data-testid='phase-preparation'] .phase-counter").TextContent;
        Assert.Contains("6/6", counter);
    }

    [Fact]
    public void FinalizationPhase_WithoutBrain_HasFewerSteps()
    {
        // No brain → SyncingBrainRepoPostRun hidden → Finalization has 3 steps
        var run = CreateRun(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // TODO: Also assert phase counter text shows "0/3" for pending phase to maintain coverage of counter logic (review finding: original Assert.Contains("/3", counter) was removed)
        var steps = cut.FindAll("[data-testid='phase-finalization'] .step-card");
        Assert.Equal(3, steps.Count);
    }

    [Fact]
    public void FinalizationPhase_WithBrain_HasMoreSteps()
    {
        // Brain provider → SyncingBrainRepoPostRun visible → Finalization has 4 steps
        var run = CreateRun(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest, brainProviderConfigId: "brain-1");
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        // TODO: Also assert phase counter text shows "0/4" for pending phase to maintain coverage of counter logic (review finding: original Assert.Contains("/4", counter) was removed)
        var steps = cut.FindAll("[data-testid='phase-finalization'] .step-card");
        Assert.Equal(4, steps.Count);
    }

    [Fact]
    public void AwaitingBaseline_WhileTheRunWaits_IsShownActive()
    {
        var run = CreateRun(PipelineStep.AwaitingBaseline, PipelineStep.AwaitingBaseline);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var step = cut.Find("[data-testid='pipeline-step-AwaitingBaseline']");
        Assert.Equal("active", step.GetAttribute("data-step-state"));
        Assert.Contains("Waiting for Baseline", step.TextContent);
        Assert.Equal("completed", cut.Find("[data-testid='pipeline-step-PostingAnalysis']").GetAttribute("data-step-state"));
    }

    [Fact]
    public void AwaitingBaseline_WhileTheRunWaitsWithEarlierHighWaterMark_IsShownActive()
    {
        var run = CreateRun(PipelineStep.AwaitingBaseline, PipelineStep.PostingAnalysis);
        Assert.Equal(PipelineStep.PostingAnalysis, run.GetLastReachedStep());
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var step = cut.Find("[data-testid='pipeline-step-AwaitingBaseline']");
        Assert.Equal("active", step.GetAttribute("data-step-state"));
        Assert.Contains("Waiting for Baseline", step.TextContent);
    }

    [Fact]
    public void AwaitingBaseline_AfterTheWait_IsHidden()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Empty(cut.FindAll("[data-testid='pipeline-step-AwaitingBaseline']"));
        Assert.Single(cut.FindAll("[data-testid='pipeline-step-PostingAnalysis']"));
    }

    [Fact]
    public void AwaitingBaseline_RunFailedWhileWaiting_ShowsTheStepFailed()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.AwaitingBaseline);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, false));

        Assert.Equal("failed", cut.Find("[data-testid='pipeline-step-AwaitingBaseline']").GetAttribute("data-step-state"));
    }

    // ─── Aria-hidden attribute ───────────────────────────────────────────
    // TODO: AllPhaseBodies_HaveAriaHiddenFalse and AllPhases_AriaHiddenAlwaysFalse both assert
    // aria-hidden="false" on every .phase-body. The only difference is the fixture (in-progress vs completed run).
    // Since aria-hidden is hardcoded in the razor template (not state-driven), the second test adds no meaningful
    // coverage. Additionally, ExpandedPhaseBody_HasAriaHiddenFalse overlaps for the active-phase case.
    // Consider consolidating into a single test to reduce maintenance overhead.

    [Fact]
    public void AllPhaseBodies_HaveAriaHiddenFalse()
    {
        // All phase bodies are always visible in the horizontal layout —
        // aria-hidden="true" on visible content would be an accessibility violation.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phaseBodies = cut.FindAll(".phase-body");
        Assert.NotEmpty(phaseBodies);
        foreach (var body in phaseBodies)
            Assert.Equal("false", body.GetAttribute("aria-hidden"));
    }

    [Fact]
    public void ExpandedPhaseBody_HasAriaHiddenFalse()
    {
        // This test was previously scoped to active phases only; now all bodies are always visible.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phaseBody = cut.Find("[data-testid='phase-code-generation'] .phase-body");
        Assert.Equal("false", phaseBody.GetAttribute("aria-hidden"));
    }

    // ─── Phase data-testid and data-phase-state attributes ───────────────

    [Fact]
    public void AllFourPhases_AreRendered()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.NotNull(cut.Find("[data-testid='phase-preparation']"));
        Assert.NotNull(cut.Find("[data-testid='phase-analysis']"));
        Assert.NotNull(cut.Find("[data-testid='phase-code-generation']"));
        Assert.NotNull(cut.Find("[data-testid='phase-finalization']"));
    }

    [Fact]
    public void PhaseDataState_MatchesCssClass()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Equal("completed", cut.Find("[data-testid='phase-preparation']").GetAttribute("data-phase-state"));
        Assert.Equal("active", cut.Find("[data-testid='phase-code-generation']").GetAttribute("data-phase-state"));
        Assert.Equal("pending", cut.Find("[data-testid='phase-finalization']").GetAttribute("data-phase-state"));
    }

    // ─── Horizontal layout regression guards ─────────────────────────────

    [Fact]
    public void AllPhases_AlwaysHaveVisibleBody()
    {
        // All phase bodies must be visible regardless of phase state — completed, active, and pending.
        // TODO: This test uses the same fixture and assertions as CompletedPhase_BodyIsAlwaysVisible,
        // PendingPhase_BodyIsAlwaysVisible, and ClickingPhaseHeader_DoesNotAffectBodyVisibility —
        // they are near-duplicates. Consider consolidating into a single parameterized test or removing
        // redundant siblings to reduce maintenance overhead.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var phaseBodies = cut.FindAll(".phase-body");
        Assert.NotEmpty(phaseBodies);
        foreach (var body in phaseBodies)
            Assert.DoesNotContain("phase-body-collapsed", body.GetAttribute("class") ?? "");
    }

    [Fact]
    public void AllPhases_AriaHiddenAlwaysFalse()
    {
        // Visible content must never be aria-hidden="true". All bodies use aria-hidden="false".
        var run = CreateRun(PipelineStep.Completed, PipelineStep.Completed);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));

        var phaseBodies = cut.FindAll(".phase-body");
        Assert.NotEmpty(phaseBodies);
        foreach (var body in phaseBodies)
            Assert.Equal("false", body.GetAttribute("aria-hidden"));
    }

    [Fact]
    public void PhaseHeader_HasNoChevronElement()
    {
        // The phase-chevron span was removed with the horizontal layout — assert it stays gone.
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode);
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        var chevrons = cut.FindAll(".phase-chevron");
        Assert.Empty(chevrons);
    }

    // ─── Step states of implementation runs and ended pull requests ──────

    /// <summary>Every rendered step card with its state, in the order the sidebar renders them.</summary>
    private List<(PipelineStep Step, string State)> RenderStepStates(RunSidebarModel run)
    {
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, run.CompletedAtOffset is null));
        return cut.FindAll("[data-testid^='pipeline-step-']")
            .Select(card => (
                Enum.Parse<PipelineStep>(card.GetAttribute("data-testid")!["pipeline-step-".Length..]),
                card.GetAttribute("data-step-state")!))
            .ToList();
    }

    /// <summary>The cards of an implementation run with a brain, without "Waiting for Baseline".</summary>
    private static readonly PipelineStep[] ImplementationCards =
    [
        PipelineStep.Created,
        PipelineStep.CloningRepository,
        PipelineStep.RunningEnvironmentSetup,
        PipelineStep.SyncingBrainRepoPreRun,
        PipelineStep.CreatingBranch,
        PipelineStep.VerifyingBaseline,
        PipelineStep.AnalyzingCode,
        PipelineStep.ReviewingAnalysis,
        PipelineStep.PostingAnalysis,
        PipelineStep.GeneratingCode,
        PipelineStep.CheckingDroppedIdentifiers,
        PipelineStep.ReviewingCode,
        PipelineStep.RunningQualityGates,
        PipelineStep.PreparingForPullRequest,
        PipelineStep.FinalizingPullRequest,
        PipelineStep.ReflectingOnRun,
        PipelineStep.SyncingBrainRepoPostRun,
    ];

    /// <summary>The cards with "completed" before <paramref name="step"/>, its state, then <paramref name="rest"/>.</summary>
    private static List<(PipelineStep Step, string State)> CardsUpTo(
        IEnumerable<PipelineStep> cards, PipelineStep step, string state, string rest = "pending")
    {
        var list = cards.ToList();
        var index = list.IndexOf(step);
        Assert.True(index >= 0, $"{step} is not a card");
        return list.Select((card, i) => (card, i < index ? "completed" : i == index ? state : rest)).ToList();
    }

    [Fact]
    public void ImplementationRun_InProgress_ShowsEarlierStepsCompletedAndLaterOnesPending()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode, "brain-1");

        Assert.Equal(CardsUpTo(ImplementationCards, PipelineStep.GeneratingCode, "active"), RenderStepStates(run));
    }

    [Fact]
    public void ImplementationRun_BackInGeneratingCode_ShowsTheStepsUpToTheMarkRevisited()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates, "brain-1");

        var expected = CardsUpTo(ImplementationCards, PipelineStep.GeneratingCode, "active")
            .Select(c => c.Step is PipelineStep.CheckingDroppedIdentifiers or PipelineStep.ReviewingCode
                    or PipelineStep.RunningQualityGates
                ? (c.Step, "revisited")
                : c)
            .ToList();
        Assert.Equal(expected, RenderStepStates(run));
    }

    /// <summary>A finished run whose pull request was merged or closed has that state as step and mark.</summary>
    [Theory]
    [InlineData(PipelineStep.PrMerged, null)]
    [InlineData(PipelineStep.PrMerged, 3)]
    [InlineData(PipelineStep.PrClosed, null)]
    [InlineData(PipelineStep.PrClosed, 3)]
    public void EndedPullRequest_SeededFromTheSummary_ShowsAllStepsCompleted(PipelineStep ended, int? filesChanged)
    {
        var run = CreateRun(ended, ended, "brain-1");
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        run.FilesChangedCount = filesChanged;

        Assert.Equal(ImplementationCards.Select(step => (step, "completed")).ToList(), RenderStepStates(run));
    }

    [Theory]
    [InlineData(PipelineStep.PrMerged)]
    [InlineData(PipelineStep.PrClosed)]
    public void EndedPullRequest_WithAPullRequestUrl_ShowsItAndTheLaterStepsPending(PipelineStep ended)
    {
        var run = CreateRun(ended, ended, "brain-1");
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        run.PullRequestUrl = "https://github.com/org/repo/pull/1";

        Assert.Equal(
            CardsUpTo(ImplementationCards, PipelineStep.FinalizingPullRequest, "pending"),
            RenderStepStates(run));
    }

    [Theory]
    [InlineData(PipelineStep.PrMerged)]
    [InlineData(PipelineStep.PrClosed)]
    public void EndedPullRequest_WhileTheRunWasWatched_ShowsTheMarkAndTheLaterStepsPending(PipelineStep ended)
    {
        var run = CreateRun(ended, PipelineStep.RunningQualityGates, "brain-1");
        run.CompletedAtOffset = DateTimeOffset.UtcNow;

        Assert.Equal(
            CardsUpTo(ImplementationCards, PipelineStep.RunningQualityGates, "pending"),
            RenderStepStates(run));
    }

    /// <summary>
    /// An ended state as the mark comes after every step, so the pending "Reviewing Analysis" card counts as
    /// skipped and is hidden.
    /// </summary>
    [Theory]
    [InlineData(PipelineStep.ConflictRestart, "restart")]
    [InlineData(PipelineStep.Failed, "failed")]
    [InlineData(PipelineStep.Cancelled, "cancelled")]
    public void EndedStateAsMark_HidesThePendingReviewingAnalysisStep(PipelineStep ended, string branchState)
    {
        var run = CreateRun(ended, ended, "brain-1");
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        run.BranchName = "feature/x";

        Assert.Equal(
            CardsUpTo(ImplementationCards.Where(s => s != PipelineStep.ReviewingAnalysis), PipelineStep.CreatingBranch, branchState),
            RenderStepStates(run));
    }

    // ─── Step states of the other run types, walked in their real order ──

    /// <summary>
    /// Moves a run of <paramref name="runType"/> through <paramref name="walk"/>: at each step the high-water mark
    /// advances, and the sidebar shows the steps the run had before as completed, the current one as active and
    /// the later ones as pending.
    /// </summary>
    /// <param name="runType">The run type under test.</param>
    /// <param name="cards">The cards the sidebar renders, in its order.</param>
    /// <param name="runOrder">Every card and walked step, in the order a run has them.</param>
    /// <param name="walk">The steps the agent reports, in the order of <c>AgentStepPipelineBuilder</c>.</param>
    private void AssertWalk(
        PipelineRunType runType, PipelineStep[] cards, PipelineStep[] runOrder, PipelineStep[] walk)
    {
        using var lifecycle = new PipelineRunLifecycleService(
            Mock.Of<IPipelineRunHistoryService>(), runService: null, Mock.Of<Serilog.ILogger>());
        var serverRun = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "99",
            IssueTitle = "Walk",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            RunType = runType,
        };

        foreach (var step in walk)
        {
            lifecycle.TransitionTo(serverRun, step);
            Assert.Equal(step, serverRun.HighWaterMark);

            var position = Array.IndexOf(runOrder, step);
            var expected = cards
                .Select(card =>
                {
                    var index = Array.IndexOf(runOrder, card);
                    return (card, index < position ? "completed" : index == position ? "active" : "pending");
                })
                .ToList();
            var run = CreateRun(step, serverRun.HighWaterMark, "brain-1", runType);
            Assert.Equal(expected, RenderStepStates(run));
        }

        lifecycle.TransitionTo(serverRun, PipelineStep.Completed);
        Assert.Equal(PipelineStep.Completed, serverRun.HighWaterMark);
    }

    /// <summary>
    /// A review run creates the branch before the brain sync. It never runs the environment setup, whose card
    /// counts as done once the run is past it.
    /// </summary>
    [Fact]
    public void ReviewRun_Walk_AdvancesTheMarkAndTheStepStates() => AssertWalk(
        PipelineRunType.Review,
        cards:
        [
            PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
            PipelineStep.SyncingBrainRepoPreRun, PipelineStep.CreatingBranch, PipelineStep.ExtractingLinkedIssues,
            PipelineStep.ReviewingCode, PipelineStep.PostingFindings,
        ],
        runOrder:
        [
            PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
            PipelineStep.CreatingBranch, PipelineStep.SyncingBrainRepoPreRun, PipelineStep.ExtractingLinkedIssues,
            PipelineStep.ReviewingCode, PipelineStep.PostingFindings,
        ],
        walk:
        [
            PipelineStep.CloningRepository, PipelineStep.CreatingBranch, PipelineStep.SyncingBrainRepoPreRun,
            PipelineStep.ExtractingLinkedIssues, PipelineStep.ReviewingCode, PipelineStep.PostingFindings,
        ]);

    [Fact]
    public void TriageRun_Walk_AdvancesTheMarkAndTheStepStates()
    {
        PipelineStep[] steps =
        [
            PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
            PipelineStep.SyncingBrainRepoPreRun, PipelineStep.DownloadingOpenIssues, PipelineStep.Investigating,
            PipelineStep.ReviewingRca, PipelineStep.ReportingRca,
        ];

        AssertWalk(PipelineRunType.Triage, cards: steps, runOrder: steps, walk: steps[1..]);
    }

    [Fact]
    public void DecompositionAnalysisRun_Walk_AdvancesTheMarkAndTheStepStates()
    {
        PipelineStep[] steps =
        [
            PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
            PipelineStep.SyncingBrainRepoPreRun, PipelineStep.DownloadingOpenIssues, PipelineStep.ExploringCodebase,
            PipelineStep.GeneratingPlan, PipelineStep.ReviewingPlan, PipelineStep.PostingPlan,
        ];

        AssertWalk(PipelineRunType.DecompositionAnalysis, cards: steps, runOrder: steps, walk: steps[1..]);
    }

    /// <summary>Phase 2 also downloads the open issues: its card is in Preparation, as for triage.</summary>
    [Fact]
    public void DecompositionRun_Walk_AdvancesTheMarkAndTheStepStates()
    {
        PipelineStep[] steps =
        [
            PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
            PipelineStep.SyncingBrainRepoPreRun, PipelineStep.DownloadingOpenIssues, PipelineStep.GeneratingSubIssues,
            PipelineStep.CreatingIssues, PipelineStep.PostingSummary,
        ];

        AssertWalk(PipelineRunType.Decomposition, cards: steps, runOrder: steps, walk: steps[1..]);
    }

    [Theory]
    [InlineData(PipelineStep.Failed, "failed")]
    [InlineData(PipelineStep.Cancelled, "cancelled")]
    public void DecompositionRun_EndedWhileDownloadingIssues_MarksThatStepInPreparation(
        PipelineStep ended, string state)
    {
        var run = CreateRun(ended, PipelineStep.DownloadingOpenIssues, "brain-1", PipelineRunType.Decomposition);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        PipelineStep[] cards =
        [
            PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
            PipelineStep.SyncingBrainRepoPreRun, PipelineStep.DownloadingOpenIssues, PipelineStep.GeneratingSubIssues,
            PipelineStep.CreatingIssues, PipelineStep.PostingSummary,
        ];

        Assert.Equal(CardsUpTo(cards, PipelineStep.DownloadingOpenIssues, state), RenderStepStates(run));

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run));
        Assert.NotNull(cut.Find("[data-testid='phase-preparation'] [data-testid='pipeline-step-DownloadingOpenIssues']"));
        Assert.Empty(cut.FindAll("[data-testid='phase-decomposition-analysis']"));
    }

    [Fact]
    public void ReviewingAnalysis_DuringEnvironmentSetup_IsStillShownAsPending()
    {
        var run = CreateRun(PipelineStep.RunningEnvironmentSetup, PipelineStep.RunningEnvironmentSetup, "brain-1");

        Assert.Equal(
            CardsUpTo(ImplementationCards, PipelineStep.RunningEnvironmentSetup, "active"),
            RenderStepStates(run));
    }

    // ─── Rework runs ─────────────────────────────────────────────────────

    private static readonly PipelineStep[] ReworkCards =
    [
        PipelineStep.Created,
        PipelineStep.CloningRepository,
        PipelineStep.RunningEnvironmentSetup,
        PipelineStep.SyncingBrainRepoPreRun,
        PipelineStep.CreatingBranch,
        PipelineStep.VerifyingBaseline,
        PipelineStep.GeneratingCode,
        PipelineStep.RunningQualityGates,
        PipelineStep.FinalizingPullRequest,
    ];

    /// <summary>The steps of each phase the sidebar renders, by the phase's test id, in its order.</summary>
    private List<(string Phase, PipelineStep[] Steps)> RenderPhases(RunSidebarModel run)
    {
        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));
        return cut.FindAll(".phase-group")
            .Select(group => (
                group.GetAttribute("data-testid")!,
                group.QuerySelectorAll("[data-testid^='pipeline-step-']")
                    .Select(card => Enum.Parse<PipelineStep>(card.GetAttribute("data-testid")!["pipeline-step-".Length..]))
                    .ToArray()))
            .ToList();
    }

    // ─── Epic review runs ────────────────────────────────────────────────

    [Fact]
    public void EpicReviewRun_ShowsPreparationAndEpicReviewOnly()
    {
        var run = CreateRun(PipelineStep.ReviewingEpic, PipelineStep.ReviewingEpic, "brain-1", PipelineRunType.EpicReview);

        var phases = RenderPhases(run);

        Assert.Equal(["phase-preparation", "phase-epic-review"], phases.Select(p => p.Phase));
        Assert.Equal(
            [
                PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
                PipelineStep.SyncingBrainRepoPreRun, PipelineStep.DownloadingOpenIssues,
            ],
            phases[0].Steps);
        Assert.Equal(
            [PipelineStep.ReviewingEpic, PipelineStep.CheckingEpicReview, PipelineStep.PostingEpicReview],
            phases[1].Steps);
    }

    [Fact]
    public void EpicReviewRun_NamesItsPhase()
    {
        var run = CreateRun(PipelineStep.ReviewingEpic, PipelineStep.ReviewingEpic, runType: PipelineRunType.EpicReview);

        var cut = Render<PipelineSidebar>(p => p.Add(s => s.Run, run).Add(s => s.IsRunning, true));

        Assert.Equal("Epic Review", cut.Find("[data-testid='phase-epic-review'] .phase-name").TextContent);
    }

    [Fact]
    public void DecompositionRun_DoesNotShowEpicReview()
    {
        var run = CreateRun(
            PipelineStep.GeneratingSubIssues, PipelineStep.GeneratingSubIssues, "brain-1", PipelineRunType.Decomposition);

        var phases = RenderPhases(run);

        Assert.Equal(["phase-preparation", "phase-decomposition"], phases.Select(p => p.Phase));
    }

    [Fact]
    public void ReworkRun_ShowsExactlyItsThreePhases()
    {
        var run = CreateRun(PipelineStep.AwaitingBaseline, PipelineStep.AwaitingBaseline, "brain-1", PipelineRunType.Rework);

        var phases = RenderPhases(run);

        Assert.Equal(["phase-preparation", "phase-code-generation", "phase-finalization"], phases.Select(p => p.Phase));
        Assert.Equal(
            [
                PipelineStep.Created, PipelineStep.CloningRepository, PipelineStep.RunningEnvironmentSetup,
                PipelineStep.SyncingBrainRepoPreRun, PipelineStep.CreatingBranch, PipelineStep.VerifyingBaseline,
                PipelineStep.AwaitingBaseline,
            ],
            phases[0].Steps);
        Assert.Equal([PipelineStep.GeneratingCode, PipelineStep.RunningQualityGates], phases[1].Steps);
        Assert.Equal([PipelineStep.FinalizingPullRequest], phases[2].Steps);
    }

    [Fact]
    public void ReworkRun_WithoutBrainOrBaselineWait_HidesThoseSteps()
    {
        var run = CreateRun(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode, runType: PipelineRunType.Rework);

        Assert.Equal(
            ReworkCards.Where(s => s != PipelineStep.SyncingBrainRepoPreRun),
            RenderStepStates(run).Select(c => c.Step));
    }

    [Fact]
    public void ReworkRun_Walk_AdvancesTheMarkAndTheStepStates() => AssertWalk(
        PipelineRunType.Rework, cards: ReworkCards, runOrder: ReworkCards, walk: ReworkCards[1..]);

    /// <summary>A rework run has no "Preparing Pull Request" card: a failure after the quality gates is on Finalizing.</summary>
    [Theory]
    [InlineData(PipelineRunType.Implementation, PipelineStep.PreparingForPullRequest)]
    [InlineData(PipelineRunType.Rework, PipelineStep.FinalizingPullRequest)]
    public void FailedRun_AfterTheQualityGates_MarksAStepItsTypeShows(PipelineRunType runType, PipelineStep failedStep)
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.FinalizingPullRequest, "brain-1", runType);
        run.CompletedAtOffset = DateTimeOffset.UtcNow;
        run.LatestQualityReport = MakeQualityReport(testsPassed: true);

        Assert.Equal(failedStep, run.GetLastReachedStep());
        Assert.Equal((failedStep, "failed"), Assert.Single(RenderStepStates(run), c => c.State == "failed"));
    }

    // ─── The last reached step ───────────────────────────────────────────

    private static QualityGateReport MakeQualityReport(bool testsPassed) => new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true },
        Tests = new GateResult { GateName = "Tests", Passed = testsPassed }
    };

    [Theory]
    [InlineData(PipelineStep.Created, null, PipelineStep.Created)]
    [InlineData(PipelineStep.CloningRepository, null, PipelineStep.CloningRepository)]
    [InlineData(PipelineStep.SyncingBrainRepoPreRun, null, PipelineStep.SyncingBrainRepoPreRun)]
    [InlineData(PipelineStep.CreatingBranch, "feature/test", PipelineStep.CreatingBranch)]
    [InlineData(PipelineStep.AnalyzingCode, "feature/test", PipelineStep.AnalyzingCode)]
    [InlineData(PipelineStep.PostingAnalysis, "feature/test", PipelineStep.PostingAnalysis)]
    public void GetLastReachedStep_WithoutProducedData_ReturnsTheMark(
        PipelineStep mark, string? branchName, PipelineStep expected)
    {
        var run = CreateRun(PipelineStep.Failed, mark);
        run.BranchName = branchName;

        Assert.Equal(expected, run.GetLastReachedStep());
    }

    [Fact]
    public void GetLastReachedStep_WithChangedFiles_ReturnsGeneratingCode()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.GeneratingCode);
        run.FilesChangedCount = 3;

        Assert.Equal(PipelineStep.GeneratingCode, run.GetLastReachedStep());
    }

    [Theory]
    [InlineData(PipelineStep.RunningQualityGates, PipelineStep.RunningQualityGates)]
    [InlineData(PipelineStep.PreparingForPullRequest, PipelineStep.PreparingForPullRequest)]
    // The environment setup has the highest enum value of the three, but it comes long before the pull request.
    [InlineData(PipelineStep.RunningEnvironmentSetup, PipelineStep.RunningQualityGates)]
    public void GetLastReachedStep_WithAQualityReport_FollowsTheOrderOfTheMark(PipelineStep mark, PipelineStep expected)
    {
        var run = CreateRun(PipelineStep.Failed, mark);
        run.FilesChangedCount = 3;
        run.LatestQualityReport = MakeQualityReport(testsPassed: false);

        Assert.Equal(expected, run.GetLastReachedStep());
    }

    [Fact]
    public void GetLastReachedStep_WithAPullRequestUrl_ReturnsFinalizingPullRequest()
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.FinalizingPullRequest);
        run.PullRequestUrl = "https://github.com/org/repo/pull/1";

        Assert.Equal(PipelineStep.FinalizingPullRequest, run.GetLastReachedStep());
    }

    /// <summary>Changed files place a run at code generation even when its mark is earlier.</summary>
    [Theory]
    [InlineData(0, PipelineStep.AnalyzingCode)]
    [InlineData(1, PipelineStep.GeneratingCode)]
    public void GetLastReachedStep_WithAnEarlierMark_ReturnsGeneratingCodeOnlyForChangedFiles(
        int filesChanged, PipelineStep expected)
    {
        var run = CreateRun(PipelineStep.Failed, PipelineStep.AnalyzingCode);
        run.FilesChangedCount = filesChanged;

        Assert.Equal(expected, run.GetLastReachedStep());
    }

    /// <summary>Not every run type generates code: changed files do not place the others there.</summary>
    [Theory]
    [InlineData(PipelineRunType.Review, PipelineStep.ExtractingLinkedIssues)]
    [InlineData(PipelineRunType.Triage, PipelineStep.Investigating)]
    [InlineData(PipelineRunType.DecompositionAnalysis, PipelineStep.GeneratingPlan)]
    [InlineData(PipelineRunType.Decomposition, PipelineStep.CreatingIssues)]
    public void GetLastReachedStep_OfARunWithoutCodeGeneration_IgnoresTheChangedFiles(
        PipelineRunType runType, PipelineStep mark)
    {
        var run = CreateRun(PipelineStep.Failed, mark, runType: runType);
        run.FilesChangedCount = 3;

        Assert.Equal(mark, run.GetLastReachedStep());
    }
}
