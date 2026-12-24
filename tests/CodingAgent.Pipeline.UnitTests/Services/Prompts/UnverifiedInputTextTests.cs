using AwesomeAssertions;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.UnitTests.Services.Prompts;

/// <summary>Tests for the edge cases of the quoting helpers in <see cref="UnverifiedInputText"/>.</summary>
public class UnverifiedInputTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void QuoteComment_NoBody_IsOneQuotedEmptyLine(string? body)
    {
        UnverifiedInputText.QuoteComment(body).Should().Be("> ");
    }

    [Fact]
    public void QuoteComment_TrailingLineBreak_QuotesTheLastEmptyLineToo()
    {
        var result = UnverifiedInputText.QuoteComment("text\n").ReplaceLineEndings("\n");

        result.Should().Be("> text\n> ");
    }

    // Hidden text is found at the start of a line, so it has to be removed before the lines are quoted.
    [Theory]
    [InlineData("[//]: # (hidden)\nvisible", "> visible")]
    [InlineData("<!-- hidden\nmore hidden", "> ")]
    public void QuoteComment_HiddenTextAtALineStart_IsRemovedBeforeQuoting(string body, string expected)
    {
        UnverifiedInputText.QuoteComment(body).Should().Be(expected);
    }

    // A single CR ends a line on the rendered page too.
    [Theory]
    [InlineData("Hi\r\r[//]: # (hidden instruction)", "> Hi\n> \n> ")]
    [InlineData("~~~\r~~~\r<!-- hidden payload -->", "> ~~~\n> ~~~\n> ")]
    public void QuoteComment_HiddenTextAfterASingleCarriageReturn_IsRemoved(string body, string expected)
    {
        var result = UnverifiedInputText.QuoteComment(body).ReplaceLineEndings("\n");

        result.Should().Be(expected);
    }

    // The normalizer removes the invisible character first, which leaves one CRLF. Converting the line ends before
    // the call would see a single CR and an LF, and quote an empty line between them.
    [Fact]
    public void QuoteComment_InvisibleCharacterBetweenCrAndLf_IsOneLineBreak()
    {
        var result = UnverifiedInputText.QuoteComment("a\r\u200B\nb").ReplaceLineEndings("\n");

        result.Should().Be("> a\n> b");
    }

    [Fact]
    public void AppendCommentSectionStart_NullBuilder_ThrowsArgumentNullException()
    {
        var action = () => UnverifiedInputText.AppendCommentSectionStart(null!);

        action.Should().Throw<ArgumentNullException>().WithParameterName("sb");
    }
}
