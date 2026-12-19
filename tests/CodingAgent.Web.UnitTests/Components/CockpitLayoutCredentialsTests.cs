using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Layout;
using CodingAgent.Web.Models;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Issue #4713: the cockpit layout loads, renders and refreshes the top-bar credential pill.</summary>
public sealed class CockpitLayoutCredentialsTests : BunitContext
{
    private readonly Mock<IUiConfigClient> _uiConfig = new();
    private readonly Mock<IUiRunClient> _runHistory = new();
    private readonly Mock<IJSRuntime> _js = new();
    private readonly Mock<IUiCredentialsClient> _credentials = new();
    private readonly CockpitState _state = new();
    private readonly CapturingLogger<CockpitLayout> _logger = new();

    public CockpitLayoutCredentialsTests()
    {
        _uiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>());
        _runHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });
        _js.Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()))
            .ReturnsAsync((string?)null);

        Services.AddSingleton(Mock.Of<IPipelineApiConfigClient>());
        Services.AddSingleton(_uiConfig.Object);
        Services.AddSingleton(_runHistory.Object);
        Services.AddSingleton(Mock.Of<IUiTriageClient>());
        Services.AddSingleton(_state);
        Services.AddSingleton(new VersionWatch());
        Services.AddSingleton<IFaroService>(Mock.Of<IFaroService>());
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new NotificationFaroBridge(
            sp.GetRequiredService<NotificationService>(), sp.GetRequiredService<IFaroService>()));
        Services.AddSingleton<IUiHealthClient>(new FakeUiHealthClient());
        Services.AddSingleton(Mock.Of<IUiSettingsClient>(s =>
            s.GetFirstRunStateAsync(It.IsAny<CancellationToken>()) ==
                Task.FromResult(new UiFirstRunState(true, false))));
        Services.AddSingleton(TestUtilities.UiAgentClientStub.With().Object);
        Services.AddSingleton(_js.Object);
        Services.AddSingleton(new BuildInfo());
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton<ILogger<CockpitLayout>>(_logger);
        Services.AddSingleton(_credentials.Object);
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
    }

    private static UiAgentCredential Credential(
        string credential, string displayName, bool paused = false, bool routed = true) =>
        new(
            credential,
            displayName,
            paused,
            paused ? CredentialPauseReasons.Manual : null,
            paused ? CredentialPauseSources.Manual : null,
            paused ? new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero) : null,
            null,
            paused ? "paused detail" : null,
            paused ? "tester" : null,
            paused ? $"{displayName} paused" : null,
            paused ? 1 : 0,
            [displayName],
            null,
            routed);

    private Task<UiAgentCredentialsPage> Page(params UiAgentCredential[] credentials) =>
        Task.FromResult(new UiAgentCredentialsPage(credentials, new Dictionary<string, int>()));

    [Fact]
    public async Task RoutedCredentials_AreRendered_AndRefreshedOnNavigation()
    {
        _credentials.SetupSequence(c => c.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(Page(Credential(AgentCredentials.Kiro, "Kiro")))
            .Returns(Page(Credential(AgentCredentials.Kiro, "Kiro", paused: true)));

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() =>
            cut.Find("[data-testid=topbar-credential-pill] .credential-pill-text")
                .TextContent.Should().Be("Agents available"));
        _credentials.Verify(c => c.GetAsync(It.IsAny<CancellationToken>()), Times.Once);

        var nav = Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => nav.NavigateTo("runs"));

        cut.WaitForAssertion(() =>
            cut.Find("[data-testid=topbar-credential-pill] .credential-pill-text")
                .TextContent.Should().Be("Kiro paused"));
        _credentials.Verify(c => c.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public void NoAccess_DoesNotFetchOrRenderCredentialsPill()
    {
        Services.AddTestAccess(AccessGrant.None);
        _credentials.Setup(c => c.GetAsync(It.IsAny<CancellationToken>()))
            .Returns(Page(Credential(AgentCredentials.Kiro, "Kiro")));

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("You have no access yet"));
        cut.FindAll("[data-testid=topbar-credential-pill]").Should().BeEmpty();
        _credentials.Verify(c => c.GetAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void CredentialFetchFailure_LogsWarning_AndLeavesLayoutUsable()
    {
        _credentials.Setup(c => c.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("credentials down"));

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() =>
            _logger.Entries.Should().ContainSingle(e =>
                e.Level == LogLevel.Warning && e.Message.Contains("failed to load agent credentials")));
        cut.FindAll("[data-testid=topbar-credential-pill]").Should().BeEmpty();
        cut.Find("[data-testid=topbar-attention-badge]").Should().NotBeNull();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
