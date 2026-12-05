using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Unit tests for <see cref="SecretPatternRedactor"/> pattern coverage,
/// verifying that specific secret shapes are redacted by <see cref="SecretPatternRedactor.TryRedact"/>.
/// </summary>
public class SecretPatternRedactorTests
{
    [Fact]
    public void TryRedact_AwsAccessKeyIdInKeyValuePair_IsRedacted()
    {
        // AC1: AWS_ACCESS_KEY_ID=AKIA… key-value form must be redacted.
        // This reproduces the bug reported in issue #4401: ACCESS_KEY_ID is not in the
        // KeyValueSecretRegex keyword list, so the AKIA value passed through unredacted.
        var result = SecretPatternRedactor.TryRedact("AWS_ACCESS_KEY_ID=AKIAIOSFODNN7EXAMPLE");

        result.Should().NotBeNull();
        result!.Should().NotContain("AKIAIOSFODNN7EXAMPLE",
            "AKIA-prefixed key IDs must be redacted by AwsAccessKeyIdRegex");
        // The key name must be preserved; only the secret value is replaced.
        result.Should().Contain("AWS_ACCESS_KEY_ID=",
            "non-secret context around the AKIA token must be preserved");
        result.Should().Contain("***",
            "the AKIA token must be replaced with *** not simply removed");
    }

    [Fact]
    public void TryRedact_BareAwsAccessKeyId_IsRedacted()
    {
        // AC2: a bare 20-character AKIA-prefixed token must not pass through TryRedact unchanged.
        var result = SecretPatternRedactor.TryRedact("AKIAIOSFODNN7EXAMPLE");

        result.Should().NotBeNull();
        result!.Should().NotContain("AKIAIOSFODNN7EXAMPLE",
            "bare AKIA key IDs must be redacted without a key= prefix");
        result.Should().Contain("***",
            "the AKIA token must be replaced with *** not simply removed");
    }

    [Theory]
    [InlineData("AKIAIOSFODNN7EXAMPL")]    // AKIA + 15-char suffix = 19 total (one too short)
    [InlineData("AKIAIOSFODNN7EXAMPLEX")]  // AKIA + 17-char suffix = 21 total (one too long)
    public void TryRedact_AkiaPrefixedTokenOfWrongLength_IsNotRedacted(string input)
    {
        // The {16} exact-count quantifier in AwsAccessKeyIdRegex must not match AKIA strings
        // whose suffix length is not exactly 16 alphanumeric characters. This guards against
        // relaxing the quantifier (e.g., to {15,16} or {16,}) without a test failing.
        var result = SecretPatternRedactor.TryRedact(input);

        result.Should().NotBeNull();
        result!.Should().Be(input,
            "AKIA-prefixed strings with suffix length ≠ 16 must not be redacted");
    }
}
