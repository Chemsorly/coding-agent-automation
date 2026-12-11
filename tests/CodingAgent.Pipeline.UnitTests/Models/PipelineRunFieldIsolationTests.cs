using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Verifies that factory methods do not bleed fields across run types.
/// Review-only fields must be null/default on Implementation/Decomposition/Consolidation runs,
/// and Consolidation-only fields must be null/default on Review runs.
/// </summary>
public class PipelineRunFieldIsolationTests
{
    // ─────────────────────────────────────────────────────────────────────
    // AC1: Review-only fields are null/default on CreateImplementation runs
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Regression guard: when a caller passes Review-specific params (e.g. a params object
    /// originally built for a Review run) to CreateImplementation, CreateCore must gate the
    /// review-only assignments so the resulting run does not carry review-specific data.
    ///
    /// The last four assertions (HasVerifiedPrComments, CodeReviewSkipReason,
    /// CodeReviewVerdictSummary, CodeReviewChangeSummary) are { get; set; } properties
    /// not assigned by CreateCore; they are trivially correct and document the full invariant.
    /// </summary>
    [Fact]
    public void CreateImplementation_WithReviewFieldsInParams_ReviewFieldsAreNullOrDefault()
    {
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = "r1",
            IssueIdentifier = "org/repo#1",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            RunType = PipelineRunType.Implementation,
            // Review fields explicitly populated — must be ignored for a non-Review run:
            ReviewPrBranchName = "feature/x",
            ReviewPrTargetBranch = "main",
            ReviewPrUrl = "https://github.com/org/repo/pull/1",
            ReviewPrDescription = "PR desc",
            ReviewPrAuthor = "user1",
            ReviewPrAuthorVerified = true,
            LinkedIssueContexts = new List<LinkedIssueContext>
            {
                new() { Identifier = "#2", Title = "Related", Description = "desc" }
            }
        });

        // Fields gated by CreateCore ternary (LinkedIssueContexts is kept for Implementation runs):
        run.ReviewPrBranchName.Should().BeNull();
        run.ReviewPrTargetBranch.Should().BeNull();
        run.ReviewPrUrl.Should().BeNull();
        run.ReviewPrDescription.Should().BeNull();
        run.ReviewPrAuthor.Should().BeNull();
        run.ReviewPrAuthorVerified.Should().BeFalse();
        run.LinkedIssueContexts.Should().ContainSingle(c => c.Identifier == "#2");
        // TODO [WARNING] HasVerifiedPrComments, CodeReviewSkipReason, CodeReviewVerdictSummary, and
        // CodeReviewChangeSummary are { get; set; } properties not assigned in CreateCore; they are
        // always null/default for any run type. Reverting the ternary guard would not cause these four
        // assertions to fail — they document the invariant but provide no regression coverage.
        // Set only during pipeline execution, not by CreateCore — trivially correct:
        run.HasVerifiedPrComments.Should().BeFalse();
        run.CodeReviewSkipReason.Should().BeNull();
        run.CodeReviewVerdictSummary.Should().BeNull();
        run.CodeReviewChangeSummary.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────
    // AC2: Consolidation-only fields are null/default on CreateReview runs
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Documents that Consolidation-only fields (ConsolidationType, ConsolidationTemplateId,
    /// ConsolidationResultSummary, RefactoringScanOutcome, BrainConsolidationOutcome) are never
    /// populated by the factory for a Review run. These fields are { get; set; } properties
    /// not present in PipelineRunCreationParams and not assigned in CreateCore; assertions are
    /// trivially correct before and after the fix and serve as invariant documentation.
    /// </summary>
    // TODO [WARNING] All five asserted fields are { get; set; } props absent from PipelineRunCreationParams
    // and never assigned in CreateCore; this test passes identically against pre-fix code. It documents
    // the invariant but would not catch a future regression where Consolidation fields were accidentally
    // added to CreateCore for Review runs.
    [Fact]
    public void CreateReview_ConsolidationFieldsAreNullOrDefault()
    {
        var run = PipelineRun.CreateReview(new PipelineRunCreationParams
        {
            RunType = PipelineRunType.Review,
            RunId = "r1",
            IssueIdentifier = "org/repo#1",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            ReviewPrBranchName = "feature/x",
            ReviewPrTargetBranch = "main"
        });

        run.ConsolidationType.Should().BeNull();
        run.ConsolidationTemplateId.Should().BeNull();
        run.ConsolidationResultSummary.Should().BeNull();
        run.RefactoringScanOutcome.Should().BeNull();
        run.BrainConsolidationOutcome.Should().BeNull();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Positive path: Review fields ARE populated on CreateReview runs
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Positive-path guard: when CreateReview is called with the correct RunType and review-specific
    /// params, the gating ternary must pass the values through (not null them out). Catches a
    /// regression where the ternary condition is accidentally inverted or changed to a constant false.
    /// </summary>
    [Fact]
    public void CreateReview_WithReviewFieldsInParams_ReviewFieldsArePopulated()
    {
        var linkedContexts = new List<LinkedIssueContext>
        {
            new() { Identifier = "#2", Title = "Related", Description = "desc" }
        };
        var run = PipelineRun.CreateReview(new PipelineRunCreationParams
        {
            RunType = PipelineRunType.Review,
            RunId = "r2",
            IssueIdentifier = "org/repo#1",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            ReviewPrBranchName = "feature/x",
            ReviewPrTargetBranch = "main",
            ReviewPrUrl = "https://github.com/org/repo/pull/1",
            ReviewPrDescription = "PR desc",
            ReviewPrAuthor = "user1",
            ReviewPrAuthorVerified = true,
            LinkedIssueContexts = linkedContexts
        });

        run.ReviewPrBranchName.Should().Be("feature/x");
        run.ReviewPrTargetBranch.Should().Be("main");
        run.ReviewPrUrl.Should().Be("https://github.com/org/repo/pull/1");
        run.ReviewPrDescription.Should().Be("PR desc");
        run.ReviewPrAuthor.Should().Be("user1");
        run.ReviewPrAuthorVerified.Should().BeTrue();
        run.LinkedIssueContexts.Should().BeSameAs(linkedContexts);
    }

    [Fact]
    public void CreateForRunType_Decomposition_DropsLinkedIssueContexts()
    {
        var run = PipelineRun.CreateForRunType(new PipelineRunCreationParams
        {
            RunType = PipelineRunType.Decomposition,
            RunId = "r1",
            IssueIdentifier = "org/repo#1",
            IssueTitle = "t",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            LinkedIssueContexts = new List<LinkedIssueContext>
            {
                new() { Identifier = "#2", Title = "Related", Description = "desc" }
            }
        });

        run.LinkedIssueContexts.Should().BeNull();
    }
}
