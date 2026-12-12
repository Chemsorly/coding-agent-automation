using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="AgentPostFooter"/>, the shared model/cost footer of every pipeline post.</summary>
public class AgentPostFooterTests
{
    [Fact]
    public void Format_WithModelAndCost_ReturnsFullFooter()
    {
        var footer = AgentPostFooter.Format("m", "Cost", "$1.00", "s");

        footer.Should().Be("---" + Environment.NewLine + "*Model: m · Cost: $1.00 · s*");
    }

    [Fact]
    public void Format_WithoutModel_LeavesModelOut()
    {
        var footer = AgentPostFooter.Format(null, "Cost", "$1.00", "s");

        footer.Should().EndWith("*Cost: $1.00 · s*");
    }

    [Fact]
    public void Format_WithoutCost_LeavesCostOut()
    {
        var footer = AgentPostFooter.Format("m", "Cost", null, "s");

        footer.Should().EndWith("*Model: m · s*");
    }

    [Fact]
    public void Format_Run_UsesModelNameAndReportedCost()
    {
        var run = new PipelineRun
        {
            RunId = "run-1",
            IssueIdentifier = "1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            ModelName = "m",
            TotalCost = 1.23m
        };

        var footer = AgentPostFooter.Format(run, AgentPostFooter.CostLabel, "s");

        footer.Should().Contain("Model: m");
        footer.Should().Contain(run.ReportedCostText()!);
    }
}
