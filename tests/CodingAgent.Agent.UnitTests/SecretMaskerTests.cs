using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="SecretMasker"/>.
/// </summary>
public class SecretMaskerTests
{
    [Fact]
    public void Mask_NullOutput_ThrowsArgumentNullException()
    {
        var act = () => SecretMasker.Mask(null!, new Dictionary<string, string>());
        act.Should().Throw<ArgumentNullException>().WithParameterName("output");
    }

    [Fact]
    public void Mask_NullSecrets_ThrowsArgumentNullException()
    {
        var act = () => SecretMasker.Mask("output", null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("secrets");
    }

    [Fact]
    public void Mask_EmptySecrets_ReturnsOutputUnchanged()
    {
        var result = SecretMasker.Mask("some output", new Dictionary<string, string>());
        result.Should().Be("some output");
    }

    [Fact]
    public void Mask_ShortValue_NotMasked()
    {
        var secrets = new Dictionary<string, string> { ["KEY"] = "abc" };
        var result = SecretMasker.Mask("value is abc here", secrets);
        result.Should().Be("value is abc here");
    }

    [Fact]
    public void Mask_ExactlyFourChars_IsMasked()
    {
        var secrets = new Dictionary<string, string> { ["KEY"] = "abcd" };
        var result = SecretMasker.Mask("value is abcd here", secrets);
        result.Should().Be("value is *** here");
    }

    [Fact]
    public void Mask_LongValue_IsMasked()
    {
        var secrets = new Dictionary<string, string> { ["TOKEN"] = "my-secret-token" };
        var result = SecretMasker.Mask("auth: my-secret-token", secrets);
        result.Should().Be("auth: ***");
    }

    [Fact]
    public void Mask_MultipleSecrets_AllLongOnesMasked()
    {
        var secrets = new Dictionary<string, string>
        {
            ["A"] = "secret-alpha",
            ["B"] = "secret-beta",
            ["C"] = "ab" // short — not masked
        };
        var result = SecretMasker.Mask("secret-alpha and secret-beta and ab", secrets);
        result.Should().Be("*** and *** and ab");
    }

    [Fact]
    public void Mask_MultipleOccurrences_AllReplaced()
    {
        var secrets = new Dictionary<string, string> { ["KEY"] = "token123" };
        var result = SecretMasker.Mask("token123 appears token123 twice", secrets);
        result.Should().Be("*** appears *** twice");
    }

    [Theory]
    [InlineData("abcd1234", "abcd1234-prod")]
    [InlineData("abcd1234-prod", "abcd1234")]
    public void Mask_OneSecretIsPartOfAnother_LeavesNoRemainder(string first, string second)
    {
        var secrets = new Dictionary<string, string> { ["FIRST"] = first, ["SECOND"] = second };
        var result = SecretMasker.Mask("login abcd1234-prod or abcd1234", secrets);
        result.Should().Be("login *** or ***");
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("false")]
    [InlineData("FALSE")]
    public void Mask_BooleanValue_NotMasked(string value)
    {
        var secrets = new Dictionary<string, string> { ["KEY"] = value };
        var result = SecretMasker.Mask($"returns {value} here", secrets);
        result.Should().Be($"returns {value} here");
    }

    [Theory]
    [InlineData(" true ")]
    [InlineData("false\n")]
    [InlineData("\tTrue")]
    public void Mask_WhitespacePaddedBoolean_IsMasked(string value)
    {
        var secrets = new Dictionary<string, string> { ["KEY"] = value };
        var result = SecretMasker.Mask($"returns {value} here", secrets);
        result.Should().Be("returns *** here");
    }

    [Fact]
    public void Mask_ValueThatContainsTrue_IsMasked()
    {
        var secrets = new Dictionary<string, string> { ["KEY"] = "true-token-1" };
        var result = SecretMasker.Mask("returns true-token-1 here", secrets);
        result.Should().Be("returns *** here");
    }
}
