using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests;

public class AnalysisAssessmentTests
{
    [Theory]
    [InlineData("Ready", AnalysisGateResult.Ready)]
    [InlineData("READY", AnalysisGateResult.Ready)]
    [InlineData("Not_Ready", AnalysisGateResult.NotReady)]
    [InlineData("Wont_Do", AnalysisGateResult.WontDo)]
    [InlineData("WONT_DO", AnalysisGateResult.WontDo)]
    [InlineData("defer", AnalysisGateResult.NotReady)]
    [InlineData(null, AnalysisGateResult.NotReady)]
    public void GateResult_WithoutBlockingIssues_FollowsTheRecommendation(string? recommendation, AnalysisGateResult expected)
    {
        var assessment = new AnalysisAssessment { Recommendation = recommendation! };

        assessment.GateResult().Should().Be(expected);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("wont_do")]
    public void GateResult_WithABlockingIssue_IsNotReady(string recommendation)
    {
        var assessment = new AnalysisAssessment
        {
            Recommendation = recommendation,
            BlockingIssues = new[] { "Depends on #123" }
        };

        assessment.GateResult().Should().Be(AnalysisGateResult.NotReady);
    }

    [Fact]
    public void GateResult_WithANullBlockingIssuesList_FollowsTheRecommendation()
    {
        // An explicit JSON null overrides the property initializer.
        var assessment = new AnalysisAssessment { Recommendation = "ready", BlockingIssues = null! };

        assessment.GateResult().Should().Be(AnalysisGateResult.Ready);
    }
}
