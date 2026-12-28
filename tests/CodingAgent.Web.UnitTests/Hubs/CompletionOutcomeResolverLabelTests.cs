using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Pure unit tests for <see cref="CompletionOutcomeResolver.ResolveAgentLabel"/>.
/// No mocks required — the method is a pure function.
/// Added as part of issue #3261 (centralise terminal-outcome-to-agent-label mapping).
/// </summary>
public class CompletionOutcomeResolverLabelTests
{
    // ── Outcome-based fallback (no FinalLabel) ────────────────────────────

    [Fact]
    public void ResolveAgentLabel_Succeeded_NoFinalLabel_ReturnsAgentDone()
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Succeeded, finalLabel: null);

        label.Should().Be(AgentLabels.Done);
    }

    [Fact]
    public void ResolveAgentLabel_Failed_NoFinalLabel_ReturnsAgentError()
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Failed, finalLabel: null);

        label.Should().Be(AgentLabels.Error);
    }

    [Fact]
    public void ResolveAgentLabel_Cancelled_NoFinalLabel_ReturnsAgentCancelled()
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Cancelled, finalLabel: null);

        label.Should().Be(AgentLabels.Cancelled);
    }

    [Fact]
    public void ResolveAgentLabel_UnrecognisedStatus_ReturnsNull()
    {
        // Any status value outside the three known terminal arms returns null so the caller
        // can skip the label swap (matches RunTerminalCleanupAsync null-skip behaviour).
        var label = CompletionOutcomeResolver.ResolveAgentLabel((WorkItemStatus)999, finalLabel: null);

        label.Should().BeNull();
    }

    // ── FinalLabel precedence (valid label overrides outcome) ─────────────

    [Fact]
    public void ResolveAgentLabel_Succeeded_ValidFinalLabel_ReturnsFinalLabel()
    {
        // A known agent label overrides the outcome-based default.
        var label = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Succeeded, finalLabel: AgentLabels.NeedsRefinement);

        label.Should().Be(AgentLabels.NeedsRefinement);
    }

    [Fact]
    public void ResolveAgentLabel_Failed_ValidFinalLabel_ReturnsFinalLabel()
    {
        // FinalLabel override works regardless of the terminal status arm.
        var label = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Failed, finalLabel: AgentLabels.NeedsRefinement);

        label.Should().Be(AgentLabels.NeedsRefinement);
    }

    [Fact]
    public void ResolveAgentLabel_Cancelled_ValidFinalLabel_ReturnsFinalLabel()
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Cancelled, finalLabel: AgentLabels.WontDo);

        label.Should().Be(AgentLabels.WontDo);
    }

    // ── Invalid FinalLabel falls back to outcome ──────────────────────────

    [Fact]
    public void ResolveAgentLabel_Succeeded_InvalidFinalLabel_FallsBackToAgentDone()
    {
        // A string that is not in AgentLabels.SwapTargets is treated as absent and the
        // outcome-based fallback applies.
        var label = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Succeeded, finalLabel: "not-an-agent-label");

        label.Should().Be(AgentLabels.Done);
    }

    [Fact]
    public void ResolveAgentLabel_Failed_InvalidFinalLabel_FallsBackToAgentError()
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Failed, finalLabel: "some-unknown-label");

        label.Should().Be(AgentLabels.Error);
    }

    // ── agent:generated is a provenance label, never a status label ──────

    [Fact]
    public void ResolveAgentLabel_Succeeded_GeneratedFinalLabel_ReturnsAgentDone()
    {
        // agent:generated is a provenance/kind label, not a pipeline status. It is in
        // AgentLabels.All but not in AgentLabels.SwapTargets, so the outcome-based fallback
        // must apply instead of honouring it as the issue's status label.
        var label = CompletionOutcomeResolver.ResolveAgentLabel(
            WorkItemStatus.Succeeded, AgentLabels.Generated);

        label.Should().Be(AgentLabels.Done);
    }

    [Theory]
    [InlineData(WorkItemStatus.Failed, AgentLabels.Error)]
    [InlineData(WorkItemStatus.Cancelled, AgentLabels.Cancelled)]
    public void ResolveAgentLabel_GeneratedFinalLabel_FallsBackToOutcomeLabel(
        WorkItemStatus terminalStatus, string expected)
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(terminalStatus, AgentLabels.Generated);

        label.Should().Be(expected,
            "agent:generated must never be honoured over the outcome-based fallback");
    }

    [Theory]
    [InlineData("AGENT:GENERATED")]
    [InlineData("Agent:Generated")]
    [InlineData("agent:GeNeRaTeD")]
    public void ResolveAgentLabel_GeneratedFinalLabel_AnyCasing_ReturnsAgentDone(string generated)
    {
        // AgentLabels.SwapTargets compares case-insensitively, so every casing of
        // agent:generated was honoured before the fix and must be rejected after it.
        var label = CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Succeeded, generated);

        label.Should().Be(AgentLabels.Done);
    }

    // ── IsApplicableFinalLabel helper ────────────────────────────────────

    [Fact]
    public void IsApplicableFinalLabel_Null_ReturnsFalse()
    {
        CompletionOutcomeResolver.IsApplicableFinalLabel(null).Should().BeFalse();
    }

    [Theory]
    [InlineData(AgentLabels.NeedsRefinement, true)]
    [InlineData(AgentLabels.Next, true)]
    [InlineData(AgentLabels.Generated, false)]
    [InlineData("AGENT:GENERATED", false)]
    [InlineData("not-an-agent-label", false)]
    [InlineData("", false)]
    public void IsApplicableFinalLabel_MatchesSwapTargetsAllowList(string label, bool expected)
    {
        CompletionOutcomeResolver.IsApplicableFinalLabel(label).Should().Be(expected,
            $"IsApplicableFinalLabel must return {expected} for '{label}' (only AgentLabels.SwapTargets members are applicable)");
    }

    // ── Labels that need a person are never taken from a completion ──────

    [Theory]
    [InlineData("agent:epic-approved")]
    [InlineData("AGENT:EPIC-APPROVED")]
    [InlineData("Agent:Epic-Approved")]
    public void IsApplicableFinalLabel_GatedLabel_AnyCasing_ReturnsFalse(string gated)
    {
        CompletionOutcomeResolver.IsApplicableFinalLabel(gated).Should().BeFalse(
            "a label that marks a human approval must not be set by a completion");
    }

    [Theory]
    [InlineData("agent:rework")]
    [InlineData("AGENT:REWORK")]
    public void ResolveAgentLabel_ReworkFinalLabel_IsRefused_AnyCasing(string rework)
    {
        // An agent that could set the queue label would queue its own pull request again.
        CompletionOutcomeResolver.IsApplicableFinalLabel(rework).Should().BeFalse();
        CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Succeeded, rework).Should().Be(AgentLabels.Done);
    }

    [Theory]
    [InlineData(WorkItemStatus.Succeeded, AgentLabels.Done)]
    [InlineData(WorkItemStatus.Failed, AgentLabels.Error)]
    [InlineData(WorkItemStatus.Cancelled, AgentLabels.Cancelled)]
    public void ResolveAgentLabel_GatedFinalLabel_FallsBackToOutcomeLabel(WorkItemStatus terminalStatus, string expected)
    {
        var label = CompletionOutcomeResolver.ResolveAgentLabel(terminalStatus, "Agent:Epic-Approved");

        label.Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(DispatchGatedAgentLabels))]
    public void ResolveAgentLabel_AnyDispatchGatedLabel_FallsBackToAgentDone(string gated)
    {
        // Guards against AgentLabels.DispatchGatedLabels growing a label that completions could still set.
        CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Succeeded, gated).Should().Be(AgentLabels.Done);
    }

    // ── All other swap-target AgentLabels members are accepted ────────────

    [Theory]
    [MemberData(nameof(UngatedSwapTargetAgentLabels))]
    public void ResolveAgentLabel_AnyUngatedSwapTargetAgentLabel_IsHonoured(string knownLabel)
    {
        // Every label in AgentLabels.SwapTargets that needs no person must be returned as-is when passed
        // as finalLabel, regardless of the terminal status. This guards against AgentLabels.SwapTargets
        // growing a new entry that the FinalLabel precedence logic does not honour. agent:generated and
        // the DispatchGatedLabels are intentionally absent and covered by the rejection tests above.
        var label = CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Succeeded, knownLabel);

        label.Should().Be(knownLabel,
            $"'{knownLabel}' is in AgentLabels.SwapTargets and must be honoured over the outcome fallback");
    }

    public static TheoryData<string> UngatedSwapTargetAgentLabels()
        => new(AgentLabels.SwapTargets.Where(l => !AgentLabels.DispatchGatedLabels.Contains(l)));

    public static TheoryData<string> DispatchGatedAgentLabels()
        => new(AgentLabels.DispatchGatedLabels);
}
