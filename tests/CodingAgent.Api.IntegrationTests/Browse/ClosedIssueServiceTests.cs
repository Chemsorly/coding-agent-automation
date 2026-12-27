using CodingAgent.Api.Browse;
using CodingAgent.Api.Client;
using CodingAgent.Api.Client.Stores;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Browse;

/// <summary>
/// Issue #4585: finding the runs whose issue is closed in its issue provider. The service builds the provider from
/// the stored config and degrades every provider error to "open".
/// </summary>
public class ClosedIssueServiceTests
{
    private static ClosedIssueService ClosedIssues(Mock<IPipelineApiConfigClient> config, Mock<IProviderFactory> factory) =>
        new(new ApiProviderConfigStore(config.Object) { CacheTtlSeconds = 0 }, factory.Object);

    private static ClosedIssueService ClosedIssues(
        Mock<IPipelineApiConfigClient> config, Mock<IProviderFactory> factory, TimeProvider time) =>
        new(new ApiProviderConfigStore(config.Object) { CacheTtlSeconds = 0 }, factory.Object, time);

    private static Mock<IProviderFactory> FactoryFor(Mock<IIssueProvider> provider)
    {
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);
        return factory;
    }

    private static Mock<IPipelineApiConfigClient> ConfigWithSecrets(params ProviderConfig[] configs)
    {
        var config = new Mock<IPipelineApiConfigClient>();
        config.Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(configs);
        return config;
    }

    private static ProviderConfig IssueConfig(string id = "prov1") => new()
    {
        Id = id,
        Kind = ProviderKind.Issue,
        ProviderType = "GitHub",
        DisplayName = "P",
    };

    private static PipelineRunSummary MakeRun(
        string runId,
        string issueId,
        string? issueProviderConfigId = "prov1") => new()
        {
            RunId = runId,
            IssueIdentifier = issueId,
            IssueTitle = $"Issue {issueId}",
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-1),
            IssueProviderConfigId = issueProviderConfigId,
        };

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ReturnsOnlyRunsWhoseIssueIsClosed()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);

        var sut = ClosedIssues(config, factory);
        var result = await sut.FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1"), MakeRun("run-2", "2")], CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("run-2", result[0]);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ChecksEachIssueOncePerProvider()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "7"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);

        var sut = ClosedIssues(config, factory);
        var result = await sut.FindRunsWithClosedIssuesAsync(
            [MakeRun("run-a", "7"), MakeRun("run-b", "7", "prov1")], CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Equal("run-a", result[0]);
        Assert.Equal("run-b", result[1]);
        provider.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "7"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ProviderThrows_TreatsItsIssuesAsOpen()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider down"));
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);

        var sut = ClosedIssues(config, factory);
        var result = await sut.FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1")], CancellationToken.None);

        Assert.Empty(result);
        provider.Verify(p => p.IsIssueClosedAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_RunWithoutProviderConfig_IsTreatedAsOpen()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var factory = new Mock<IProviderFactory>();

        var sut = ClosedIssues(config, factory);
        var result = await sut.FindRunsWithClosedIssuesAsync(
            [MakeRun("run-missing-proof", "1", "other-prov")], CancellationToken.None);

        Assert.Empty(result);
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_EmptyCandidates_ReturnsEmptyWithoutLoadingConfigs()
    {
        var config = new Mock<IPipelineApiConfigClient>();
        var factory = new Mock<IProviderFactory>();

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-no-provider", "1", issueProviderConfigId: null), MakeRun("run-no-issue", "", "prov1")],
            CancellationToken.None);

        Assert.Empty(result);
        config.Verify(c => c.GetProviderConfigsWithSecretsAsync(
            It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()), Times.Never);
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ConfigLoadThrows_TreatsAllAsOpen()
    {
        var config = new Mock<IPipelineApiConfigClient>();
        config.Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("config store down"));
        var factory = new Mock<IProviderFactory>();

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1")], CancellationToken.None);

        Assert.Empty(result);
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_NullConfigList_TreatsAllAsOpen()
    {
        var config = new Mock<IPipelineApiConfigClient>();
        config.Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig>)null!);
        var factory = new Mock<IProviderFactory>();

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1")], CancellationToken.None);

        Assert.Empty(result);
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ConfigLoadCanceled_IsRethrown()
    {
        var config = new Mock<IPipelineApiConfigClient>();
        config.Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var factory = new Mock<IProviderFactory>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
                [MakeRun("run-1", "1")], CancellationToken.None));
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ProviderCreationThrows_TreatsItsIssuesAsOpen()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Throws(new InvalidOperationException("factory down"));

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1")], CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_NullProvider_TreatsItsIssuesAsOpen()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns((IIssueProvider)null!);

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1")], CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_MultipleProviderGroups_ChecksEachWithItsOwnProvider()
    {
        var config = ConfigWithSecrets(IssueConfig("prov1"), IssueConfig("prov2"));
        var first = new Mock<IIssueProvider>();
        first.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var second = new Mock<IIssueProvider>();
        second.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "prov1"))).Returns(first.Object);
        factory.Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "prov2"))).Returns(second.Object);

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1", "prov1"), MakeRun("run-2", "2", "prov2")], CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("run-1", result[0]);
        first.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()), Times.Once);
        second.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_OneProviderThrows_OtherProviderGroupStillChecked()
    {
        var config = ConfigWithSecrets(IssueConfig("prov1"), IssueConfig("prov2"));
        var broken = new Mock<IIssueProvider>();
        broken.Setup(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider down"));
        var healthy = new Mock<IIssueProvider>();
        healthy.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "prov1"))).Returns(broken.Object);
        factory.Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "prov2"))).Returns(healthy.Object);

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-broken", "1", "prov1"), MakeRun("run-healthy", "2", "prov2")], CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("run-healthy", result[0]);
        healthy.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_OneIssueCheckThrows_OtherIssuesInProviderStillChecked()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("issue check failed"));
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1"), MakeRun("run-2", "2")], CancellationToken.None);

        Assert.Single(result);
        Assert.Equal("run-2", result[0]);
        provider.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_ProviderDisposalThrows_TreatsItsIssuesAsOpen()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        provider.Setup(p => p.DisposeAsync())
            .Returns(new ValueTask(Task.FromException(new InvalidOperationException("dispose failed"))));
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);

        var result = await ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1")], CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_IssueCheckCanceled_IsRethrown()
    {
        var config = ConfigWithSecrets(IssueConfig());
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(provider.Object);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClosedIssues(config, factory).FindRunsWithClosedIssuesAsync(
                [MakeRun("run-1", "1")], CancellationToken.None));
    }

    // ── Issue #4826: answers are reused for AnswerLifetime ───────────────────

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_AskedAgainWithinFiveMinutes_UsesTheCachedAnswers()
    {
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        provider.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = FactoryFor(provider);
        var time = new FakeTimeProvider();
        var sut = ClosedIssues(ConfigWithSecrets(IssueConfig()), factory, time);
        PipelineRunSummary[] runs = [MakeRun("run-1", "1"), MakeRun("run-2", "2")];

        var first = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);
        time.Advance(ClosedIssueService.AnswerLifetime - TimeSpan.FromSeconds(1));
        var second = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);

        Assert.Equal("run-2", Assert.Single(first));
        Assert.Equal("run-2", Assert.Single(second));
        provider.Verify(p => p.IsIssueClosedAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        factory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_AskedAfterFiveMinutes_ChecksTheIssueAgain()
    {
        var provider = new Mock<IIssueProvider>();
        provider.SetupSequence(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false)
            .ReturnsAsync(true);
        var time = new FakeTimeProvider();
        var sut = ClosedIssues(ConfigWithSecrets(IssueConfig()), FactoryFor(provider), time);
        PipelineRunSummary[] runs = [MakeRun("run-1", "1")];

        var first = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);
        time.Advance(ClosedIssueService.AnswerLifetime);
        var second = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);

        Assert.Empty(first);
        Assert.Equal("run-1", Assert.Single(second));
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_FailedCheck_IsNotCached()
    {
        var provider = new Mock<IIssueProvider>();
        provider.SetupSequence(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider down"))
            .ReturnsAsync(true);
        var sut = ClosedIssues(ConfigWithSecrets(IssueConfig()), FactoryFor(provider));
        PipelineRunSummary[] runs = [MakeRun("run-1", "1")];

        var first = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);
        var second = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);

        Assert.Empty(first);
        Assert.Equal("run-1", Assert.Single(second));
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_FailedProvider_IsNotCached()
    {
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var factory = new Mock<IProviderFactory>();
        factory.SetupSequence(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Throws(new InvalidOperationException("cannot create provider"))
            .Returns(provider.Object);
        var sut = ClosedIssues(ConfigWithSecrets(IssueConfig()), factory);
        PipelineRunSummary[] runs = [MakeRun("run-1", "1")];

        var first = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);
        var second = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);

        Assert.Empty(first);
        Assert.Equal("run-1", Assert.Single(second));
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_NewIssue_OnlyTheNewOneIsChecked()
    {
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.IsIssueClosedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var sut = ClosedIssues(ConfigWithSecrets(IssueConfig()), FactoryFor(provider));

        await sut.FindRunsWithClosedIssuesAsync([MakeRun("run-1", "1")], CancellationToken.None);
        var second = await sut.FindRunsWithClosedIssuesAsync(
            [MakeRun("run-1", "1"), MakeRun("run-2", "2")], CancellationToken.None);

        // The cached answer and the fresh one are both in the result.
        Assert.Equal(["run-1", "run-2"], second);
        provider.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()), Times.Once);
        provider.Verify(p => p.IsIssueClosedAsync(
            It.Is<IssueIdentifier>(i => i.Value == "2"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FindRunsWithClosedIssuesAsync_SameIssueNumberInTwoProviders_IsCachedSeparately()
    {
        var config = ConfigWithSecrets(IssueConfig("prov1"), IssueConfig("prov2"));
        var first = new Mock<IIssueProvider>();
        first.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var second = new Mock<IIssueProvider>();
        second.Setup(p => p.IsIssueClosedAsync(It.Is<IssueIdentifier>(i => i.Value == "1"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "prov1"))).Returns(first.Object);
        factory.Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "prov2"))).Returns(second.Object);
        var sut = ClosedIssues(config, factory);
        PipelineRunSummary[] runs = [MakeRun("run-1", "1", "prov1"), MakeRun("run-2", "1", "prov2")];

        var firstAnswer = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);
        var secondAnswer = await sut.FindRunsWithClosedIssuesAsync(runs, CancellationToken.None);

        Assert.Equal("run-1", Assert.Single(firstAnswer));
        Assert.Equal("run-1", Assert.Single(secondAnswer));
    }
}
