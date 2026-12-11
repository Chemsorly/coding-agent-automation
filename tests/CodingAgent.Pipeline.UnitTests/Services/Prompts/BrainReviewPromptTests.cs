using AwesomeAssertions;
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
}
