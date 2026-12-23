using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.UnitTests.Services.Prompts;

/// <summary>
/// The prompts state the two rules <see cref="BrainReviewValidator"/> checks for <c>review/pending.md</c>:
/// the marker on the first line and the line limit.
/// </summary>
public class BrainReviewPendingFilePromptTests
{
    private const string SkillFileRepairScope =
        "Fix only this problem, in the file named above. Keep the meaning of every line. Remove lines only to get under a budget. Do not edit inbox files, `review/pending.md` or any other file.";

    [Fact]
    public void ReviewPrompt_NamesTheMarkerAndTheLimitOfThePendingFile()
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewPrompt();

        prompt.Should().Contain(
            $"- The first line of `{BrainLayout.PendingPath}` is exactly `{BrainLayout.PendingMarker}`. After it the file holds at most {BrainLayout.PendingMaxLines} non-blank lines.");
    }

    [Fact]
    public void PendingFileThatFollowsTheReviewPrompt_PassesTheValidator()
    {
        var (marker, maxLines) = ReadPendingRule(ConsolidationPromptBuilder.BuildBrainReviewPrompt());

        ValidatePendingFile(PendingFile(marker, maxLines)).IsValid.Should().BeTrue();
        ValidatePendingFile(PendingFile(marker, maxLines + 1)).Reason
            .Should().Be(BrainReviewRefusalReasons.PendingInvalid, "the prompt names the highest number of lines that passes");
    }

    [Fact]
    public void RepairPrompt_ForPendingInvalid_AllowsThePendingFileAndNamesBothRules()
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewRepairPrompt(
            BrainReviewRefusalReasons.PendingInvalid, BrainLayout.PendingPath);

        prompt.Should().Contain($"Fix only this problem, in `{BrainLayout.PendingPath}`.");
        prompt.Should().NotContain(SkillFileRepairScope);
        prompt.Should().Contain($"The first line is exactly `{BrainLayout.PendingMarker}`");
        prompt.Should().Contain($"at most {BrainLayout.PendingMaxLines} non-blank lines");
        prompt.Should().Contain("the oldest first", "the agent has to know which entries go when the file is over the limit");
    }

    [Fact]
    public void RepairPrompt_ForPendingInvalid_LeavesOutTheSkillFileRules()
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewRepairPrompt(
            BrainReviewRefusalReasons.PendingInvalid, BrainLayout.PendingPath);

        prompt.Should().NotContain(BrainLayout.SkillMarker, "another marker for the first line would contradict the rule for this file");
        prompt.Should().NotContain("### Skill line format");
    }

    [Theory]
    [InlineData(BrainReviewRefusalReasons.InvalidLine)]
    [InlineData(BrainReviewRefusalReasons.MissingMarker)]
    [InlineData(BrainReviewRefusalReasons.OverBudget)]
    [InlineData(BrainReviewRefusalReasons.SharedLineContent)]
    public void RepairPrompt_ForASkillFileReason_StillForbidsThePendingFile(string reason)
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewRepairPrompt(reason, BrainLayout.GeneralSkillPath);

        prompt.Should().Contain(SkillFileRepairScope);
        prompt.Should().NotContain(BrainLayout.PendingMarker);
    }

    [Fact]
    public void PendingInvalid_IsRepairable()
        => BrainReviewRefusalReasons.Repairable.Should().Contain(BrainReviewRefusalReasons.PendingInvalid);

    /// <summary>Reads the rule from the prompt text, as the agent does, not from the constants.</summary>
    private static (string Marker, int MaxLines) ReadPendingRule(string prompt)
    {
        var rule = Regex.Match(prompt, @"- The first line of `review/pending\.md` is exactly `(?<marker>[^`]+)`\. After it the file holds at most (?<max>\d+) non-blank lines\.",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        rule.Success.Should().BeTrue("the review prompt states the rule for review/pending.md");
        return (rule.Groups["marker"].Value, int.Parse(rule.Groups["max"].Value, CultureInfo.InvariantCulture));
    }

    private static string PendingFile(string marker, int entries)
        => marker + "\n\n" + string.Concat(Enumerable.Range(1, entries).Select(n => $"- cause {n} (#{n})\n"));

    private static BrainReviewValidationResult ValidatePendingFile(string content)
        => BrainReviewValidator.Validate(new BrainReviewValidationInput(
            [new BrainPathChange(BrainLayout.PendingPath, BrainPathChangeKind.Modified)],
            HeadContents: new Dictionary<string, string?>(),
            NewContents: new Dictionary<string, string?> { [BrainLayout.PendingPath] = content },
            GroupRepositoryNames: [],
            SummaryJson: "{}"));
}
