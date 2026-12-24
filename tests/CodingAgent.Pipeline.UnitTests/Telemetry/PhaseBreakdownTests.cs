using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.UnitTests.Telemetry;

/// <summary>
/// Tests verifying that AccumulateTokenUsage populates the PhaseBreakdown dictionary correctly.
/// </summary>
public class PhaseBreakdownTests
{
    [Fact]
    public void AccumulateTokenUsage_SamePhase_SumsTokensAndCost()
    {
        var run = CreateRun();
        var result1 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
            Cost = 0.10m
        };
        var result2 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 200, OutputTokens = 100 },
            Cost = 0.20m
        };

        run.AccumulateTokenUsage(result1, phase: "codegen");
        run.AccumulateTokenUsage(result2, phase: "codegen");

        run.Metrics.PhaseBreakdown.Should().ContainKey("codegen");
        var phase = run.Metrics.PhaseBreakdown["codegen"];
        phase.Tokens.Should().Be(450); // (100+50) + (200+100)
        phase.Cost.Should().Be(0.30m);
    }

    [Fact]
    public void AccumulateTokenUsage_DifferentPhases_SeparateEntries()
    {
        var run = CreateRun();
        var result1 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
            Cost = 0.05m
        };
        var result2 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 200, OutputTokens = 100 },
            Cost = 0.15m
        };

        run.AccumulateTokenUsage(result1, phase: "analysis");
        run.AccumulateTokenUsage(result2, phase: "codegen");

        run.Metrics.PhaseBreakdown.Should().HaveCount(2);
        run.Metrics.PhaseBreakdown.Should().ContainKey("analysis");
        run.Metrics.PhaseBreakdown.Should().ContainKey("codegen");
        run.Metrics.PhaseBreakdown["analysis"].Tokens.Should().Be(150);
        run.Metrics.PhaseBreakdown["analysis"].Cost.Should().Be(0.05m);
        run.Metrics.PhaseBreakdown["codegen"].Tokens.Should().Be(300);
        run.Metrics.PhaseBreakdown["codegen"].Cost.Should().Be(0.15m);
    }

    [Fact]
    public void AccumulateTokenUsage_WithoutPhase_DoesNotPopulateBreakdown()
    {
        var run = CreateRun();
        var result = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
            Cost = 0.05m
        };

        run.AccumulateTokenUsage(result);

        run.Metrics.PhaseBreakdown.Should().BeEmpty();
    }

    [Fact]
    public void AccumulateTokenUsage_NullCost_AccumulatesTokensOnly()
    {
        var run = CreateRun();
        var result1 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
            Cost = 0.10m
        };
        var result2 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 200, OutputTokens = 100 },
            Cost = null
        };

        run.AccumulateTokenUsage(result1, phase: "analysis");
        run.AccumulateTokenUsage(result2, phase: "analysis");

        var phase = run.Metrics.PhaseBreakdown["analysis"];
        phase.Tokens.Should().Be(450);
        phase.Cost.Should().Be(0.10m); // Preserves existing cost when new cost is null
    }

    [Fact]
    public void AccumulateTokenUsage_BothCallsNullCost_PreservesNull()
    {
        var run = CreateRun();
        var result1 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 50, OutputTokens = 25 },
            Cost = null
        };
        var result2 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
            Cost = null
        };

        run.AccumulateTokenUsage(result1, phase: "codegen");
        run.AccumulateTokenUsage(result2, phase: "codegen");

        var phase = run.Metrics.PhaseBreakdown["codegen"];
        phase.Tokens.Should().Be(225);
        phase.Cost.Should().BeNull();
    }

    [Fact]
    public void AccumulateTokenUsage_NullCostThenNonNullCost_SumsToNonNullValue()
    {
        var run = CreateRun();
        var result1 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 50, OutputTokens = 25 },
            Cost = null
        };
        var result2 = new AgentResult
        {
            ExitCode = 0,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
            Cost = 0.15m
        };

        run.AccumulateTokenUsage(result1, phase: "codegen");
        run.AccumulateTokenUsage(result2, phase: "codegen");

        var phase = run.Metrics.PhaseBreakdown["codegen"];
        phase.Tokens.Should().Be(225);
        phase.Cost.Should().Be(0.15m);
    }

    [Theory]
    [InlineData(AgentBillingModes.Subscription, AgentBillingModes.Api)]
    [InlineData(AgentBillingModes.Api, AgentBillingModes.Subscription)]
    public void AccumulateTokenUsage_AfterASwitchOfTheBillingMode_KeepsTheTwoCostsApart(string first, string second)
    {
        var run = CreateRun();

        run.AccumulateAgentSession("quality_gate", 10, "claude", "claude-opus-5-5", first);
        run.AccumulateTokenUsage(PaidResult(first, 2.00m), phase: "quality_gate");
        run.AccumulateAgentSession("quality_gate", 5, "claude", "claude-sonnet-5-5", second);
        run.AccumulateTokenUsage(PaidResult(second, 0.50m), phase: "quality_gate");

        var phase = run.Metrics.PhaseBreakdown["quality_gate"];
        phase.Cost.Should().Be(2.00m);
        phase.BillingMode.Should().Be(first);
        phase.SessionCount.Should().Be(1);
        phase.Model.Should().Be("claude-opus-5-5");

        var fallback = run.Metrics.PhaseBreakdown["quality_gate_fallback"];
        fallback.Cost.Should().Be(0.50m);
        fallback.BillingMode.Should().Be(second);
        fallback.SessionCount.Should().Be(1);
        fallback.Model.Should().Be("claude-sonnet-5-5");

        run.TotalCost.Should().Be(2.50m);
    }

    [Fact]
    public void AccumulateTokenUsage_UnknownBillingMode_StaysOnThePhase()
    {
        var run = CreateRun();

        run.AccumulateTokenUsage(PaidResult(AgentBillingModes.Subscription, 1.00m), phase: "quality_gate");
        run.AccumulateTokenUsage(PaidResult(AgentBillingModes.Unknown, 0.50m), phase: "quality_gate");
        run.AccumulateTokenUsage(PaidResult(billingMode: null, 0.25m), phase: "quality_gate");

        run.Metrics.PhaseBreakdown.Keys.Should().Equal("quality_gate");
        run.Metrics.PhaseBreakdown["quality_gate"].Cost.Should().Be(1.75m);
    }

    [Fact]
    public void AccumulateTokenUsage_PhaseWithoutAKnownBillingMode_StaysOnThePhase()
    {
        var run = CreateRun();

        run.AccumulateTokenUsage(PaidResult(AgentBillingModes.Unknown, 1.00m), phase: "quality_gate");
        run.AccumulateTokenUsage(PaidResult(AgentBillingModes.Api, 0.50m), phase: "quality_gate");

        run.Metrics.PhaseBreakdown.Keys.Should().Equal("quality_gate");
        run.Metrics.PhaseBreakdown["quality_gate"].Cost.Should().Be(1.50m);
    }

    /// <summary>A call with a cost, paid as <paramref name="billingMode"/>; null leaves out the usage details.</summary>
    private static AgentResult PaidResult(string? billingMode, decimal cost) => new()
    {
        ExitCode = 0,
        OutputLines = [],
        Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
        Cost = cost,
        UsageDetails = billingMode is null ? null : new AgentUsageDetails { BillingMode = billingMode }
    };

    private static PipelineRun CreateRun() => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "1",
        IssueTitle = "Test",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        RunType = PipelineRunType.Implementation,
        ProjectId = "phase-breakdown-test",
        ProjectName = "TestProject"
    };
}
