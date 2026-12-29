using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="ReviewerConfigRules"/>: what a reviewer needs before it is stored.</summary>
public class ReviewerConfigRulesTests
{
    private static readonly ReviewAgent Correctness = new() { Name = "Correctness", Prompt = "Review for correctness." };

    private static ReviewerConfiguration Reviewer(params ReviewAgent[] agents) =>
        new() { DisplayName = "DotNet Reviewers", Agents = agents };

    [Fact]
    public void Validate_ACompleteReviewer_ReturnsNull()
    {
        var reviewer = Reviewer(Correctness, new ReviewAgent { Name = "Security", Prompt = "Review for security." });

        ReviewerConfigRules.Validate(reviewer).Should().BeNull();
    }

    [Fact]
    public void Validate_EveryDefaultReviewer_ReturnsNull()
    {
        PipelineConfigurationDefaults.DefaultReviewerConfigurations.Should().NotBeEmpty()
            .And.OnlyContain(config => ReviewerConfigRules.Validate(config) == null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_ABlankDisplayName_IsRefused(string? displayName)
    {
        var reviewer = Reviewer(Correctness) with { DisplayName = displayName! };

        ReviewerConfigRules.Validate(reviewer).Should().Be("Display Name is required.");
    }

    [Fact]
    public void Validate_NullAgents_IsRefused()
    {
        var reviewer = Reviewer() with { Agents = null! };

        ReviewerConfigRules.Validate(reviewer).Should().Be("At least one agent is required.");
    }

    [Fact]
    public void Validate_NoAgents_IsRefused()
    {
        ReviewerConfigRules.Validate(Reviewer()).Should().Be("At least one agent is required.");
    }

    [Fact]
    public void Validate_ANullAgent_IsRefusedByItsPosition()
    {
        ReviewerConfigRules.Validate(Reviewer(Correctness, null!)).Should().Be("Agent #2: Name is required.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_ABlankAgentName_IsRefusedByItsPosition(string? name)
    {
        var reviewer = Reviewer(Correctness, new ReviewAgent { Name = name!, Prompt = "Review." });

        ReviewerConfigRules.Validate(reviewer).Should().Be("Agent #2: Name is required.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_ABlankPrompt_IsRefusedNamingTheAgent(string? prompt)
    {
        var reviewer = Reviewer(Correctness, new ReviewAgent { Name = "Security", Prompt = prompt! });

        ReviewerConfigRules.Validate(reviewer).Should().Be("Agent #2 (Security): Prompt is required.");
    }

    [Fact]
    public void Validate_SeveralProblems_ReturnsTheFirst()
    {
        var withoutBoth = new ReviewAgent { Name = " ", Prompt = " " };
        var withoutPrompt = new ReviewAgent { Name = "Security", Prompt = "" };

        ReviewerConfigRules.Validate(Reviewer() with { DisplayName = " " }).Should().Be("Display Name is required.");
        ReviewerConfigRules.Validate(Reviewer(withoutBoth)).Should().Be("Agent #1: Name is required.");
        ReviewerConfigRules.Validate(Reviewer(withoutPrompt, withoutBoth)).Should().Be("Agent #1 (Security): Prompt is required.");
    }

    [Fact]
    public void Validate_NullReviewer_Throws()
    {
        var act = () => ReviewerConfigRules.Validate(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("config");
    }
}
