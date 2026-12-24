using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests;

public class IssueAnalysisCommentTests
{
    [Fact]
    public void ToMarkdown_ContainsAllSections()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = "Do the thing",
            AffectedComponents = new[] { "ComponentA", "ComponentB" },
            EstimatedComplexity = "Low",
            ConfidenceAssessment = "High"
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("## 🤖 Agent Analysis");
        md.Should().Contain("### Planned Approach");
        md.Should().Contain("Do the thing");
        md.Should().Contain("- ComponentA");
        md.Should().Contain("- ComponentB");
        md.Should().Contain("### Estimated Complexity");
        md.Should().Contain("### Confidence Assessment");
        md.Should().Contain("Review it before approving implementation");
    }

    [Fact]
    public void ToMarkdown_WithReadyAssessment_IncludesAssessmentSummary()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "ready",
                EstimatedComplexity = "moderate",
                Concerns = new[] { "concern one", "concern two" }
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("📊 **Assessment: Ready** · Complexity: moderate");
        md.ReplaceLineEndings("\n").Should().Contain("**Concerns**\n- concern one\n- concern two");
        md.Should().Contain("Review it before approving implementation");
    }

    [Fact]
    public void ToMarkdown_WithNotReadyAssessment_IncludesReasonInFooter()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "not_ready",
                Reason = "Acceptance criteria are contradictory"
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("⚠️ **Assessment: Not Ready** — Issue needs refinement");
        md.Should().Contain("*Reason: Acceptance criteria are contradictory*");
        md.Should().NotContain("Review it before approving implementation");
    }

    [Fact]
    public void ToMarkdown_WithWontDoAssessment_IncludesReasonInFooter()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "wont_do",
                Reason = "The bug described cannot be reproduced"
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("🚫 **Assessment: Won't Do** — No code changes needed");
        md.Should().Contain("*Reason: The bug described cannot be reproduced*");
        md.Should().NotContain("Review it before approving implementation");
    }

    [Fact]
    public void ToMarkdown_WithReadyAssessment_NoConcerns_OmitsConcernsLine()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "ready",
                EstimatedComplexity = "low"
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("📊 **Assessment: Ready** · Complexity: low");
        md.Should().NotContain("**Concerns**");
        md.Should().Contain("Review it before approving implementation");
    }

    [Fact]
    public void ToMarkdown_WithExplicitNullConcernsAndBlockingIssues_OmitsLists()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "ready",
                EstimatedComplexity = "low",
                Concerns = null!,
                BlockingIssues = null!
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("📊 **Assessment: Ready** · Complexity: low");
        md.Should().NotContain("**Concerns**");
        md.Should().NotContain("**Blocking issues**");
        md.Should().Contain("Review it before approving implementation");
    }

    [Fact]
    public void ToMarkdown_WithReadyAssessment_NoComplexity_OmitsComplexity()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "ready"
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("📊 **Assessment: Ready**");
        md.Should().NotContain("Complexity:");
        md.Should().Contain("Review it before approving implementation");
    }

    [Fact]
    public void FromAgentAnalysis_WithAssessment_SetsAssessmentProperty()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Test",
            Labels = Array.Empty<string>()
        };
        var assessment = new AnalysisAssessment
        {
            Recommendation = "ready",
            EstimatedComplexity = "low"
        };

        var result = IssueAnalysisComment.FromAgentAnalysis(issue, "analysis output", assessment);

        result.Assessment.Should().BeSameAs(assessment);
    }

    [Fact]
    public void ToMarkdown_WithUnknownRecommendation_ShowsNotReady()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            Assessment = new AnalysisAssessment { Recommendation = "defer" }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("⚠️ **Assessment: Not Ready** — Issue needs refinement");
        // Unknown recommendation uses the non-ready note (no "before approving")
        md.Should().Contain("*This analysis was generated by the agent after examining the codebase.*");
    }

    [Fact]
    public void ToMarkdown_WithNullRecommendation_ShowsNotReady()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            Assessment = new AnalysisAssessment { Recommendation = null! }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("⚠️ **Assessment: Not Ready** — Issue needs refinement");
    }

    [Fact]
    public void ToMarkdown_NotReady_NullReason_DoesNotEmitReasonLine()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            Assessment = new AnalysisAssessment { Recommendation = "not_ready", Reason = null }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("⚠️ **Assessment: Not Ready**");
        md.Should().NotContain("*Reason:");
    }

    [Fact]
    public void ToMarkdown_WithAgentAnalysis_ExactLayout()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Plan line one.\nPlan line two.",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "ready",
                Reason = "Clear issue",
                PlannedApproach = "Edit Foo.cs",
                EstimatedComplexity = "low",
                Concerns = new[] { "c1", "c2" }
            }
        };

        const string expected = """
            ## 🤖 Agent Analysis

            📊 **Assessment: Ready** · Complexity: low

            *Reason: Clear issue*

            *Plan: Edit Foo.cs*

            **Concerns**
            - c1
            - c2

            <details>
            <summary>Full analysis (6 words)</summary>

            Plan line one.
            Plan line two.

            </details>

            ---
            *This analysis was generated by the agent after examining the codebase. Review it before approving implementation.*
            """;

        comment.ToMarkdown().ReplaceLineEndings("\n").Should().Be(expected.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void ToMarkdown_ReadyWithBlockingIssues_ShowsNotReady()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "ready",
                EstimatedComplexity = "moderate",
                BlockingIssues = new[] { "b1" }
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("⚠️ **Assessment: Not Ready** — Issue needs refinement");
        md.ReplaceLineEndings("\n").Should().Contain("**Blocking issues**\n- b1");
        md.Should().NotContain("📊");
        md.Should().NotContain("Review it before approving implementation");
    }

    [Theory]
    [InlineData("wont_do", "b1", "⚠️ **Assessment: Not Ready** — Issue needs refinement", false)]
    [InlineData("Wont_Do", null, "🚫 **Assessment: Won't Do** — No code changes needed", false)]
    [InlineData("Ready", null, "📊 **Assessment: Ready**", true)]
    public void ToMarkdown_VerdictLineAndReviewNote_FollowTheGateResult(
        string recommendation, string? blockingIssue, string verdictLine, bool asksForApproval)
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = recommendation,
                BlockingIssues = blockingIssue is null ? Array.Empty<string>() : new[] { blockingIssue }
            }
        };

        var md = comment.ToMarkdown();

        md.Should().Contain(verdictLine);
        md.Contains("Review it before approving implementation", StringComparison.Ordinal).Should().Be(asksForApproval);
    }

    [Fact]
    public void ToMarkdown_WithAgentAnalysisAndNoAssessment_CollapsesWithoutSummary()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis"
        };

        var md = comment.ToMarkdown();

        md.Should().Contain("<details>");
        md.Should().Contain("<summary>Full analysis (2 words)</summary>");
        md.Should().Contain("Review it before approving implementation");
        md.Should().NotContain("**Assessment:");
    }

    [Fact]
    public void ToMarkdown_SummaryComesBeforeCollapsedAnalysis()
    {
        var comment = new IssueAnalysisComment
        {
            IssueTitle = "Test",
            PlannedApproach = string.Empty,
            AffectedComponents = Array.Empty<string>(),
            EstimatedComplexity = string.Empty,
            ConfidenceAssessment = string.Empty,
            AgentAnalysis = "Some analysis",
            Assessment = new AnalysisAssessment
            {
                Recommendation = "not_ready",
                Reason = "Vague"
            }
        };

        var md = comment.ToMarkdown();

        var reasonIndex = md.IndexOf("*Reason: Vague*", StringComparison.Ordinal);
        var detailsIndex = md.IndexOf("<details>", StringComparison.Ordinal);
        var analysisIndex = md.IndexOf("Some analysis", StringComparison.Ordinal);

        reasonIndex.Should().BeGreaterThanOrEqualTo(0);
        detailsIndex.Should().BeGreaterThanOrEqualTo(0);
        analysisIndex.Should().BeGreaterThanOrEqualTo(0);
        reasonIndex.Should().BeLessThan(detailsIndex);
        detailsIndex.Should().BeLessThan(analysisIndex);
    }
}
