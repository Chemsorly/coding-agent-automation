using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Unit tests for <see cref="AgentLabels"/> set membership.
/// Locks in the contract for TerminalLabels and DispatchIneligibleLabels.
/// </summary>
public class AgentLabelsTests
{
    // ── TerminalLabels membership ──────────────────────────────────────────

    [Theory]
    [InlineData(AgentLabels.Done)]
    [InlineData(AgentLabels.Error)]
    [InlineData(AgentLabels.NeedsRefinement)]
    [InlineData(AgentLabels.WontDo)]
    [InlineData(AgentLabels.Cancelled)]
    [InlineData(AgentLabels.Review)]
    public void TerminalLabels_ContainsMember(string label) =>
        AgentLabels.TerminalLabels.Should().Contain(label);

    // ── DispatchIneligibleLabels regression guard ──────────────────────────

    // An epic awaiting plan approval must not be dispatched (decisions.md, "Epic decomposition:
    // two-phase with human gate"). #2699 added it; #2697's stale rework rebase took it out again.
    [Fact]
    public void DispatchIneligibleLabels_ContainsReview() =>
        AgentLabels.DispatchIneligibleLabels.Should().Contain(AgentLabels.Review);

    [Fact]
    public void TerminalLabels_IsSubsetOf_DispatchIneligibleLabels() =>
        AgentLabels.TerminalLabels.Should().BeSubsetOf(AgentLabels.DispatchIneligibleLabels);

    // ── DualLabelResolutionPrecedence data-integrity guard ─────────────────

    /// <summary>
    /// DualLabelResolutionPrecedence must contain every label in AgentLabels.All
    /// except agent:generated (which is orthogonal and intentionally excluded).
    /// This prevents future label additions from being silently skipped by the
    /// dual-label sweep.
    /// </summary>
    [Fact]
    public void DualLabelResolutionPrecedence_ContainsAllNonGeneratedLabels()
    {
        var expectedLabels = AgentLabels.All
            .Where(l => l != AgentLabels.Generated)
            .ToList();

        foreach (var label in expectedLabels)
        {
            AgentLabels.DualLabelResolutionPrecedence.Should().Contain(label,
                because: $"{label} is in AgentLabels.All (non-generated) and must appear in DualLabelResolutionPrecedence");
        }
    }

    [Fact]
    public void DualLabelResolutionPrecedence_DoesNotContainGenerated() =>
        AgentLabels.DualLabelResolutionPrecedence.Should().NotContain(AgentLabels.Generated,
            because: "agent:generated is orthogonal and must not be treated as a status label by the dual-label sweep");

    // ── agent:state:epic (issue #5144) ─────────────────────────────────────

    // An epic can carry it for weeks while its parts are built: housekeeping treats it as active,
    // and it is neither an end state nor a human approval.
    [Fact]
    public void EpicInProgress_IsAHousekeepingActiveLabel_AndNotTerminalOrGated()
    {
        AgentLabels.Definitions.Should().Contain(d => d.Name == AgentLabels.EpicInProgress && d.Color == "5319e7");
        AgentLabels.HousekeepingActiveLabels.Should().Contain(AgentLabels.EpicInProgress);
        AgentLabels.TerminalLabels.Should().NotContain(AgentLabels.EpicInProgress);
        AgentLabels.DispatchIneligibleLabels.Should().NotContain(AgentLabels.EpicInProgress);
        AgentLabels.DispatchGatedLabels.Should().NotContain(AgentLabels.EpicInProgress);
        AgentLabels.AllowedOnCreation.Should().NotContain(AgentLabels.EpicInProgress);
    }

    // When a label swap was interrupted, the later state wins, or a finished check would start again.
    [Fact]
    public void DualLabelResolutionPrecedence_EpicInProgress_ComesAfterInProgressAndEveryTerminalLabel()
    {
        var precedence = AgentLabels.DualLabelResolutionPrecedence.ToList();
        var epicInProgress = precedence.IndexOf(AgentLabels.EpicInProgress);

        epicInProgress.Should().Be(precedence.IndexOf(AgentLabels.Epic) + 1);
        foreach (var label in AgentLabels.TerminalLabels.Append(AgentLabels.InProgress))
            precedence.IndexOf(label).Should().BeLessThan(epicInProgress, because: $"{label} is the later state");
    }

    // ── FilterForIssueCreation case-insensitivity (issue #3337) ───────────

    /// <summary>
    /// A mixed-case gated label must be recognised as an agent label and dropped.
    /// Before the fix: All uses an ordinal List, so "Agent:Epic-Approved" is not found
    /// and passes through — this test was failing.
    /// After the fix: All uses OrdinalIgnoreCase, so the label is correctly dropped.
    /// </summary>
    [Fact]
    public void FilterForIssueCreation_MixedCaseGatedLabel_IsDropped()
    {
        var result = AgentLabels.FilterForIssueCreation(["Agent:Epic-Approved", "backend"]);
        result.Should().NotContain("Agent:Epic-Approved",
            because: "mixed-case gated labels must be treated as agent labels and dropped");
        result.Should().Contain("backend");
    }

    [Fact]
    public void FilterForIssueCreation_MixedCaseTerminalLabel_IsDropped()
    {
        var result = AgentLabels.FilterForIssueCreation(["Agent:State:Done", "feature"]);
        result.Should().NotContain("Agent:State:Done",
            because: "mixed-case terminal labels must be treated as agent labels and dropped");
        result.Should().Contain("feature");
    }

    /// <summary>
    /// agent:next in any casing must be kept — it is in AllowedOnCreation.
    /// </summary>
    [Fact]
    public void FilterForIssueCreation_MixedCaseAllowedLabel_IsKept()
    {
        var result = AgentLabels.FilterForIssueCreation(["AGENT:NEXT", "backend"]);
        result.Should().Contain("AGENT:NEXT",
            because: "mixed-case agent:next is allowed on creation and must be forwarded");
        result.Should().Contain("backend");
        // TODO: This test does not assert that the original label casing is preserved in the output.
        // FilterForIssueCreation returns the input string as-is (no normalisation), so the returned
        // list contains "AGENT:NEXT" — not "agent:next". An explicit string-identity assertion
        // (e.g. result.Should().ContainSingle(l => l == "AGENT:NEXT")) would pin this contract so a
        // future refactor that normalises casing does not silently break callers.
    }

    /// <summary>
    /// agent:generated in any casing must be kept — it is in AllowedOnCreation.
    /// </summary>
    [Fact]
    public void FilterForIssueCreation_MixedCaseGeneratedLabel_IsKept()
    {
        var result = AgentLabels.FilterForIssueCreation(["Agent:Generated", "backend"]);
        result.Should().Contain("Agent:Generated",
            because: "mixed-case agent:generated is allowed on creation and must be forwarded");
        result.Should().Contain("backend");
    }

    // ── agent:state:* ──────────────────────────────────────────────────────

    /// <summary>The prefix tells a person which labels are not theirs to pick: every label a run sets has it, no other.</summary>
    [Fact]
    public void StatePrefix_IsOnTheLabelsTheRunSets_AndOnNoOther()
    {
        var states = AgentLabels.TerminalLabels.Append(AgentLabels.InProgress).Append(AgentLabels.EpicInProgress);

        AgentLabels.All.Where(l => l.StartsWith("agent:state:", StringComparison.Ordinal)).Should().BeEquivalentTo(states);
    }

    [Fact]
    public void Descriptions_SayWhoSetsTheLabel_AndFitGitHubsLimit()
    {
        foreach (var (name, _, description) in AgentLabels.Definitions)
        {
            var isSetByThePipeline = name == AgentLabels.Generated || name.StartsWith("agent:state:", StringComparison.Ordinal);

            description.Should().StartWith(isSetByThePipeline ? "Set by the pipeline: " : "Add this to ", name);
            description.Length.Should().BeLessThanOrEqualTo(100, name);
        }
    }

    // ── agent:rework ───────────────────────────────────────────────────────

    [Fact]
    public void Rework_IsDefinedDirectlyAfterNext_WithItsColour()
    {
        var definitions = AgentLabels.Definitions.ToList();

        var next = definitions.FindIndex(d => d.Name == AgentLabels.Next);

        (definitions[next + 1].Name, definitions[next + 1].Color).Should().Be(("agent:rework", "0e8a16"));
    }

    [Fact]
    public void DualLabelResolutionPrecedence_ListsReworkDirectlyBeforeNext()
    {
        var precedence = AgentLabels.DualLabelResolutionPrecedence.ToList();

        precedence.IndexOf(AgentLabels.Rework).Should().Be(precedence.IndexOf(AgentLabels.Next) - 1);
    }

    [Fact]
    public void DispatchGatedLabels_ContainsRework_AnAgentMustNotQueueItselfAgain() =>
        AgentLabels.DispatchGatedLabels.Should().Contain(AgentLabels.Rework);

    [Fact]
    public void FilterForIssueCreation_ReworkLabel_IsDropped() =>
        AgentLabels.FilterForIssueCreation(["Agent:Rework", "backend"]).Should().Equal("backend");
}
