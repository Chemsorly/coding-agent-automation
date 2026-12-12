using AwesomeAssertions;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.UnitTests.Services.Prompts;

public class BrainReviewPromptTests
{
    [Fact]
    public void BuildBrainReviewPrompt_DefinesTheSummaryCategories()
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewPrompt();

        prompt.Should().Contain("- promoted: a line you added to a skill file that was not in it before this review.");
        prompt.Should().Contain("- appended: a line that was already in the skill file, to which you added issue references.");
        prompt.Should().Contain("- retired: a line you removed from a skill file.");
        prompt.Should().Contain("- missedAgain: a line already in the skill file that you marked missed again.");
        prompt.Should().Contain("Lines you add to review/pending.md go in none of these arrays.");
    }

    [Fact]
    public void BuildBrainReviewPrompt_StatesTheSkillLineFormat()
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewPrompt();

        prompt.Should().Contain("### Skill line format");
        foreach (var rule in BrainLineFormat.SkillFileFormatRules)
            prompt.Should().Contain(rule);
    }

    [Fact]
    public void BuildBrainConsolidationRefinementPrompt_StatesTheSkillLineFormat()
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainConsolidationRefinementPrompt();

        prompt.Should().Contain("Every skill-file line you add or change keeps this format:");
        foreach (var rule in BrainLineFormat.SkillFileFormatRules)
            prompt.Should().Contain(rule);
    }

    [Fact]
    public void SkillFileFormatRules_ExampleLineIsValid()
    {
        var example = BrainLineFormat.SkillFileFormatRules[0];
        var start = example.IndexOf('`') + 1;
        var end = example.IndexOf('`', start);
        var line = example[start..end]
            .Replace("<situation>", "a flaky gate")
            .Replace("<what to do>", "rerun it once");

        BrainLineFormat.TryParseSkillLine(line, out _).Should().BeTrue();
    }
}
