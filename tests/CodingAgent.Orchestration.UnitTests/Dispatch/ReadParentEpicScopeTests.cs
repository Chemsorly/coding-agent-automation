using AwesomeAssertions;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Orchestration.UnitTests.Dispatch;

/// <summary>
/// <see cref="DispatchInfrastructure.ReadParentEpicScopeAsync"/>: the claim-time read of the epic an implementation
/// run's issue is a part of. It is best effort: only the caller's own cancellation may stop the claim.
/// <see cref="DispatchInfrastructure.ReadEpicScopeAsync"/>: the claim-time read of the epic an epic review is about.
/// It is not: without the parts there is nothing to review, so every failure stops the claim.
/// </summary>
public sealed class ReadParentEpicScopeTests
{
    private const string ConfigId = "issue-prov-1";
    private const string EpicUrl = "https://github.com/acme/shop/issues/7";

    /// <summary>Fails a test instead of hanging the test run when the read does not end.</summary>
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly IssueIdentifier Part = new("42");

    private readonly Mock<IConfigurationStore> _configStore = new();
    private readonly Mock<IProviderFactory> _providerFactory = new();
    private readonly Mock<IIssueProvider> _issueProvider = new();
    private readonly Mock<Serilog.ILogger> _logger = new();

    public ReadParentEpicScopeTests()
    {
        var issueConfig = new ProviderConfig { Id = ConfigId, Kind = ProviderKind.Issue, DisplayName = "Tracker", ProviderType = "GitHub" };
        _configStore.Setup(s => s.GetProviderConfigByIdAsync(ConfigId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        _providerFactory.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(_issueProvider.Object);
    }

    [Fact]
    public async Task EpicWithOtherParts_IsReturnedWithoutDescriptions()
    {
        TrackerAnswers(Epic(OwnPart(), OtherPart()));

        var scope = await ReadAsync(Infrastructure());

        scope.Should().NotBeNull();
        scope!.Identifier.Should().Be("7");
        scope.Title.Should().Be("Rebuild the checkout");
        scope.Url.Should().Be(EpicUrl);
        scope.IsAuthorVerified.Should().BeTrue();
        scope.Parts.Should().Equal(OwnPart() with { Description = "" }, OtherPart() with { Description = "" });
        _issueProvider.Verify(p => p.DisposeAsync(), Times.Once);
        _logger.Verify(l => l.Information(It.IsAny<string>(), "42", 2, EpicUrl), Times.Once);
        VerifyNoWarning();
    }

    [Fact]
    public async Task OnlyPartOfItsEpic_ReturnsNull()
    {
        TrackerAnswers(Epic(OwnPart()));

        var scope = await ReadAsync(Infrastructure());

        scope.Should().BeNull();
        VerifyNoWarning();
    }

    [Fact]
    public async Task NoEpic_ReturnsNullWithoutAWarning()
    {
        TrackerAnswers(null);

        var scope = await ReadAsync(Infrastructure());

        scope.Should().BeNull();
        VerifyNoWarning();
    }

    [Fact]
    public async Task NoIssueProviderConfig_ReturnsNullWithoutCreatingAProvider()
    {
        var scope = await Infrastructure().ReadParentEpicScopeAsync("deleted-config", Part, _logger.Object, CancellationToken.None);

        scope.Should().BeNull();
        _providerFactory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
        VerifyNoWarning();
    }

    [Fact]
    public async Task TrackerFails_ReturnsNull()
    {
        var failure = new HttpRequestException("tracker is down");
        _issueProvider.Setup(p => p.GetParentEpicScopeAsync(Part, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var scope = await ReadAsync(Infrastructure());

        scope.Should().BeNull();
        _logger.Verify(l => l.Warning(failure, It.IsAny<string>(), "42"), Times.Once);
    }

    [Fact]
    public async Task TrackerHangs_ReturnsNull()
    {
        var providerToken = CancellationToken.None;
        // A call that never ends and ignores the token, like a provider's blocking call
        _issueProvider.Setup(p => p.GetParentEpicScopeAsync(Part, It.IsAny<CancellationToken>()))
            .Returns((IssueIdentifier _, CancellationToken token) =>
            {
                providerToken = token;
                return new TaskCompletionSource<EpicScope?>().Task;
            });

        var scope = await ReadAsync(Infrastructure(TimeSpan.FromMilliseconds(100))).WaitAsync(Guard);

        scope.Should().BeNull();
        providerToken.IsCancellationRequested.Should().BeTrue("the provider gets the token that ends the read");
        _configStore.Verify(s => s.GetProviderConfigByIdAsync(ConfigId, ProviderKind.Issue, providerToken), Times.Once);
        _logger.Verify(
            l => l.Warning(It.Is<Exception>(e => e is OperationCanceledException), It.IsAny<string>(), "42"),
            Times.Once);
    }

    [Fact]
    public async Task CallerCancels_Throws()
    {
        using var caller = new CancellationTokenSource();
        _issueProvider.Setup(p => p.GetParentEpicScopeAsync(Part, It.IsAny<CancellationToken>()))
            .Returns((IssueIdentifier _, CancellationToken _) =>
            {
                caller.Cancel();
                return new TaskCompletionSource<EpicScope?>().Task;
            });
        // Far above the guard, so only the link to the caller's token can end the read in time
        var infrastructure = Infrastructure(TimeSpan.FromMinutes(1));

        var read = () => ReadAsync(infrastructure, caller.Token).WaitAsync(Guard);

        await read.Should().ThrowAsync<OperationCanceledException>();
        VerifyNoWarning();
    }

    [Fact]
    public void EpicScopeReadTimeout_IsTenSecondsByDefault()
    {
        Infrastructure().EpicScopeReadTimeout.Should().Be(TimeSpan.FromSeconds(10));
    }

    // ── The epic of an epic review ───────────────────────────────────────────────

    [Fact]
    public async Task ReadEpicScope_CutsLongDescriptions()
    {
        var atTheLimit = OtherPart() with { Identifier = "44", Description = new string('a', 4_000) };
        var overTheLimit = OtherPart() with { Identifier = "45", Description = new string('b', 4_001) };
        using var claim = new CancellationTokenSource();
        PartsAre(claim.Token, OwnPart(), atTheLimit, overTheLimit);

        var scope = await Infrastructure().ReadEpicScopeAsync(ConfigId, EpicIssue(), claim.Token);

        scope.Identifier.Should().Be("7");
        scope.Title.Should().Be("Rebuild the checkout");
        scope.Url.Should().Be(EpicUrl);
        scope.IsAuthorVerified.Should().BeTrue();
        scope.Parts.Should().Equal(
            OwnPart(),
            atTheLimit,
            overTheLimit with { Description = new string('b', 4_000) + "\n\n…(cut)" });
        _configStore.Verify(s => s.GetProviderConfigByIdAsync(ConfigId, ProviderKind.Issue, claim.Token), Times.Once);
        _issueProvider.Verify(p => p.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task ReadEpicScope_DoesNotSplitASurrogatePair()
    {
        const string emoji = "\U0001F600"; // two UTF-16 code units
        var straddling = OtherPart() with { Identifier = "44", Description = new string('a', 3_999) + emoji };
        var endingAtTheLimit = OtherPart() with { Identifier = "45", Description = new string('b', 3_998) + emoji + "tail" };
        PartsAre(CancellationToken.None, straddling, endingAtTheLimit);

        var scope = await Infrastructure().ReadEpicScopeAsync(ConfigId, EpicIssue(), CancellationToken.None);

        scope.Parts.Select(p => p.Description).Should().Equal(
            new string('a', 3_999) + "\n\n…(cut)",
            new string('b', 3_998) + emoji + "\n\n…(cut)");
    }

    [Fact]
    public async Task ReadEpicScope_TrackerFails_Throws()
    {
        var failure = new HttpRequestException("tracker is down");
        _issueProvider.Setup(p => p.ListEpicPartsAsync(new IssueIdentifier("7"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var read = () => Infrastructure().ReadEpicScopeAsync(ConfigId, EpicIssue(), CancellationToken.None);

        (await read.Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(failure);
        _issueProvider.Verify(p => p.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task ReadEpicScope_WithoutParts_Throws()
    {
        PartsAre(CancellationToken.None);

        var read = () => Infrastructure().ReadEpicScopeAsync(ConfigId, EpicIssue(), CancellationToken.None);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("Epic 7 has no linked parts any more");
        _issueProvider.Verify(p => p.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task ReadEpicScope_WithoutTrackerConfig_Throws()
    {
        var read = () => Infrastructure().ReadEpicScopeAsync("deleted-config", EpicIssue(), CancellationToken.None);

        await read.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The tracker of epic 7 is not configured");
        _providerFactory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    /// <summary>Both reads give a run the titles of other issues, and an epic review their descriptions.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartByAnOutsideAuthor_ThatNobodyApproved_ComesWithoutItsText(bool isEpicReview)
    {
        var outside = OtherPart() with { IsAuthorVerified = false, Title = "theirs", Description = "theirs" };
        PartsAre(CancellationToken.None, OwnPart(), outside);
        TrackerAnswers(Epic(OwnPart(), outside));

        var scope = isEpicReview
            ? await Infrastructure().ReadEpicScopeAsync(ConfigId, EpicIssue(), CancellationToken.None)
            : await ReadAsync(Infrastructure());

        scope!.Parts.Select(p => p.Title).Should().Equal("Cart", OutsideText.TitleLeftOut);
        scope.Parts[1].Description.Should().Be(isEpicReview ? OutsideText.LeftOut : "");
    }

    private void PartsAre(CancellationToken ct, params EpicPart[] parts) =>
        _issueProvider.Setup(p => p.ListEpicPartsAsync(new IssueIdentifier("7"), ct)).ReturnsAsync(parts);

    private static IssueDetail EpicIssue() => new()
    {
        Identifier = "7",
        Title = "Rebuild the checkout",
        Description = "Epic text",
        Labels = [],
        Url = EpicUrl,
        IsAuthorVerified = true,
    };

    private DispatchInfrastructure Infrastructure(TimeSpan? readTimeout = null)
    {
        var tokenVending = Mock.Of<ITokenVendingService>();
        var labelService = Mock.Of<ILabelService>();
        var resolution = new DispatchResolutionService(new QualityGateResolver(), new ReviewerResolver(), _configStore.Object);

        return readTimeout is { } timeout
            ? new DispatchInfrastructure(tokenVending, _providerFactory.Object, labelService, resolution) { EpicScopeReadTimeout = timeout }
            : new DispatchInfrastructure(tokenVending, _providerFactory.Object, labelService, resolution);
    }

    private Task<EpicScope?> ReadAsync(DispatchInfrastructure infrastructure, CancellationToken ct = default) =>
        infrastructure.ReadParentEpicScopeAsync(ConfigId, Part, _logger.Object, ct);

    private void TrackerAnswers(EpicScope? scope) =>
        _issueProvider.Setup(p => p.GetParentEpicScopeAsync(Part, It.IsAny<CancellationToken>())).ReturnsAsync(scope);

    private void VerifyNoWarning() =>
        _logger.Invocations.Select(i => i.Method.Name).Should().NotContain(nameof(Serilog.ILogger.Warning));

    private static EpicScope Epic(params EpicPart[] parts) => new()
    {
        Identifier = "7",
        Title = "Rebuild the checkout",
        Url = EpicUrl,
        IsAuthorVerified = true,
        Parts = parts,
    };

    private static EpicPart OwnPart() => new()
    {
        Identifier = "42",
        Title = "Cart",
        Url = "https://github.com/acme/shop/issues/42",
        IsAuthorVerified = true,
        Description = "Cart text",
    };

    private static EpicPart OtherPart() => new()
    {
        Identifier = "43",
        Title = "Payment",
        Url = "https://github.com/acme/pay/issues/43",
        IsClosed = true,
        CloseReason = "not_planned",
        IsAuthorVerified = true,
        Description = "Payment text",
    };
}
