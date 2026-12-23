using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="ProviderCacheManager"/>'s issue-provider URL-prefix map, which lets
/// the dispatch loop route cross-tracker URL dependencies.
///
/// Key behaviors under test:
/// — reconcile registers a prefix for a default-host GitHub/GitLab provider
/// — reconcile drops the prefix of a provider it no longer needs or evicts as stale
/// — auth-error eviction removes the provider's prefix
/// — dispose clears the prefix map
/// — providers without a routable default host keep a cache entry but no prefix
/// </summary>
public sealed class ProviderCacheManagerTests
{
    private const string ProviderId = "provider-1";
    private const string OtherProviderId = "provider-2";

    private static Mock<IIssueProvider> NewProviderMock()
    {
        var mock = new Mock<IIssueProvider>();
        mock.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return mock;
    }

    private static ProviderConfig Config(
        string repo = "api",
        string? apiUrl = ProviderSettingKeys.DefaultApiUrl,
        string id = ProviderId,
        string providerType = ProviderTypes.GitHub) => new()
        {
            Id = id,
            DisplayName = "GitHub provider",
            Kind = ProviderKind.Issue,
            ProviderType = providerType,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = apiUrl ?? string.Empty,
                [ProviderSettingKeys.Owner] = "acme",
                [ProviderSettingKeys.Repo] = repo,
            },
        };

    private static (ProviderCacheManager Manager, Mock<IProviderFactory> Factory) CreateManager()
    {
        var factory = new Mock<IProviderFactory>();
        factory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(() => NewProviderMock().Object);
        return (new ProviderCacheManager(factory.Object, Serilog.Core.Logger.None), factory);
    }

    private static HashSet<string> Needed(params string[] ids) => new(ids, StringComparer.Ordinal);

    [Fact]
    public async Task ReconcileIssueProvidersAsync_DefaultGitHubProvider_RegistersUrlPrefix()
    {
        var (manager, _) = CreateManager();

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        manager.IssueProviders.Should().ContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().ContainKey(ProviderId)
            .WhoseValue.Should().Be("https://github.com/acme/api/issues/");
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_ProviderNoLongerNeeded_RemovesUrlPrefix()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        await manager.ReconcileIssueProvidersAsync(Needed(), [Config()], CancellationToken.None);

        manager.IssueProviders.Should().NotContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().NotContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task EvictOnAuthErrorAsync_RemovesProviderAndUrlPrefix()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        await manager.EvictOnAuthErrorAsync(ProviderId);

        manager.IssueProviders.Should().NotContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().NotContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task DisposeAsync_ClearsUrlPrefixMap()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);
        manager.IssueProviderUrlPrefixes.Should().NotBeEmpty();

        await manager.DisposeAsync();

        manager.IssueProviders.Should().BeEmpty();
        manager.IssueProviderUrlPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_NonDefaultApiUrl_KeepsProviderWithoutPrefix()
    {
        var (manager, _) = CreateManager();

        await manager.ReconcileIssueProvidersAsync(
            Needed(ProviderId), [Config(apiUrl: "https://github.example.com/api/v3")], CancellationToken.None);

        manager.IssueProviders.Should().ContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().NotContainKey(ProviderId);
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_FactoryThrows_LeavesNoPrefixAndCompletes()
    {
        var factory = new Mock<IProviderFactory>();
        factory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Throws(new InvalidOperationException("factory failure"));
        var manager = new ProviderCacheManager(factory.Object, Serilog.Core.Logger.None);

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        manager.IssueProviders.Should().NotContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_ProviderWithoutConfig_KeepsCacheEntryWithoutPrefix()
    {
        var (manager, _) = CreateManager();
        // A provider whose config disappeared from the store is still needed this cycle, so the
        // cache keeps it but cannot derive a URL prefix for it.
        manager.IssueProviders[ProviderId] = NewProviderMock().Object;

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [], CancellationToken.None);

        manager.IssueProviders.Should().ContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().BeEmpty();
    }

    [Fact]
    public async Task EvictOnAuthErrorAsync_UnknownProvider_IsNoOp()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        await manager.EvictOnAuthErrorAsync("not-cached");

        manager.IssueProviders.Should().ContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().ContainKey(ProviderId);
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_ChangedConfig_RefreshesUrlPrefix()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "first")], CancellationToken.None);

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "second")], CancellationToken.None);

        manager.IssueProviderUrlPrefixes[ProviderId]
            .Should().Be("https://github.com/acme/second/issues/");
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_EditedConnection_ReplacesTheProvider()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "first")], CancellationToken.None);
        var before = manager.IssueProviders[ProviderId];

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "second")], CancellationToken.None);

        manager.IssueProviders[ProviderId].Should().NotBeSameAs(before);
        Mock.Get(before).Verify(p => p.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_SameSettingsInANewObject_KeepsTheProvider()
    {
        var (manager, factory) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileRepoProvidersAsync_ReplacedToken_ReplacesTheProvider()
    {
        var factory = new Mock<IProviderFactory>();
        factory
            .Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(() => new Mock<IRepositoryProvider>().Object);
        var manager = new ProviderCacheManager(factory.Object, Serilog.Core.Logger.None);

        static ProviderConfig GitLabRepo(string accessToken) => new()
        {
            Id = ProviderId,
            DisplayName = "GitLab provider",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitLab,
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.AccessToken] = accessToken },
        };

        await manager.ReconcileRepoProvidersAsync(Needed(ProviderId), [GitLabRepo("first")], CancellationToken.None);
        await manager.ReconcileRepoProvidersAsync(Needed(ProviderId), [GitLabRepo("second")], CancellationToken.None);

        factory.Verify(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_CycleAfterAnEdit_KeepsTheReplacement()
    {
        var (manager, factory) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "first")], CancellationToken.None);
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "second")], CancellationToken.None);
        var replacement = manager.IssueProviders[ProviderId];

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "second")], CancellationToken.None);

        manager.IssueProviders[ProviderId].Should().BeSameAs(replacement);
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_OneOfTwoConnectionsEdited_KeepsTheOther()
    {
        var (manager, _) = CreateManager();
        var other = Config(id: OtherProviderId);
        await manager.ReconcileIssueProvidersAsync(
            Needed(ProviderId, OtherProviderId), [Config(repo: "first"), other], CancellationToken.None);
        var before = manager.IssueProviders[OtherProviderId];

        await manager.ReconcileIssueProvidersAsync(
            Needed(ProviderId, OtherProviderId), [Config(repo: "second"), other], CancellationToken.None);

        manager.IssueProviders[OtherProviderId].Should().BeSameAs(before);
        Mock.Get(before).Verify(p => p.DisposeAsync(), Times.Never);
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_AddedSetting_ReplacesTheProvider()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);
        var before = manager.IssueProviders[ProviderId];
        var edited = Config();
        edited.Settings[ProviderSettingKeys.AccessToken] = "added";

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [edited], CancellationToken.None);

        manager.IssueProviders[ProviderId].Should().NotBeSameAs(before);
    }

    [Theory]
    [InlineData(ProviderTypes.GitLab, 2)]
    [InlineData("GITHUB", 1)]
    public async Task ReconcileIssueProvidersAsync_ProviderType_ReplacesOnlyOnAnotherType(string editedType, int creations)
    {
        var (manager, factory) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);

        await manager.ReconcileIssueProvidersAsync(
            Needed(ProviderId), [Config(providerType: editedType)], CancellationToken.None);

        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Exactly(creations));
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_ConnectionGoneAfterCreation_KeepsTheProvider()
    {
        var (manager, _) = CreateManager();
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config()], CancellationToken.None);
        var before = manager.IssueProviders[ProviderId];

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [], CancellationToken.None);

        manager.IssueProviders[ProviderId].Should().BeSameAs(before);
        Mock.Get(before).Verify(p => p.DisposeAsync(), Times.Never);
    }

    [Fact]
    public async Task ReconcileIssueProvidersAsync_InvalidEdit_DropsTheOldProviderUntilCorrected()
    {
        var (manager, factory) = CreateManager();
        factory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Settings[ProviderSettingKeys.Repo] == "invalid")))
            .Throws(new InvalidOperationException("factory failure"));
        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "first")], CancellationToken.None);
        var before = manager.IssueProviders[ProviderId];

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "invalid")], CancellationToken.None);

        Mock.Get(before).Verify(p => p.DisposeAsync(), Times.Once);
        manager.IssueProviders.Should().NotContainKey(ProviderId);
        manager.IssueProviderUrlPrefixes.Should().BeEmpty();

        await manager.ReconcileIssueProvidersAsync(Needed(ProviderId), [Config(repo: "corrected")], CancellationToken.None);

        manager.IssueProviders[ProviderId].Should().NotBeSameAs(before);
    }
}
