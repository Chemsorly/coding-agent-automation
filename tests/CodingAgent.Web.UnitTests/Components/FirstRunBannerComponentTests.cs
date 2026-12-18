using CodingAgent.Web.Auth;
using AwesomeAssertions;
using CodingAgent.Web.UnitTests.Auth;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for <see cref="FirstRunBanner"/>.
/// Verifies the show/hide logic:
///   show = noEnabledTemplates AND route != "/pipelines" AND route != "/agent-coding" AND notDismissed
/// </summary>
public class FirstRunBannerComponentTests : BunitContext
{
    private readonly Mock<CodingAgent.Web.Ui.IUiSettingsClient> _configClient = new();
    private bool _hasEnabled;
    private bool _dismissed;
    private int _getFirstRunStateCalls;

    public FirstRunBannerComponentTests()
    {
        Services.AddTestAccess(); // Spec 049: global admin, so every control renders as before
        Services.AddSingleton(_configClient.Object);

        // Default: no enabled templates, not dismissed, route is "/"
        _configClient
            .Setup(s => s.GetFirstRunStateAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _getFirstRunStateCalls++)
            .ReturnsAsync(() => new CodingAgent.Contracts.Ui.UiFirstRunState(_hasEnabled, _dismissed));
        _configClient
            .Setup(s => s.DismissFirstRunBannerAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _dismissed = true)
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public void Banner_IsVisible_WhenNoEnabledTemplates_AndNotDismissed_AndNotOnSettings()
    {
        // Arrange: no enabled templates, not dismissed, route is home
        SetCurrentUrl("http://localhost/");

        // Act
        var cut = Render<FirstRunBanner>();

        // Assert: banner markup contains the expected text
        Assert.Contains("No job templates configured", cut.Markup);
    }

    [Fact]
    public void Banner_IsHidden_WhenEnabledTemplatesExist()
    {
        // Arrange: at least one enabled template
        _hasEnabled = true;
        SetCurrentUrl("http://localhost/");

        var cut = Render<FirstRunBanner>();

        Assert.DoesNotContain("No job templates configured", cut.Markup);
    }

    [Fact]
    public void Banner_IsHidden_WhenRouteIsPipelines_EvenWithNoTemplates()
    {
        // Arrange: no enabled templates but already on /pipelines (the destination page)
        SetCurrentUrl("http://localhost/pipelines");

        var cut = Render<FirstRunBanner>();

        // Banner must be suppressed so it doesn't tell users to go where they already are
        Assert.DoesNotContain("No job templates configured", cut.Markup);
    }

    [Fact]
    public void Banner_IsHidden_WhenRouteIsAgentCoding_EvenWithNoTemplates()
    {
        // Arrange: no enabled templates but on /agent-coding (the legacy alias for /pipelines)
        SetCurrentUrl("http://localhost/agent-coding");

        var cut = Render<FirstRunBanner>();

        // Banner must be suppressed for the alias route too
        Assert.DoesNotContain("No job templates configured", cut.Markup);
    }

    [Fact]
    public void Banner_IsVisible_WhenRouteIsSettings_AfterFix()
    {
        // After the fix, /settings no longer suppresses the banner.
        // The banner destination changed from /settings to /pipelines, so /settings should
        // show the banner (the user still needs to navigate to /pipelines).
        SetCurrentUrl("http://localhost/settings");

        var cut = Render<FirstRunBanner>();

        Assert.Contains("No job templates configured", cut.Markup);
    }

    [Fact]
    public void Banner_Link_PointsToPipelinesPage()
    {
        // Arrange: banner is visible (no templates, not dismissed, home route)
        SetCurrentUrl("http://localhost/");

        var cut = Render<FirstRunBanner>();

        // Assert: the link inside the banner points to "pipelines" (relative, no leading /)
        var link = cut.Find(".first-run-banner a");
        Assert.Equal("pipelines", link.GetAttribute("href"));
    }

    [Fact]
    public void Banner_LinkText_NamesPipelinesPage()
    {
        // Arrange: banner is visible
        SetCurrentUrl("http://localhost/");

        var cut = Render<FirstRunBanner>();

        // Assert: link text refers to "Pipelines" (not the old "Settings → Job Templates")
        var link = cut.Find(".first-run-banner a");
        Assert.Contains("Pipelines", link.TextContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Banner_IsHidden_WhenDismissed_EvenWithNoTemplates()
    {
        // Dismiss used to have no effect: the banner only shows without templates, and the old rule
        // kept it visible then regardless of the dismissal.
        _dismissed = true;
        SetCurrentUrl("http://localhost/");

        var cut = Render<FirstRunBanner>();

        Assert.DoesNotContain("No job templates configured", cut.Markup);
    }

    [Fact]
    public async Task DismissButton_Click_DismissesTheBanner()
    {
        // Arrange: banner is visible (no enabled templates, not dismissed, home route)
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();
        Assert.Contains("No job templates configured", cut.Markup); // pre-condition: banner is shown

        // Act: click the dismiss button
        var dismissButton = cut.Find(".first-run-banner-dismiss");
        await cut.InvokeAsync(() => dismissButton.Click());

        // Assert: the dismissal was saved, and the banner is gone
        _configClient.Verify(
            s => s.DismissFirstRunBannerAsync(It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.DoesNotContain("No job templates configured", cut.Markup);
    }

    [Fact]
    public async Task DismissButton_Click_WhenSaveFails_ShowsInlineErrorInsteadOfThrowing()
    {
        // An exception escaping the click handler terminates the Blazor circuit.
        _configClient
            .Setup(s => s.DismissFirstRunBannerAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Response status code does not indicate success: 400 (Bad Request)."));
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();

        await cut.InvokeAsync(() => cut.Find(".first-run-banner-dismiss").Click());

        cut.Find(".inline-status-error").TextContent.Should().Contain("400 (Bad Request)");
        Assert.Contains("No job templates configured", cut.Markup);

        await cut.InvokeAsync(() => cut.Find(".inline-status-dismiss").Click());

        cut.FindAll(".inline-status-error").Should().BeEmpty();
    }

    [Fact]
    public void Banner_IsHidden_AndThePageSurvives_WhenTheApiIsUnreachable()
    {
        _configClient
            .Setup(s => s.GetFirstRunStateAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        SetCurrentUrl("http://localhost/");

        var cut = Render<FirstRunBanner>();

        Assert.DoesNotContain("No job templates configured", cut.Markup);
    }

    [Fact]
    public void Banner_AppearsAfterLeavingPipelines()
    {
        SetCurrentUrl("http://localhost/pipelines");
        var cut = Render<FirstRunBanner>();
        Assert.DoesNotContain("No job templates configured", cut.Markup);

        cut.InvokeAsync(() => SetCurrentUrl("http://localhost/overview"));

        cut.WaitForAssertion(() => Assert.Contains("No job templates configured", cut.Markup));
    }

    [Fact]
    public void Banner_HidesOnPipelines_AfterNavigatingThere()
    {
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();
        Assert.Contains("No job templates configured", cut.Markup);

        cut.InvokeAsync(() => SetCurrentUrl("http://localhost/pipelines"));

        cut.WaitForAssertion(() => Assert.DoesNotContain("No job templates configured", cut.Markup));
    }

    [Fact]
    public void Banner_HidesAfterATemplateIsEnabled()
    {
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();
        Assert.Contains("No job templates configured", cut.Markup);

        _hasEnabled = true;
        cut.InvokeAsync(() => SetCurrentUrl("http://localhost/overview"));

        cut.WaitForAssertion(() => Assert.DoesNotContain("No job templates configured", cut.Markup));
    }

    [Fact]
    public async Task Banner_AfterDismiss_DoesNotReloadTheStateOnNavigation()
    {
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();

        // Positive control: navigation while not dismissed re-evaluates the state (initial load + navigation).
        await cut.InvokeAsync(() => SetCurrentUrl("http://localhost/overview"));
        cut.WaitForAssertion(() => Assert.Equal(2, _getFirstRunStateCalls));

        await cut.InvokeAsync(() => cut.Find(".first-run-banner-dismiss").Click());
        Assert.DoesNotContain("No job templates configured", cut.Markup);
        var callsAfterDismiss = _getFirstRunStateCalls;

        await cut.InvokeAsync(() => SetCurrentUrl("http://localhost/settings"));

        Assert.Equal(callsAfterDismiss, _getFirstRunStateCalls);
    }

    [Fact]
    public async Task Banner_AfterDispose_DoesNotReloadTheStateOnNavigation()
    {
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();
        Assert.Equal(1, _getFirstRunStateCalls);

        cut.Instance.Dispose();

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/overview");
        await Task.Yield();

        Assert.Equal(1, _getFirstRunStateCalls);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private void SetCurrentUrl(string url)
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        // bUnit's NavigationManager is a fake that supports NavigateTo, changing the current URI
        nav.NavigateTo(url);
    }

    // ── Spec 049: dismissing is shared configuration ──────────────────────────

    [Fact]
    public void Access_NonAdminDismiss_DoesNotWriteConfiguration()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Operator));
        SetCurrentUrl("http://localhost/");
        var cut = Render<FirstRunBanner>();

        cut.Find(".first-run-banner-dismiss").Click();

        _configClient.Verify(s => s.DismissFirstRunBannerAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
