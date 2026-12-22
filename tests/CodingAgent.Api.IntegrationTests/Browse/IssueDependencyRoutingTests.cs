using AwesomeAssertions;
using CodingAgent.Api.Browse;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Browse;

/// <summary>
/// Issue #4627: the API-side dependency checks route URL dependencies like the dispatch loop
/// (every configured issue provider with an issue-URL prefix), for one request, disposed afterwards.
/// </summary>
public class IssueDependencyRoutingTests
{
    private static ProviderConfig GitHubConfig(string id, string? apiUrl = null) => new()
    {
        Id = id,
        Kind = ProviderKind.Issue,
        ProviderType = "GitHub",
        DisplayName = id,
        Settings = new()
        {
            [ProviderSettingKeys.ApiUrl] = apiUrl ?? ProviderSettingKeys.DefaultApiUrl,
            [ProviderSettingKeys.Owner] = "acme",
            [ProviderSettingKeys.Repo] = "api",
        },
    };

    [Fact]
    public async Task Create_MakesAProvider_OnlyForConfigsWithAnIssueUrlPrefix()
    {
        var gh = GitHubConfig("gh");
        var ghe = GitHubConfig("ghe", "https://ghe.example.test/api/v3");
        var factory = new Mock<IProviderFactory>();
        var provider = new Mock<IIssueProvider>();
        factory.Setup(f => f.CreateIssueProvider(gh)).Returns(provider.Object);

        await using var routing = IssueDependencyRouting.Create([gh, ghe], factory.Object);
        var context = routing.For(new Mock<IIssueProvider>().Object, "x");

        context.ProviderUrlPrefixes.Should().HaveCount(1);
        context.ProviderUrlPrefixes["gh"].Should().Be("https://github.com/acme/api/issues/");
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Once);
    }

    /// <summary>
    /// Issue #4853: a GitLab tracker is configured by its numeric project ID, which gives no prefix. Its provider is
    /// still needed, because it is asked whether a URL is in its tracker.
    /// </summary>
    [Fact]
    public async Task Create_GitLabTrackerWithNumericProjectId_MakesAProviderWithoutPrefix()
    {
        var gitLab = new ProviderConfig
        {
            Id = "gl",
            Kind = ProviderKind.Issue,
            ProviderType = "GitLab",
            DisplayName = "gl",
            Settings = new()
            {
                [ProviderSettingKeys.ApiUrl] = ProviderSettingKeys.DefaultGitLabApiUrl,
                [ProviderSettingKeys.AccessToken] = "token",
                [ProviderSettingKeys.ProjectId] = "42",
            },
        };
        var provider = new Mock<IIssueProvider>();
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(gitLab)).Returns(provider.Object);

        await using var routing = IssueDependencyRouting.Create([gitLab], factory.Object);
        var context = routing.For(new Mock<IIssueProvider>().Object, "x");

        context.AllProviders.Keys.Should().Equal("gl");
        context.ProviderUrlPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_WhenAProviderCannotBeCreated_SkipsIt()
    {
        var gh = GitHubConfig("gh");
        var later = GitHubConfig("later");
        var laterProvider = new Mock<IIssueProvider>();
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(gh)).Throws(new InvalidOperationException("boom"));
        factory.Setup(f => f.CreateIssueProvider(later)).Returns(laterProvider.Object);

        await using var routing = IssueDependencyRouting.Create([gh, later], factory.Object);
        var context = routing.For(new Mock<IIssueProvider>().Object, "x");

        context.AllProviders.Keys.Should().Equal("later");
        context.AllProviders["later"].Should().BeSameAs(laterProvider.Object);
        context.ProviderUrlPrefixes.Keys.Should().Equal("later");
        context.ProviderUrlPrefixes["later"].Should().Be("https://github.com/acme/api/issues/");
    }

    [Fact]
    public async Task Create_WhenAConfigCannotBeResolved_SkipsItAndKeepsLaterConfigs()
    {
        var unreadable = new ProviderConfig
        {
            Id = "unreadable",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Unreadable",
            Settings = null!,
        };
        var later = GitHubConfig("later");
        var laterProvider = new Mock<IIssueProvider>();
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(later)).Returns(laterProvider.Object);

        await using var routing = IssueDependencyRouting.Create([unreadable, later], factory.Object);
        var context = routing.For(new Mock<IIssueProvider>().Object, "x");

        context.AllProviders.Keys.Should().Equal("later");
        context.ProviderUrlPrefixes.Keys.Should().Equal("later");
        factory.Verify(f => f.CreateIssueProvider(unreadable), Times.Never);
    }

    [Fact]
    public async Task UrlDependency_OnAClosedIssue_IsReady_WithARealDependencyChecker()
    {
        var gh = GitHubConfig("gh");
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "40"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(gh)).Returns(provider.Object);
        await using var routing = IssueDependencyRouting.Create([gh], factory.Object);
        var checker = new DependencyChecker(Serilog.Core.Logger.None);
        var defaultProvider = new Mock<IIssueProvider>().Object;

        var result = await checker.CheckAsync(
            "7", "Depends on https://github.com/acme/api/issues/40",
            routing.For(defaultProvider, "default"), CancellationToken.None);

        result.IsReady.Should().BeTrue();
        result.TotalDependencies.Should().Be(1);
        result.BlockedByUrls.Should().BeEmpty();
        provider.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "40"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UrlDependency_OnAnOpenIssue_IsBlocked_WithARealDependencyChecker()
    {
        var gh = GitHubConfig("gh");
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "40"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(gh)).Returns(provider.Object);
        await using var routing = IssueDependencyRouting.Create([gh], factory.Object);
        var checker = new DependencyChecker(Serilog.Core.Logger.None);
        var defaultProvider = new Mock<IIssueProvider>().Object;

        var result = await checker.CheckAsync(
            "7", "Depends on https://github.com/acme/api/issues/40",
            routing.For(defaultProvider, "default"), CancellationToken.None);

        result.IsReady.Should().BeFalse();
        result.TotalDependencies.Should().Be(1);
        result.BlockedByUrls.Should().Equal("https://github.com/acme/api/issues/40");
        provider.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "40"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task For_WithANullArgument_ThrowsArgumentNullException(bool nullProvider)
    {
        await using var routing = IssueDependencyRouting.Create([], new Mock<IProviderFactory>().Object);
        Action act = nullProvider
            ? () => routing.For(null!, "default")
            : () => routing.For(new Mock<IIssueProvider>().Object, null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task DisposeAsync_DisposesTheCreatedProviders()
    {
        var gh = GitHubConfig("gh");
        var provider = new Mock<IIssueProvider>();
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(gh)).Returns(provider.Object);
        var routing = IssueDependencyRouting.Create([gh], factory.Object);

        await routing.DisposeAsync();

        provider.Verify(p => p.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task DisposeAsync_WhenAProviderThrows_StillDisposesTheOthers()
    {
        var gh = GitHubConfig("gh");
        var other = GitHubConfig("other");
        var throwing = new Mock<IIssueProvider>();
        throwing.Setup(p => p.DisposeAsync()).Throws(new InvalidOperationException("boom"));
        var fine = new Mock<IIssueProvider>();
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(gh)).Returns(throwing.Object);
        factory.Setup(f => f.CreateIssueProvider(other)).Returns(fine.Object);
        var routing = IssueDependencyRouting.Create([gh, other], factory.Object);

        var act = async () => await routing.DisposeAsync();

        await act.Should().NotThrowAsync();
        fine.Verify(p => p.DisposeAsync(), Times.Once);
    }
}
