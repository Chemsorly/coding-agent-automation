using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for DependencyParser — validates extraction of issue dependency references
/// from issue body text using word-boundary regex matching.
/// </summary>
[Trait("Feature", "027-issue-dependency-tracking")]
public class DependencyParserTests
{
    // ─── 1. Null/empty input ────────────────────────────────────────────────────

    [Fact]
    public void Parse_NullBody_ReturnsEmptyList()
    {
        var result = DependencyParser.Parse(null);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_EmptyBody_ReturnsEmptyList()
    {
        var result = DependencyParser.Parse(string.Empty);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_WhitespaceBody_ReturnsEmptyList()
    {
        var result = DependencyParser.Parse("   \n\t  ");

        result.Should().BeEmpty();
    }

    // ─── 2. Pattern recognition ─────────────────────────────────────────────────

    [Theory]
    [InlineData("Blocked by #123", 123)]
    [InlineData("Depends on #456", 456)]
    [InlineData("Requires #789", 789)]
    [InlineData("After #42", 42)]
    public void Parse_RecognizedPattern_ReturnsNumberRef(string body, int expectedIssue)
    {
        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(expectedIssue);
    }

    // ─── 3. Case-insensitive matching ───────────────────────────────────────────

    [Theory]
    [InlineData("BLOCKED BY #10")]
    [InlineData("blocked by #10")]
    [InlineData("Blocked By #10")]
    [InlineData("DEPENDS ON #10")]
    [InlineData("depends on #10")]
    [InlineData("Depends On #10")]
    [InlineData("REQUIRES #10")]
    [InlineData("requires #10")]
    [InlineData("AFTER #10")]
    [InlineData("after #10")]
    public void Parse_CaseInsensitive_MatchesAllVariants(string body)
    {
        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(10);
    }

    // ─── 4. Multiple dependencies ───────────────────────────────────────────────

    [Fact]
    public void Parse_MultipleDependencies_ReturnsAll()
    {
        var body = """
            This issue is blocked by #10 and also depends on #20.
            It requires #30 to be done first.
            After #40 is merged, we can start.
            """;

        var result = DependencyParser.Parse(body);

        result.Should().HaveCount(4);
        result.OfType<NumberRef>().Select(r => r.Number).Should().BeEquivalentTo(new[] { 10, 20, 30, 40 });
    }

    // ─── 5. Deduplication ───────────────────────────────────────────────────────

    [Fact]
    public void Parse_DuplicateReferences_ReturnsUnique()
    {
        var body = """
            Blocked by #10
            Depends on #10
            Requires #10
            """;

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(10);
    }

    // ─── 6. Self-reference filtering ────────────────────────────────────────────

    [Fact]
    public void Parse_SelfReference_ExcludesSelf()
    {
        var body = "Blocked by #5 and depends on #10";

        var result = DependencyParser.Parse(body, selfIdentifier: 5);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(10);
    }

    [Fact]
    public void Parse_OnlySelfReference_ReturnsEmpty()
    {
        var body = "Depends on #42";

        var result = DependencyParser.Parse(body, selfIdentifier: 42);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_NullSelfIdentifier_DoesNotFilter()
    {
        var body = "Depends on #42";

        var result = DependencyParser.Parse(body, selfIdentifier: null);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(42);
    }

    // ─── 7. Non-positive integers ───────────────────────────────────────────────

    [Fact]
    public void Parse_ZeroIssueNumber_Ignored()
    {
        var body = "Depends on #0";

        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    // ─── 8. Word boundary — false positive prevention ───────────────────────────

    [Theory]
    [InlineData("I fixed this hereafter #123 was reported")]
    [InlineData("The prerequires #456 step is done")]
    [InlineData("thereafter #789 was completed")]
    public void Parse_WordContainingKeyword_DoesNotMatch(string body)
    {
        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    // ─── 9. Patterns embedded in larger text ────────────────────────────────────

    [Theory]
    [InlineData("This task is blocked by #15 and should wait.", 15)]
    [InlineData("Blocked by #7\nSome other text", 7)]
    public void Parse_PatternEmbeddedInText_Matches(string body, int expectedIssue)
    {
        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(expectedIssue);
    }

    // ─── 10. Malformed references ───────────────────────────────────────────────

    [Fact]
    public void Parse_NonNumericReference_Ignored()
    {
        var body = "Blocked by #abc";

        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_NoHashSymbol_Ignored()
    {
        var body = "Blocked by 123";

        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    // ─── 11. Whitespace flexibility ─────────────────────────────────────────────

    [Theory]
    [InlineData("Blocked  by  #100", 100)]
    [InlineData("Depends\ton\t#200", 200)]
    public void Parse_FlexibleWhitespace_Matches(string body, int expectedIssue)
    {
        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(expectedIssue);
    }

    // ─── 12. GitHub issue URL references (AC3) ──────────────────────────────────

    [Fact]
    public void Parse_GitHubIssueUrl_ReturnsUrlRef()
    {
        var body = "Blocked by https://github.com/acme/repo/issues/40";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://github.com/acme/repo/issues/40");
    }

    [Fact]
    public void Parse_GitHubIssueUrl_DependsOnKeyword_ReturnsUrlRef()
    {
        var body = "Depends on https://github.com/org/project/issues/123";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://github.com/org/project/issues/123");
    }

    // ─── 13. GitLab issue URL references (AC3) ──────────────────────────────────

    [Fact]
    public void Parse_GitLabIssueUrl_ReturnsUrlRef()
    {
        // GitLab uses /-/issues/ path separator
        var body = "Depends on https://gitlab.com/org/proj/-/issues/7";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://gitlab.com/org/proj/-/issues/7");
    }

    [Fact]
    public void Parse_GitLabIssueUrl_RequiresKeyword_ReturnsUrlRef()
    {
        var body = "Requires https://gitlab.com/mygroup/myproject/-/issues/99";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://gitlab.com/mygroup/myproject/-/issues/99");
    }

    [Fact]
    public void Parse_GitLabSubgroupIssueUrl_ReturnsUrlRef()
    {
        // GitLab subgroup URL — three path segments before /-/issues/
        // This test fails before the regex fix and passes after it (AC1).
        var body = "Blocked by https://gitlab.com/group/subgroup/project/-/issues/7";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://gitlab.com/group/subgroup/project/-/issues/7");
    }

    [Fact]
    public void Parse_GitLabFlatTwoSegmentIssueUrl_StillReturnsUrlRef()
    {
        // Regression guard: the flat two-segment case must continue to match after the regex change (AC2).
        var body = "Blocked by https://gitlab.com/group/project/-/issues/7";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://gitlab.com/group/project/-/issues/7");
    }

    [Theory]
    [InlineData("https://gitlab.com/org/proj/-/work_items/7")]
    [InlineData("https://gitlab.com/group/subgroup/project/-/work_items/7")]
    public void Parse_GitLabWorkItemUrl_ReturnsUrlRef(string url)
    {
        // gitlab.com returns the /-/work_items/ form as an issue's web_url
        var body = $"Depends on {url}";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be(url);
    }

    [Fact]
    public void Parse_GitLabGroupWorkItemUrl_Ignored()
    {
        // Group-level work items (epics) belong to no project, so no tracker can own them
        var body = "Depends on https://gitlab.com/groups/acme/-/work_items/12";

        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    // TODO: Add a test asserting that a single-segment GitLab URL
    // (https://gitlab.com/group/-/issues/7) returns an empty result.
    // The regex [^/\s]+(?:/[^/\s]+)+ requires at least two path segments, so a
    // single-segment URL should be rejected. Without a test for this boundary, a
    // future regex simplification could accidentally match single-segment URLs
    // (which are not valid GitLab issue URLs). [WARNING: TestQualityReviewer]

    // ─── 14. Mixed number and URL references ────────────────────────────────────

    [Fact]
    public void Parse_MixedNumberAndUrl_ReturnsBoth()
    {
        var body = "Blocked by #10\nDepends on https://github.com/acme/api/issues/40";

        var result = DependencyParser.Parse(body);

        result.Should().HaveCount(2);
        result.OfType<NumberRef>().Should().ContainSingle().Which.Number.Should().Be(10);
        result.OfType<UrlRef>().Should().ContainSingle()
            .Which.Url.Should().Be("https://github.com/acme/api/issues/40");
    }

    // ─── 15. Non-issue URLs are not matched ─────────────────────────────────────

    [Fact]
    public void Parse_GitHubPullRequestUrl_Ignored()
    {
        // PR URLs (/pull/) must not be matched
        var body = "Blocked by https://github.com/acme/repo/pull/40";

        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_GitLabMergeRequestUrl_Ignored()
    {
        var body = "Depends on https://gitlab.com/org/proj/-/merge_requests/7";

        var result = DependencyParser.Parse(body);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_GitLabIssueUrlWithoutDashSlash_NotMatched()
    {
        // GitLab issues require /-/issues/, not /issues/
        var body = "Depends on https://gitlab.com/org/proj/issues/7";

        var result = DependencyParser.Parse(body);

        // Not matched as a GitLab URL; also not a GitHub URL — result must be empty
        result.Should().BeEmpty();
    }

    // ─── 16. Duplicate URL deduplication ────────────────────────────────────────

    [Fact]
    public void Parse_DuplicateUrls_ReturnsUnique()
    {
        var body = """
            Blocked by https://github.com/acme/repo/issues/40
            Depends on https://github.com/acme/repo/issues/40
            """;

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://github.com/acme/repo/issues/40");
    }

    // ─── 17. Markdown code spans, fenced blocks and blockquotes are ignored (#4551) ───

    [Theory]
    [InlineData("See `Blocked by #42` for an example")]
    [InlineData("An issue with `Depends on https://github.com/acme/repo/issues/40` never dispatches")]
    public void Parse_DependencyInsideInlineCodeSpan_Ignored(string body)
    {
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_DependencyInsideDoubleBacktickCodeSpan_Ignored()
    {
        DependencyParser.Parse("Example: ``Depends on #42``").Should().BeEmpty();
    }

    [Fact]
    public void Parse_DoubleBacktickSpanContainingSingleBackticks_Ignored()
    {
        DependencyParser.Parse("``Depends on `#42` ``").Should().BeEmpty();
    }

    [Fact]
    public void Parse_MultiLineInlineCodeSpan_Ignored()
    {
        DependencyParser.Parse("`Blocked by\n#42`").Should().BeEmpty();
    }

    [Theory]
    [InlineData("```\nDepends on #42\n```")]
    [InlineData("```text\nBlocked by https://github.com/acme/repo/issues/40\n```")]
    [InlineData("Before\n\n```\nRequires #42\n```\n\nAfter")]
    [InlineData("```\r\nDepends on #42\r\n```")]
    public void Parse_DependencyInsideBacktickFence_Ignored(string body)
    {
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_DependencyInsideTildeFence_Ignored()
    {
        DependencyParser.Parse("~~~\nRequires #42\n~~~").Should().BeEmpty();
    }

    [Theory]
    [InlineData("```\ncode\n~~~\nDepends on #7\n```")]
    [InlineData("~~~\ncode\n```\nDepends on #7\n~~~")]
    public void Parse_MismatchedFenceLine_DoesNotCloseFence(string body)
    {
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_LongerClosingFence_ClosesFence()
    {
        // A closer may be longer than the opener; the dependency after it is plain text again.
        var body = "```\ncode\n````\nDepends on #7";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(7);
    }

    [Fact]
    public void Parse_ClosingFenceWithTrailingText_StaysOpen()
    {
        // "``` trailing" is not a closer, so the fence runs to the end of the body.
        DependencyParser.Parse("```\ncode\n``` trailing\nDepends on #7").Should().BeEmpty();
    }

    [Fact]
    public void Parse_UnclosedFence_MasksToEnd()
    {
        DependencyParser.Parse("```\nDepends on #42").Should().BeEmpty();
    }

    [Fact]
    public void Parse_FenceInfoStringWithBacktick_IsNotAFence()
    {
        // A backtick fence's info string cannot contain a backtick, so this is a paragraph
        // and the dependency on the next line is real.
        var body = "``` a`b\nDepends on #42";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(42);
    }

    [Fact]
    public void Parse_FenceIndentedUpToThreeSpaces_Ignored()
    {
        DependencyParser.Parse("   ```\nDepends on #42\n   ```").Should().BeEmpty();
    }

    [Fact]
    public void Parse_FenceIndentedFourSpaces_IsMasked()
    {
        // A fence-like block indented under a list item or a block is still code on the page.
        var body = "    ```\nDepends on #42\n    ```";

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Theory]
    [InlineData("> Depends on #42")]
    [InlineData("> > Blocked by #42")]
    [InlineData("  > Requires #42")]
    [InlineData(">Depends on #42")]
    public void Parse_DependencyInsideBlockquoteLine_Ignored(string body)
    {
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_BlockquoteLazyContinuation_Ignored()
    {
        // Issue #4535 shape: a quoted multi-line example whose later lines omit the ">" marker.
        var body = """
            > Example: an issue whose body says
            Depends on https://github.com/org/other/issues/40
            never dispatches.
            """;

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_BlockquoteLazyContinuationEndsAtBlankLine()
    {
        var body = "> Example\n\nDepends on #1";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(1);
    }

    [Theory]
    [InlineData("> Example\n# Heading\nDepends on #1")]
    [InlineData("> Example\n- item\nDepends on #1")]
    [InlineData("> Example\n---\nDepends on #1")]
    [InlineData("> Example\n```\ncode\n```\nDepends on #1")]
    public void Parse_BlockquoteLazyContinuationEndsAtBlockStart(string body)
    {
        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(1);
    }

    [Fact]
    public void Parse_UnclosedQuotedFence_DoesNotContinueLazyParagraph()
    {
        // The quoted fence is unclosed inside the quote; the unquoted line is outside it and real.
        var body = "> ```\n> Depends on #1\nDepends on #2";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(2);
    }

    [Theory]
    [InlineData("Blocked by `x` #42")]
    [InlineData("Blocked by `#` 42")]
    public void Parse_InlineCodeSpanBetweenKeywordAndNumber_DoesNotJoin(string body)
    {
        // A whitespace/delete mask would join the keyword and the number; the sentinel must not.
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_UnmatchedBacktickBeforeFence_DoesNotMaskPlainDependency()
    {
        var body = "`start\n```\ncode\n```\nDepends on #7 and end`";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(7);
    }

    [Fact]
    public void Parse_CodeSpanDoesNotCrossBlankLine()
    {
        var body = "`start\n\nDepends on #7 and `end`";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(7);
    }

    [Fact]
    public void Parse_EscapedBackticks_AreNotCodeSpanDelimiters()
    {
        DependencyParser.Parse("\\`Depends on #5\\`").Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(5);
    }

    [Fact]
    public void Parse_EscapedBacktick_DoesNotOpenPhantomSpan()
    {
        var body = "\\`start\nDepends on #7 and `end`";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(7);
    }

    [Fact]
    public void Parse_PlainProseSingleQuotedExample_IsStillParsed()
    {
        // Documented residual: only the generator prompt rule prevents this case.
        var body = "An issue whose body says 'Depends on https://github.com/org/other/issues/40' never dispatches.";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<UrlRef>()
            .Which.Url.Should().Be("https://github.com/org/other/issues/40");
    }

    [Fact]
    public void Parse_PrependedDependencyAboveUnclosedFence_StillParsed()
    {
        // CreateSubIssuesStep prepends the resolver's plain "Depends on #N" line above the body.
        var body = "Depends on #2\n\n```\nDepends on #3";

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(2);
    }

    [Fact]
    public void Parse_PlainDependencyLineOutsideFencedExample_StillParsed()
    {
        var body = """
            Blocked by #7

            ```
            Depends on #99
            ```
            """;

        var result = DependencyParser.Parse(body);

        result.Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(7);
    }

    [Fact]
    public void Parse_DependencyAfterClosedFence_IsParsed()
    {
        var body = "```\ncode\n```\nDepends on #12";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(12);
    }

    [Fact]
    public void Parse_InlineCodeSpanInsideListItem_Ignored()
    {
        // Inside a list item, four spaces is ordinary item content, so the span is rendered as code.
        var body = """
            1. Verify:
                An issue with `Depends on https://github.com/org/other/issues/40` never dispatches.
            """;

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Theory]
    [InlineData("1. item\n\n    Example `Depends on #42` here")]
    [InlineData("1. item\r\n\r\n    Example `Depends on #42` here")]
    [InlineData("1. item\n   \n    Example `Depends on #42` here")]
    public void Parse_InlineCodeSpanInListContinuationAfterBlankLine_Ignored(string body)
    {
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_TildeFenceInsideListItem_Ignored()
    {
        var body = """
            - Example:

                ~~~
                Depends on https://github.com/org/other/issues/40
                ~~~
            """;

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_BacktickFenceWithBlankLineInsideListItem_Ignored()
    {
        var body = """
            1. Check:

                ```
                Depends on #40

                ```
            """;

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_FenceOpenedOnListItemMarkerLine_Ignored()
    {
        var body = """
            - ```
              Depends on #42
              ```
            """;

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_BlockquoteInsideListItem_Ignored()
    {
        var body = """
            - Example:

                > Depends on #42
            """;

        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Depends on https://github.com/acme/repo/issues/4`0`")]
    [InlineData("Blocked by #4`2`")]
    public void Parse_ReferenceTruncatedByInlineCodeSpan_IsNotReported(string body)
    {
        // Masking the code span must not turn .../issues/4`0` into a valid reference to issue 4.
        DependencyParser.Parse(body).Should().BeEmpty();
    }

    [Fact]
    public void Parse_ReferenceContainingMaskedRegion_IsNotReported()
    {
        DependencyParser.Parse("Depends on https://github.com/acme/re`po`/issues/40").Should().BeEmpty();
    }

    [Fact]
    public void Parse_ClosedQuotedFence_EndsAtItsCloser()
    {
        var body = "> ```\n> Depends on #1\n> ```\nDepends on #2";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(2);
    }

    [Fact]
    public void Parse_CodeSpanContentEndingInBackslash_ClosesAtTheBacktick()
    {
        // Backslashes are literal inside a code span, so the backtick after "temp\" closes it.
        var body = "Use `C:\\temp\\` for the log\nDepends on #42\nSee `README` for details.";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(42);
    }

    [Fact]
    public void Parse_DependencyInsideIndentedCodeBlock_IsStillParsed()
    {
        // Documented residual: four-space indented code blocks are not masked.
        var body = "    Depends on #42";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(42);
    }

    [Fact]
    public void Parse_DependencyInsideIndentedCodeBlockAfterParagraph_IsStillParsed()
    {
        // Same residual in the middle of a body: after a blank line, four spaces start indented code.
        var body = "text\n\n    Depends on #42";

        DependencyParser.Parse(body).Should().ContainSingle()
            .Which.Should().BeOfType<NumberRef>()
            .Which.Number.Should().Be(42);
    }
}
