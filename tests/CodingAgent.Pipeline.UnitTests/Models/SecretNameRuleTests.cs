using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>Unit tests for <see cref="SecretNameRule"/>.</summary>
public class SecretNameRuleTests
{
    [Theory]
    [InlineData("TOKEN")]
    [InlineData("_token_2")]
    [InlineData("a")]
    public void IsValid_ANameAShellCanRead_IsAccepted(string name)
    {
        SecretNameRule.IsValid(name).Should().BeTrue();
    }

    [Theory]
    [InlineData("1TOKEN")]
    [InlineData("MY-TOKEN")]
    [InlineData("MY TOKEN")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("TOKEN\n")]
    public void IsValid_ANameAShellCannotRead_IsRefused(string? name)
    {
        SecretNameRule.IsValid(name).Should().BeFalse();
    }
}
