using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>Tests for the comment a PR rework run posts on the pull request (issue #4906).</summary>
public class PullRequestReworkCommentTests
{
    private static readonly string Footer =
        "---" + Environment.NewLine + "*Model: test-model · Automated rework via pipeline*";

    private static PipelineRun Run(QualityGateReport? report = null) => new()
    {
        RunId = "rework-comment-test",
        IssueIdentifier = "61",
        IssueTitle = "Add caching",
        IssueProviderConfigId = "rp-1",
        RepoProviderConfigId = "rp-1",
        ModelName = "test-model",
        LatestQualityReport = report
    };

    private static readonly QualityGateReport Report = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "OK" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "1 failed" }
    };

    [Fact]
    public void Build_WithAReport_IsMarkerHeadingSummaryStatusGatesAndFooter()
    {
        var body = PullRequestReworkComment.Build(Run(Report), "- **Done** renamed it", "✅ Pushed.");

        body.Should().Be(string.Join("\n\n",
            "<!-- agent:pr-rework -->",
            "## 🤖 PR Rework",
            "- **Done** renamed it",
            "✅ Pushed.",
            "🏗️ Quality gates: Compilation ✅ | Tests ❌",
            Footer));
    }

    [Fact]
    public void Build_WithoutAReport_LeavesTheGatesLineOut()
    {
        var body = PullRequestReworkComment.Build(Run(), "- **Answer** yes", "ℹ️ No code was changed.");

        body.Should().Be(string.Join("\n\n",
            "<!-- agent:pr-rework -->", "## 🤖 PR Rework", "- **Answer** yes", "ℹ️ No code was changed.", Footer));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void Build_WithoutASummary_SaysSo(string? summary)
    {
        var body = PullRequestReworkComment.Build(Run(), summary, "status");

        body.Should().Contain("## 🤖 PR Rework\n\nThe agent wrote no summary.\n\nstatus");
    }

    [Theory]
    [InlineData(20_000, 20_000)]
    [InlineData(20_001, 20_000)]
    public void Build_CutsTheSummaryAt20000Characters(int length, int kept)
    {
        var summary = new string('x', length - 1) + "y";

        var body = PullRequestReworkComment.Build(Run(), summary, "status");

        var written = body.Split("\n\n")[2];
        written.Should().Be(summary[..kept]);
    }

    [Theory]
    [InlineData("ping @someone", "ping @\u200Bsomeone")]
    [InlineData("done <!-- hidden", "done &lt;!-- hidden")]
    [InlineData("/approve", "\u200B/approve")]
    [InlineData("- **Done**\n/close\nmore", "- **Done**\n\u200B/close\nmore")]
    [InlineData("- **Done**\r\n  /label ~x", "- **Done**\r\n  \u200B/label ~x")]
    [InlineData("a\r/merge", "a\r\u200B/merge")]
    [InlineData("see src/Cache.cs and /tmp", "see src/Cache.cs and /tmp")]
    public void Build_NeutralizesWhatTheAgentWroteInTheSummary(string summary, string expected)
    {
        var body = PullRequestReworkComment.Build(Run(), summary, "status");

        body.Should().Be(string.Join("\n\n",
            "<!-- agent:pr-rework -->", "## 🤖 PR Rework", expected, "status", Footer));
    }

    [Fact]
    public void ForRefusal_IsMarkerHeadingReasonAndFooter()
    {
        var body = PullRequestReworkComment.ForRefusal(Run(Report), "There is no feedback.");

        body.Should().Be(string.Join("\n\n",
            "<!-- agent:pr-rework -->", "## 🤖 PR Rework", "There is no feedback.", Footer));
    }

    [Fact]
    public void Build_WithoutARunOrAStatus_Throws()
    {
        var noRun = () => PullRequestReworkComment.Build(null!, "summary", "status");
        var noStatus = () => PullRequestReworkComment.Build(Run(), "summary", null!);

        noRun.Should().Throw<ArgumentNullException>().WithParameterName("run");
        noStatus.Should().Throw<ArgumentNullException>().WithParameterName("status");
    }

    [Fact]
    public void ForRefusal_WithoutARunOrAReason_Throws()
    {
        var noRun = () => PullRequestReworkComment.ForRefusal(null!, "reason");
        var noReason = () => PullRequestReworkComment.ForRefusal(Run(), null!);

        noRun.Should().Throw<ArgumentNullException>().WithParameterName("run");
        noReason.Should().Throw<ArgumentNullException>().WithParameterName("reason");
    }
}
