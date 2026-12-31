using AwesomeAssertions;
using CodingAgent.Web;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests;

public class UiFormattersTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Truncate_NullOrEmpty_ReturnsEmpty(string? value)
    {
        UiFormatters.Truncate(value, 10).Should().Be(string.Empty);
    }

    [Theory]
    [InlineData(AgentLabels.EpicInProgress, "label-agent-state-epic")]
    [InlineData(AgentLabels.Review, "label-agent-review")]
    public void GetLabelClass_HasAClassPerLabel(string label, string expected)
    {
        UiFormatters.GetLabelClass(label).Should().Be(expected);
    }

    [Fact]
    public void Truncate_ShortString_ReturnsUnchanged()
    {
        UiFormatters.Truncate("hello", 10).Should().Be("hello");
    }

    [Fact]
    public void Truncate_ExactLength_ReturnsUnchanged()
    {
        UiFormatters.Truncate("1234567890", 10).Should().Be("1234567890");
    }

    [Fact]
    public void Truncate_LongString_TruncatesWithEllipsis()
    {
        UiFormatters.Truncate("12345678901", 10).Should().Be("1234567...");
    }

    [Fact]
    public void Truncate_OutputLength_EqualsMaxLength()
    {
        var result = UiFormatters.Truncate("This is a long string that should be truncated", 20);
        result.Length.Should().Be(20);
    }

    [Fact]
    public void TruncateUnicode_ShortString_ReturnsUnchanged()
    {
        UiFormatters.TruncateUnicode("hello", 10).Should().Be("hello");
    }

    [Fact]
    public void TruncateUnicode_ExactLength_ReturnsUnchanged()
    {
        UiFormatters.TruncateUnicode("1234567890", 10).Should().Be("1234567890");
    }

    [Fact]
    public void TruncateUnicode_LongString_TruncatesWithUnicodeEllipsis()
    {
        UiFormatters.TruncateUnicode("12345678901", 10).Should().Be("1234567890…");
    }

    [Fact]
    public void TruncateUnicode_OutputLength_IsMaxLengthPlusOne()
    {
        var result = UiFormatters.TruncateUnicode("This is a long string", 10);
        result.Length.Should().Be(11); // maxLength chars + 1 Unicode ellipsis
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TruncateUnicode_NullOrEmpty_ReturnsEmpty(string? value)
    {
        UiFormatters.TruncateUnicode(value, 10).Should().Be(string.Empty);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("1234567890", "1234567890")]
    [InlineData("12345678901", "123456789…")]
    public void TruncateToFit_CountsTheEllipsisTowardsTheMaximumLength(string value, string expected)
    {
        UiFormatters.TruncateToFit(value, 10).Should().Be(expected);
    }

    [Fact]
    public void TruncateToFit_Null_Throws()
    {
        var act = () => UiFormatters.TruncateToFit(null!, 10);

        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(30, "just now")]
    [InlineData(-30, "just now")]
    [InlineData(-59, "just now")]
    [InlineData(-60, "1m ago")]
    [InlineData(-3 * 3600, "3h ago")]
    [InlineData(-2 * 86400, "2d ago")]
    public void FormatTimeAgoCoarse_SaysJustNowUnderOneMinute(int offsetSeconds, string expected)
    {
        var timestamp = DateTimeOffset.UtcNow.AddSeconds(offsetSeconds);

        UiFormatters.FormatTimeAgoCoarse(timestamp).Should().Be(expected);
    }

    [Theory]
    [InlineData(-5, "0s")]
    [InlineData(0, "0s")]
    [InlineData(59.9, "59s")]
    [InlineData(60, "1m 0s")]
    [InlineData(3599, "59m 59s")]
    [InlineData(3600, "1h 0m")]
    [InlineData(93784, "26h 3m")]
    public void FormatElapsed_ReturnsExpected(double seconds, string expected)
    {
        UiFormatters.FormatElapsed(TimeSpan.FromSeconds(seconds)).Should().Be(expected);
    }

    [Fact]
    public void FormatTimeAgo_TimestampInTheFuture_ShowsZeroSeconds()
    {
        UiFormatters.FormatTimeAgo(DateTimeOffset.UtcNow.AddSeconds(30)).Should().Be("0s ago");
    }

    [Fact]
    public void FormatTimeAgo_Seconds()
    {
        var timestamp = DateTimeOffset.UtcNow.AddSeconds(-30);
        UiFormatters.FormatTimeAgo(timestamp).Should().Be("30s ago");
    }

    [Fact]
    public void FormatTimeAgo_Minutes()
    {
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);
        UiFormatters.FormatTimeAgo(timestamp).Should().Be("5m ago");
    }

    [Fact]
    public void FormatTimeAgo_Hours()
    {
        var timestamp = DateTimeOffset.UtcNow.AddHours(-3);
        UiFormatters.FormatTimeAgo(timestamp).Should().Be("3h ago");
    }

    [Fact]
    public void FormatTimeAgo_Days()
    {
        var timestamp = DateTimeOffset.UtcNow.AddDays(-2);
        UiFormatters.FormatTimeAgo(timestamp).Should().Be("2d ago");
    }

    [Fact]
    public void FormatRunType_Consolidation_ReturnsConsolidationString()
    {
        // Acceptance criterion: FormatRunType(PipelineRunType.Consolidation) must NOT return "Implementation"
        var result = UiFormatters.FormatRunType(PipelineRunType.Consolidation);
        result.Should().Be("Consolidation",
            because: "Consolidation is a distinct run type and must not fall through to the Implementation default");
    }

    [Theory]
    [InlineData(ConsolidationRunType.RefactoringDetection, "my-template", null, "Refactoring scan · my-template")]
    [InlineData(ConsolidationRunType.RefactoringDetection, null, "tpl-1", "Refactoring scan · tpl-1")]
    [InlineData(ConsolidationRunType.BrainConsolidation, "my-template", null, "Brain consolidation · my-template")]
    [InlineData(null, null, null, "Consolidation")]
    public void FormatConsolidationTitle_ReturnsExpected(ConsolidationRunType? type, string? templateName, string? templateId, string expected)
    {
        UiFormatters.FormatConsolidationTitle(type, templateName, templateId).Should().Be(expected);
    }

    [Theory]
    [InlineData(ConsolidationRunType.BrainConsolidation, "Brain Consolidation")]
    [InlineData(ConsolidationRunType.RefactoringDetection, "Refactoring Scan")]
    [InlineData(null, "Consolidation")]
    public void FormatConsolidationType_ReturnsExpected(ConsolidationRunType? type, string expected)
    {
        UiFormatters.FormatConsolidationType(type).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, 100, "0")]
    [InlineData(99, 100, "99")]
    [InlineData(100, 100, "100+")]
    public void FormatCappedCount_ShowsPlusOnlyAtTheLimit(int count, int limit, string expected)
    {
        UiFormatters.FormatCappedCount(count, limit).Should().Be(expected);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static PipelineRunSummary RunSummary(
        string issueIdentifier,
        string issueTitle,
        PipelineRunType runType = PipelineRunType.Implementation,
        ConsolidationRunType? consolidationType = null,
        string? consolidationTemplateName = null) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = issueIdentifier,
            IssueTitle = issueTitle,
            RunType = runType,
            ConsolidationType = consolidationType,
            ConsolidationTemplateName = consolidationTemplateName,
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow,
        };

    [Fact]
    public void FormatRunTitle_ConsolidationRun_ShowsKindAndTemplate()
    {
        var run = RunSummary(
            "consolidation:brain:x",
            "Brain Consolidation",
            PipelineRunType.Consolidation,
            ConsolidationRunType.BrainConsolidation,
            "api");

        UiFormatters.FormatRunTitle(run).Should().Be("Brain consolidation · api");
    }

    [Fact]
    public void FormatRunTitle_OperatorTriage_ShowsOnlyTheTitle()
    {
        var run = RunSummary(
            TriageConstants.IssueIdentifierFor(Guid.NewGuid()),
            "Login fails",
            PipelineRunType.Triage);

        UiFormatters.FormatRunTitle(run).Should().Be("Login fails");
    }

    [Fact]
    public void FormatRunTitle_ReviewRun_PrefixesPr()
    {
        var run = RunSummary("12", "Bump deps", PipelineRunType.Review);

        UiFormatters.FormatRunTitle(run).Should().Be("PR #12 Bump deps");
    }

    [Fact]
    public void FormatRunTitle_ReworkRun_PrefixesPr()
    {
        var run = RunSummary("12", "Bump deps", PipelineRunType.Rework);

        UiFormatters.FormatRunTitle(run).Should().Be("PR #12 Bump deps");
    }

    [Fact]
    public void FormatRunType_Rework_IsPrRework()
    {
        UiFormatters.FormatRunType(PipelineRunType.Rework).Should().Be("PR Rework");
    }

    [Fact]
    public void FormatRunType_EpicReview_IsEpicReview()
    {
        UiFormatters.FormatRunType(PipelineRunType.EpicReview).Should().Be("Epic Review");
    }

    [Fact]
    public void GetLabelClass_Rework_LooksLikeTheNextLabel()
    {
        UiFormatters.GetLabelClass(AgentLabels.Rework).Should().Be("label-agent-next");
    }

    [Fact]
    public void FormatRunTitle_ImplementationRun_ShowsNumberAndTitle()
    {
        var run = RunSummary("42", "Fix login");

        UiFormatters.FormatRunTitle(run).Should().Be("#42 Fix login");
    }

    // ── StripMarkdown tests (AC6: drawer preview renders plain text) ──────────

    [Fact]
    public void StripMarkdown_BoldAsterisks_Stripped()
    {
        UiFormatters.StripMarkdown("**bold** text").Should().Be("bold text");
    }

    [Fact]
    public void StripMarkdown_ItalicAsterisks_Stripped()
    {
        UiFormatters.StripMarkdown("*italic* text").Should().Be("italic text");
    }

    [Fact]
    public void StripMarkdown_InlineCode_Stripped()
    {
        UiFormatters.StripMarkdown("`code` span").Should().Be("code span");
    }

    [Fact]
    public void StripMarkdown_BlockquotePrefix_Stripped()
    {
        UiFormatters.StripMarkdown("> blockquote").Should().Be("blockquote");
    }

    [Fact]
    public void StripMarkdown_UnorderedListHyphen_Stripped()
    {
        UiFormatters.StripMarkdown("- list item").Should().Be("list item");
    }

    [Fact]
    public void StripMarkdown_UnorderedListAsterisk_Stripped()
    {
        // TODO [WARNING]: The interaction between the italic-strip pass and a line starting with
        // "* " followed by text containing "*emphasis*" is untested. The pass order (bold → italic
        // → code → blockquote → list) is load-bearing: italic runs first, so "*word* rest" becomes
        // "word rest" before the list-marker pass fires. If the order were reversed the list-marker
        // pass would incorrectly treat "*word*" as a list marker. Add a test covering
        // "* item with *emphasis*" → "item with emphasis" to pin this ordering dependency and
        // prevent a silent regression if the passes are ever reordered.
        UiFormatters.StripMarkdown("* list item").Should().Be("list item");
    }

    [Fact]
    public void StripMarkdown_Url_Preserved()
    {
        // TODO [WARNING]: This test input contains no markdown metacharacters (no *, `, >), so it
        // would pass even if the regexes were wildly over-eager. A meaningful URL-preservation
        // test would use a URL that overlaps with markdown syntax, e.g. a URL containing asterisks
        // in its path or a Markdown link "[text](url)", to prove stripping does not corrupt it.
        // URLs must NOT be stripped — https:// contains no markdown syntax
        UiFormatters.StripMarkdown("See https://example.com/path for details").Should()
            .Be("See https://example.com/path for details");
    }

    [Fact]
    public void StripMarkdown_PlainText_Unchanged()
    {
        UiFormatters.StripMarkdown("just plain text").Should().Be("just plain text");
    }

    [Fact]
    public void StripMarkdown_Empty_ReturnsEmpty()
    {
        // TODO [WARNING]: Null input is not covered. The implementation returns early via
        // string.IsNullOrEmpty (returning null for a null input) despite the method signature
        // being non-nullable string. Per project convention (see Truncate_NullOrEmpty_ReturnsEmpty),
        // both null and empty should be tested. Add a StripMarkdown_Null_ReturnsEmpty test to
        // match the convention and to clarify the expected behaviour for null callers.
        UiFormatters.StripMarkdown("").Should().Be("");
    }

    [Fact]
    public void StripMarkdown_Combined_Stripped()
    {
        UiFormatters.StripMarkdown("**bold** and `code` and *italic*").Should().Be("bold and code and italic");
    }
}
