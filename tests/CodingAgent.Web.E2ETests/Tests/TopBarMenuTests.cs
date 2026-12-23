using CodingAgent.Web.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Issue #4895: the top bar's menus are plain <c>&lt;details&gt;</c> elements, which the browser does not close by
/// itself; a script in App.razor closes them.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class TopBarMenuTests : E2ETestBase
{
    public TopBarMenuTests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task UserMenu_ClickElsewhere_Closes()
    {
        var menu = await OpenUserMenuAsync();

        await Page.ClickAsync("h1");

        await Assertions.Expect(menu).Not.ToHaveAttributeAsync("open", "");
    }

    [Fact]
    public async Task UserMenu_Escape_Closes()
    {
        var menu = await OpenUserMenuAsync();

        await Page.Keyboard.PressAsync("Escape");

        await Assertions.Expect(menu).Not.ToHaveAttributeAsync("open", "");
    }

    [Fact]
    public async Task CredentialPill_FollowingItsLink_Closes()
    {
        // The pill lists only credentials the routing table uses.
        await Fixture.SeedRoutedTemplateAsync("e2e");
        await Page.GotoCockpitPageAsync($"{BaseUrl}/overview");
        var pill = Page.Locator("[data-testid=topbar-credential-pill]");
        await Page.ClickAsync("[data-testid=topbar-credential-pill] > summary");
        await Assertions.Expect(pill).ToHaveAttributeAsync("open", "");

        await pill.GetByText("Open credentials").ClickAsync();
        await Page.WaitForURLAsync(url => url.Contains("section=agent-credentials"));

        await Assertions.Expect(pill).Not.ToHaveAttributeAsync("open", "");
    }

    private async Task<ILocator> OpenUserMenuAsync()
    {
        await Page.GotoCockpitPageAsync($"{BaseUrl}/overview");
        var menu = Page.Locator("[data-testid=user-menu]");
        await Page.ClickAsync("[data-testid=user-menu] summary");
        await Assertions.Expect(menu).ToHaveAttributeAsync("open", "");
        return menu;
    }
}
