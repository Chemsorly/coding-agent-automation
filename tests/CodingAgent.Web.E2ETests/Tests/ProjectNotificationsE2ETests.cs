using CodingAgent.Pipeline.Models;
using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.E2ETests.PageObjects;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// E2E tests for the project page's Notifications tab (spec 059): add, test, save, edit, remove.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class ProjectNotificationsE2ETests : E2ETestBase
{
    private const string ProjectId = "e2e20001-0000-0000-0000-000000004622";
    private const string DiscordUrl = "https://discord.com/api/webhooks/423456789012345678/e2e-token_AbC";
    private const string ExpectedPostUrl = "https://discord.com/api/v10/webhooks/423456789012345678/e2e-token_AbC?wait=true";

    public ProjectNotificationsE2ETests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task ProjectNotifications_AddTestSaveAndRemove_ADiscordDestination()
    {
        await Fixture.ConfigStore.SaveProjectAsync(new PipelineProject
        {
            Id = ProjectId,
            Name = "E2E Notifications Project",
            Enabled = true,
            TemplateIds = new List<string>()
        }, CancellationToken.None);

        var detailPage = new ProjectDetailPage(Page, BaseUrl);
        await detailPage.NavigateAsync(ProjectId);
        await detailPage.SelectTabAsync("Notifications");

        // Add a Discord destination and send a test before saving it.
        await detailPage.AddNotificationDestinationAsync("team", DiscordUrl);
        await detailPage.SendNotificationTestAsync();
        await Page.WaitForSelectorAsync(".inline-status-success:has-text('Test notification delivered.')",
            new() { Timeout = 10_000 });

        var firstRequests = Fixture.NotificationLog.Requests;
        Assert.Single(firstRequests);
        Assert.Equal(ExpectedPostUrl, firstRequests[0].Uri.ToString());

        // Save the destination, then save the notifications; the server assigns the Id and Host and masks the URL.
        await detailPage.SaveNotificationDestinationAsync();
        await detailPage.SaveNotificationsAsync();
        await Page.WaitForSelectorAsync("[data-testid='project-destination-row-0']:has-text('discord.com')",
            new() { Timeout = 10_000 });

        var stored = await Fixture.ConfigStore.GetProjectByIdAsync(ProjectId, CancellationToken.None);
        Assert.NotNull(stored);
        var destination = Assert.Single(stored!.Notifications!.Destinations);
        Assert.Equal("discord.com", destination.Host);
        Assert.NotEqual(Guid.Empty, destination.Id);

        // Edit the stored destination: the URL starts masked and Send test still reaches the same webhook.
        await detailPage.EditNotificationDestinationAsync(0);
        var urlValue = await Page.Locator("[data-testid='project-destination-url']").InputValueAsync();
        Assert.Equal("****", urlValue);
        await detailPage.SendNotificationTestAsync();
        await WaitUntilAsync(() => Fixture.NotificationLog.Requests.Count == 2, TimeSpan.FromSeconds(10));

        var requests = Fixture.NotificationLog.Requests;
        Assert.Equal(ExpectedPostUrl, requests[1].Uri.ToString());
        await Page.WaitForSelectorAsync("[data-testid='project-destination-row-0']:has-text('Delivered just now')",
            new() { Timeout = 10_000 });

        // Remove the destination, confirm, and save the notifications.
        await detailPage.RemoveNotificationDestinationAsync(0);
        await detailPage.SaveNotificationsAsync();
        await WaitUntilAsync(async () =>
        {
            var project = await Fixture.ConfigStore.GetProjectByIdAsync(ProjectId, CancellationToken.None);
            return project?.Notifications?.Destinations is null or { Count: 0 };
        }, TimeSpan.FromSeconds(10));
    }
}
