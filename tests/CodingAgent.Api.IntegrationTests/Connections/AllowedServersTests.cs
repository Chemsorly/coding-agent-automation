using AwesomeAssertions;
using CodingAgent.Api.Connections;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Tests for <see cref="AllowedServers"/>: which address a project admin may connect to.</summary>
public class AllowedServersTests
{
    private const string AddressRule =
        "The API URL must be an https address without a user name, a path or a query, for example https://gitlab.example.com.";

    private static AllowedServers Servers(params string?[] configured) => new(configured);

    private static string NotAllowed(string server) =>
        $"The server '{server}' is not allowed. Ask a global admin to add it to the allowed servers.";

    [Theory]
    [InlineData(ProviderTypes.GitHub, "https://api.github.com")]
    [InlineData(ProviderTypes.GitHub, "https://API.github.com:443/")]
    [InlineData(ProviderTypes.GitHub, "")]
    [InlineData(ProviderTypes.GitLab, "https://gitlab.com")]
    [InlineData(ProviderTypes.GitLab, " https://gitlab.com/api/v4/ ")]
    [InlineData(ProviderTypes.GitLab, null)]
    public void WithoutAList_ThePublicServersAreAllowed(string type, string? address) =>
        Servers().Refusal(type, address).Should().BeNull();

    [Theory]
    [InlineData("https://gitlab.com.example.org", "gitlab.com.example.org")]
    [InlineData("https://gitlab.com:8443", "gitlab.com:8443")]
    [InlineData("https://git.example.com", "git.example.com")]
    [InlineData("https://127.0.0.1", "127.0.0.1")]
    [InlineData("https://[::1]:8443", "[::1]:8443")]
    [InlineData("https://169.254.169.254/latest", "169.254.169.254")]
    public void AnotherServer_IsRefusedWithItsName(string address, string server) =>
        Servers("git.example.com:8443").Refusal(ProviderTypes.GitLab, address).Should().Be(NotAllowed(server));

    [Theory]
    [InlineData("http://gitlab.com")]
    [InlineData("ftp://gitlab.com")]
    [InlineData("gitlab.com")]
    [InlineData("not a url")]
    [InlineData("https://user:secret@gitlab.com")]
    [InlineData("https://gitlab.com@")]
    [InlineData("https://gitlab.com?x=1")]
    [InlineData("https://gitlab.com/#x")]
    [InlineData("https://gitlab.com/some/path")]
    [InlineData("https://gitlab.com/some/api/v4")]
    [InlineData("https://gitlab.com/api/v3")]
    [InlineData("https://gitlab.com%2eexample.org")]
    public void AnAddressWithMoreThanTheServer_IsRefused(string address) =>
        Servers().Refusal(ProviderTypes.GitLab, address).Should().Be(AddressRule);

    [Theory]
    [InlineData("git.example.com", "https://GIT.example.com/api/v4")]
    [InlineData("GIT.example.com.", "https://git.example.com")]
    [InlineData("git.example.com:443", "https://git.example.com")]
    [InlineData("git.example.com:8443", "https://git.example.com:8443")]
    [InlineData("[2001:db8::1]:8443", "https://[2001:DB8::1]:8443")]
    public void AListedServer_IsAllowedWithItsPort(string entry, string address) =>
        Servers(entry).Refusal(ProviderTypes.GitLab, address).Should().BeNull();

    [Fact]
    public void AGitHubEnterpriseServer_IsAllowedWithItsApiPath()
    {
        var servers = Servers("github.example.com");

        servers.Refusal(ProviderTypes.GitHub, "https://github.example.com/api/v3").Should().BeNull();
        servers.Refusal(ProviderTypes.GitHub, "https://github.example.com").Should().BeNull();
        servers.Refusal(ProviderTypes.GitLab, "https://github.example.com/api/v3").Should().Be(AddressRule);
    }

    [Theory]
    [InlineData("https://git.example.com")]
    [InlineData("git.example.com/gitlab")]
    [InlineData("git.example.com/")]
    [InlineData("user@git.example.com")]
    [InlineData("")]
    [InlineData(null)]
    public void AnEntryThatIsNoServer_AddsNothing(string? entry) =>
        Servers(entry).Addresses.Should().Equal("https://api.github.com", "https://gitlab.com");

    [Fact]
    public void Addresses_AreWhatAUserEnters() =>
        Servers("git.example.com:8443").Addresses
            .Should().Equal("https://api.github.com", "https://gitlab.com", "https://git.example.com:8443");

    [Fact]
    public void TheList_ComesFromTheHelmValue()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Connections:AllowedServers:0"] = "git.example.com",
            ["Connections:AllowedServers:1"] = "github.example.com",
        }).Build();

        AllowedServers.From(configuration).Addresses.Should().EndWith(["https://git.example.com", "https://github.example.com"]);
        AllowedServers.From(new ConfigurationBuilder().Build()).Addresses.Should().HaveCount(2);
    }
}
