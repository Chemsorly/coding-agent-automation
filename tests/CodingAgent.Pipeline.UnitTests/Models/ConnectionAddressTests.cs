using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>Tests for <see cref="ConnectionAddress"/>: one spelling per server.</summary>
public class ConnectionAddressTests
{
    [Theory]
    [InlineData("https://gitlab.com")]
    [InlineData("https://gitlab.com/")]
    [InlineData("  https://gitlab.com  ")]
    [InlineData("https://gitlab.com:443")]
    [InlineData("https://GitLab.COM")]
    [InlineData("https://gitlab.com.")]
    [InlineData("http://gitlab.com")]
    [InlineData("http://gitlab.com:80")]
    [InlineData("https://gitlab.com:443/api/v4")]
    [InlineData("https://gitlab.com/API/V4/")]
    [InlineData("")]
    [InlineData(null)]
    public void ServerOf_EverySpellingOfOneServer_IsEqual(string? address) =>
        ConnectionAddress.ServerOf(ProviderTypes.GitLab, address).Should().Be("gitlab.com");

    [Theory]
    [InlineData("https://github.example.com/api/v3")]
    [InlineData("https://github.example.com")]
    public void ServerOf_GitHubEnterprise_IgnoresItsApiPath(string address) =>
        ConnectionAddress.ServerOf(ProviderTypes.GitHub, address).Should().Be("github.example.com");

    [Theory]
    [InlineData("https://gitlab.com:8443", "gitlab.com:8443")]
    [InlineData("https://gitlab.com.example.org", "gitlab.com.example.org")]
    [InlineData("https://example.com/gitlab/api/v4", "example.com/gitlab")]
    [InlineData("https://gitlab.com/api/v3", "gitlab.com/api/v3")]
    [InlineData("https://[2001:DB8::1]:8443", "[2001:db8::1]:8443")]
    public void ServerOf_AnotherPortHostOrPath_StaysAnotherServer(string address, string expected) =>
        ConnectionAddress.ServerOf(ProviderTypes.GitLab, address).Should().Be(expected);

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://gitlab.com")]
    [InlineData("https://")]
    public void AnAddressThatCannotBeRead_IsKeptAsText(string address)
    {
        ConnectionAddress.ServerOf(ProviderTypes.GitLab, address).Should().Be(address.TrimEnd('/'));
        ConnectionAddress.ToStore(ProviderTypes.GitLab, address).Should().Be(address.TrimEnd('/'));
    }

    [Theory]
    [InlineData(ProviderTypes.GitLab, "https://GitLab.example.com:443/api/v4/", "https://gitlab.example.com")]
    [InlineData(ProviderTypes.GitLab, "https://gitlab.example.com:8443", "https://gitlab.example.com:8443")]
    [InlineData(ProviderTypes.GitLab, null, "https://gitlab.com")]
    [InlineData(ProviderTypes.GitHub, "https://API.github.com/", "https://api.github.com")]
    [InlineData(ProviderTypes.GitHub, "https://api.github.com/api/v3", "https://api.github.com")]
    [InlineData(ProviderTypes.GitHub, "https://github.example.com/api/v3/", "https://github.example.com/api/v3")]
    [InlineData(ProviderTypes.GitHub, "https://github.example.com", "https://github.example.com/api/v3")]
    [InlineData(ProviderTypes.GitHub, " ", "https://api.github.com")]
    public void ToStore_GivesTheProvidersOneSpelling(string providerType, string? address, string expected)
    {
        ConnectionAddress.ToStore(providerType, address).Should().Be(expected);
        ConnectionAddress.ToStore(providerType, expected).Should().Be(expected, "storing twice changes nothing");
    }
}
