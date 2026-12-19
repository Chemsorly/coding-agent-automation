using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Notifications;

public sealed class ProjectNotificationFactory : ApiWebApplicationFactory
{
    public NotificationRequestLog Log { get; } = new();

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.AddHttpClient(ApiNotificationServiceExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new RecordingNotificationHandler(Log));
    }
}

[Collection(ApiIntegrationTestCollection.Name)]
public sealed class ProjectNotificationEndpointTests : IClassFixture<ProjectNotificationFactory>
{
    private const string ProjectP = "6f1c2a9e-0000-0000-0000-0000000005a1";
    private const string ProjectQ = "6f1c2a9e-0000-0000-0000-0000000005a2";
    private const string DiscordUrl =
        "https://discord.com/api/webhooks/223456789012345678/canary-project-webhook-token-9d3a";
    private const string OtherDiscordUrl =
        "https://discord.com/api/webhooks/323456789012345678/canary-other-project-token-1c7e";
    private const string UnsavedDiscordUrl =
        "https://discord.com/api/webhooks/423456789012345678/canary-unsaved-webhook-token-7b2f";
    private const string ProjectToken = "canary-project-webhook-token-9d3a";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ProjectNotificationFactory _factory;

    public ProjectNotificationEndpointTests(ProjectNotificationFactory factory)
    {
        _factory = factory;
        _factory.Log.Clear();
        ClearDeliveryRows();
    }

    private HttpClient Client(AccessGrant grant)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private HttpClient Admin => Client(TestUserTokens.Global(AccessRole.Admin));

    private IProjectStore Store => _factory.Services.GetRequiredService<IProjectStore>();

    private void ClearDeliveryRows()
    {
        using var db = _factory.CreateDbContext();
        var rows = db.KeyValueStore
            .Where(kv => kv.Key.StartsWith(NotificationDeliveryStatusStore.KeyPrefix))
            .ToList();
        db.KeyValueStore.RemoveRange(rows);
        db.SaveChanges();
    }

    private async Task SeedAsync()
    {
        await Store.SaveProjectAsync(new PipelineProject { Id = ProjectP, Name = "P", Enabled = true }, CancellationToken.None);
        await Store.SaveProjectAsync(new PipelineProject { Id = ProjectQ, Name = "Q", Enabled = true }, CancellationToken.None);
    }

    private async Task<PipelineProject> StoredAsync(string projectId) =>
        (await Store.GetProjectByIdAsync(projectId, CancellationToken.None))!;

    private static NotificationDestination Destination(
        string name, string url, Guid? id = null, string type = NotificationTargets.Discord) => new()
        {
            Id = id ?? Guid.Empty,
            Name = name,
            Type = type,
            Url = url,
            Events = [NotificationEventKinds.RunFailed],
            Enabled = true,
        };

    private static ProjectNotifications Notifications(params NotificationDestination[] destinations) =>
        new() { Destinations = destinations };

    private async Task<HttpResponseMessage> SaveNotificationsAsync(
        string projectId, ProjectNotifications? notifications, HttpClient? client = null, string? name = null)
    {
        var project = new PipelineProject
        {
            Id = projectId,
            Name = name ?? (projectId == ProjectP ? "P" : "Q"),
            Enabled = true,
            Notifications = notifications,
        };
        return await (client ?? Admin).PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);
    }

    private async Task<NotificationDestination> SaveDestinationAsync(
        string projectId, string name, string url, HttpClient? client = null)
    {
        var response = await SaveNotificationsAsync(projectId, Notifications(Destination(name, url)), client);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await StoredAsync(projectId)).Notifications!.Destinations.Single(d => d.Name == name);
    }

    private async Task<List<UiDeliveryStatus>> GetStatusAsync(HttpClient client, string projectId)
    {
        var response = await client.GetAsync($"/api/ui/settings/projects/{projectId}/notifications/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<List<UiDeliveryStatus>>(raw, Json) ?? [];
    }

    [Fact]
    public async Task SavingADestination_SetsIdAndHost_AndStoresTheUrl()
    {
        await SeedAsync();

        var response = await SaveNotificationsAsync(
            ProjectP, Notifications(Destination("team", DiscordUrl)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await StoredAsync(ProjectP)).Notifications!.Destinations.Should().ContainSingle().Subject;
        stored.Id.Should().NotBe(Guid.Empty);
        stored.Host.Should().Be("discord.com");
        stored.Url.Should().Be(DiscordUrl);
    }

    [Fact]
    public async Task ProjectResponses_ShowTheMask_AndNeverTheUrl_T4()
    {
        await SeedAsync();
        var saved = await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        var single = await Admin.GetAsync($"/api/ui/settings/projects/{ProjectP}");
        single.StatusCode.Should().Be(HttpStatusCode.OK);
        var singleRaw = await single.Content.ReadAsStringAsync();
        singleRaw.Should().NotContain(ProjectToken);
        var project = JsonSerializer.Deserialize<PipelineProject>(singleRaw, Json)!;
        project.Notifications!.Destinations.Should().ContainSingle().Which.Url.Should().Be("****");

        var list = await Admin.GetAsync("/api/ui/settings/projects");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        (await list.Content.ReadAsStringAsync()).Should().NotContain(ProjectToken);

        var status = await Admin.GetAsync($"/api/ui/settings/projects/{ProjectP}/notifications/status");
        status.StatusCode.Should().Be(HttpStatusCode.OK);
        (await status.Content.ReadAsStringAsync()).Should().NotContain(ProjectToken);

        var test = await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("team", "****", saved.Id), Json);
        test.StatusCode.Should().Be(HttpStatusCode.OK);
        (await test.Content.ReadAsStringAsync()).Should().NotContain(ProjectToken);
    }

    [Fact]
    public async Task SavingTheMaskedForm_KeepsTheStoredUrl_AndTheId()
    {
        await SeedAsync();
        var overrideTemplates = new Dictionary<string, NotificationTemplate>
        {
            [NotificationEventKinds.RunFailed] = new("Custom: {{issue.title}}", "Body {{issue.id}}"),
        };
        (await SaveNotificationsAsync(ProjectP, new ProjectNotifications
        {
            Destinations = [Destination("team", DiscordUrl)],
            Templates = overrideTemplates,
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var loaded = await Admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{ProjectP}", Json);
        loaded!.Notifications!.Destinations.Single().Url.Should().Be("****");
        var id = loaded.Notifications.Destinations.Single().Id;

        var response = await Admin.PutAsJsonAsync(
            "/api/ui/settings/projects", loaded with { Name = "P renamed" }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredAsync(ProjectP);
        stored.Name.Should().Be("P renamed");
        var destination = stored.Notifications!.Destinations.Should().ContainSingle().Subject;
        destination.Id.Should().Be(id);
        destination.Url.Should().Be(DiscordUrl);
        destination.Host.Should().Be("discord.com");
        stored.Notifications.Templates.Should().ContainKey(NotificationEventKinds.RunFailed);
        stored.Notifications.Templates[NotificationEventKinds.RunFailed]
            .Should().Be(overrideTemplates[NotificationEventKinds.RunFailed]);
    }

    [Fact]
    public async Task SavingAndSendingTheMaskWithAChangedName_ResolvesByStoredId()
    {
        await SeedAsync();
        var saved = await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        var loaded = await Admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{ProjectP}", Json);
        var saveResponse = await Admin.PutAsJsonAsync(
            "/api/ui/settings/projects",
            loaded! with { Notifications = Notifications(Destination("renamed", "****", saved.Id)) },
            Json);

        saveResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await StoredAsync(ProjectP)).Notifications!.Destinations.Should().ContainSingle().Subject;
        stored.Id.Should().Be(saved.Id);
        stored.Name.Should().Be("renamed");
        stored.Url.Should().Be(DiscordUrl);

        var sendResponse = await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("other-name", "****", saved.Id), Json);

        sendResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var request = _factory.Log.Requests.Should().ContainSingle().Subject;
        request.Uri.ToString().Should().Be(
            "https://discord.com/api/v10/webhooks/223456789012345678/canary-project-webhook-token-9d3a?wait=true");
        var status = await GetStatusAsync(Admin, ProjectP);
        var entry = status.Should().ContainSingle().Subject;
        entry.DestinationId.Should().Be(saved.Id);
        entry.DestinationName.Should().Be("renamed");
    }

    [Fact]
    public async Task SavingOrSendingTheMaskWithAStoredNameButNoMatchingId_IsRefused()
    {
        await SeedAsync();
        await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        foreach (var id in new[] { Guid.Empty, Guid.NewGuid() })
        {
            var saveResponse = await SaveNotificationsAsync(
                ProjectP, Notifications(Destination("team", "****", id)));
            saveResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await saveResponse.Content.ReadAsStringAsync())
                .Should().Contain("Destination 'team': the URL must be entered again.");

            var sendResponse = await Admin.PostAsJsonAsync(
                $"/api/ui/settings/projects/{ProjectP}/notifications/test",
                Destination("team", "****", id), Json);
            sendResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await sendResponse.Content.ReadAsStringAsync())
                .Should().Contain("Destination 'team': the URL must be entered again.");
        }

        _factory.Log.Requests.Should().BeEmpty();
        var stored = (await StoredAsync(ProjectP)).Notifications!.Destinations.Should().ContainSingle().Subject;
        stored.Name.Should().Be("team");
        stored.Url.Should().Be(DiscordUrl);
    }

    [Fact]
    public async Task AMaskWithoutAStoredDestination_IsRefused_AndNothingIsStored()
    {
        await SeedAsync();

        var response = await SaveNotificationsAsync(
            ProjectP, Notifications(Destination("team", "****", Guid.NewGuid())));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync())
            .Should().Contain("Destination 'team': the URL must be entered again.");
        (await StoredAsync(ProjectP)).Notifications.Should().BeNull();
    }

    [Fact]
    public async Task ASaveWithoutNotifications_KeepsTheStoredDestinations()
    {
        await SeedAsync();
        var saved = await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        using var content = new StringContent(
            $$"""{"id":"{{ProjectP}}","name":"P renamed","enabled":true}""",
            Encoding.UTF8, "application/json");
        var response = await Admin.PutAsync("/api/ui/settings/projects", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredAsync(ProjectP);
        stored.Name.Should().Be("P renamed");
        var destination = stored.Notifications!.Destinations.Should().ContainSingle().Subject;
        destination.Id.Should().Be(saved.Id);
        destination.Url.Should().Be(DiscordUrl);
    }

    [Fact]
    public async Task ASaveWithAnEmptyObject_RemovesThem()
    {
        await SeedAsync();
        await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        var response = await SaveNotificationsAsync(ProjectP, new ProjectNotifications());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredAsync(ProjectP);
        stored.Notifications.Should().NotBeNull();
        stored.Notifications!.Destinations.Should().BeEmpty();
        stored.Notifications.Templates.Should().BeEmpty();
    }

    [Theory]
    [InlineData(NotificationTargets.Discord, "http://discord.com/api/webhooks/1/x", "the URL is not a Discord webhook URL")]
    [InlineData(NotificationTargets.Discord, "https://example.com/api/webhooks/1/x", "the URL is not a Discord webhook URL")]
    [InlineData(NotificationTargets.Teams, "https://prod-00.westeurope.logic.azure.com/workflows/abc/triggers/manual/paths/invoke?sig=canary-old-teams", "retired 2025-11-30")]
    public async Task AnInvalidUrl_IsRefused_NamingTheDestination_NotTheUrl(string type, string url, string expected)
    {
        await SeedAsync();

        var response = await SaveNotificationsAsync(
            ProjectP, Notifications(Destination("team", url, type: type)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Destination 'team':").And.Contain(expected).And.NotContain(url);
        (await StoredAsync(ProjectP)).Notifications.Should().BeNull();
    }

    [Fact]
    public async Task TenDestinations_AreAccepted()
    {
        await SeedAsync();
        var destinations = Enumerable.Range(0, 10)
            .Select(i => Destination($"d{i}", DiscordUrl))
            .ToArray();

        var response = await SaveNotificationsAsync(ProjectP, Notifications(destinations));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredAsync(ProjectP)).Notifications!.Destinations.Should().HaveCount(10);
    }

    [Fact]
    public async Task ElevenDestinations_AreRefused()
    {
        await SeedAsync();
        var destinations = Enumerable.Range(0, 11)
            .Select(i => Destination($"d{i}", DiscordUrl))
            .ToArray();

        var response = await SaveNotificationsAsync(ProjectP, Notifications(destinations));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("A project can have at most 10 destinations.");
        (await StoredAsync(ProjectP)).Notifications.Should().BeNull();
    }

    [Fact]
    public async Task ProjectAdmin_SavesTheDestinations()
    {
        await SeedAsync();
        var pAdmin = Client(TestUserTokens.Scoped(ProjectP, AccessRole.Admin));

        var response = await SaveNotificationsAsync(
            ProjectP, Notifications(Destination("team", DiscordUrl)), pAdmin);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredAsync(ProjectP);
        var destination = stored.Notifications!.Destinations.Should().ContainSingle().Subject;
        destination.Id.Should().NotBeEmpty();
        destination.Host.Should().Be("discord.com");
        destination.Url.Should().Be(DiscordUrl);
        (await StoredAsync(ProjectQ)).Notifications.Should().BeNull();
    }

    [Fact]
    public async Task SendTest_WithTheMask_PostsToTheStoredUrl_AndUpdatesTheLastDelivery()
    {
        await SeedAsync();
        var saved = await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        var response = await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("team", "****", saved.Id), Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(ProjectToken);
        var request = _factory.Log.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.ToString().Should().Be(
            "https://discord.com/api/v10/webhooks/223456789012345678/canary-project-webhook-token-9d3a?wait=true");

        var status = await GetStatusAsync(Admin, ProjectP);
        var entry = status.Should().ContainSingle().Subject;
        entry.DestinationId.Should().Be(saved.Id);
        entry.DestinationName.Should().Be("team");
        entry.Outcome.Should().Be(NotificationOutcomes.Delivered);
        entry.StatusCode.Should().Be(200);
        entry.LastDeliveredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task SendTest_WithNoEventsChosen_Succeeds()
    {
        await SeedAsync();
        var saved = await SaveDestinationAsync(ProjectP, "team", DiscordUrl);

        var response = await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("team", "****", saved.Id) with { Events = [] }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var request = _factory.Log.Requests.Should().ContainSingle().Subject;
        request.Uri.ToString().Should().Be(
            "https://discord.com/api/v10/webhooks/223456789012345678/canary-project-webhook-token-9d3a?wait=true");
        var status = await GetStatusAsync(Admin, ProjectP);
        status.Should().ContainSingle().Which.Outcome.Should().Be(NotificationOutcomes.Delivered);
    }

    [Fact]
    public async Task SendTest_WithAnUnsavedDestination_PostsTheFormUrl_AndStoresNoLastDelivery()
    {
        await SeedAsync();
        var draftId = Guid.NewGuid();

        var response = await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("unsaved", UnsavedDiscordUrl, draftId), Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var request = _factory.Log.Requests.Should().ContainSingle().Subject;
        request.Uri.ToString().Should().Be(
            "https://discord.com/api/v10/webhooks/423456789012345678/canary-unsaved-webhook-token-7b2f?wait=true");
        (await GetStatusAsync(Admin, ProjectP)).Should().BeEmpty();
        var projectGuid = Guid.Parse(ProjectP);
        await using var db = _factory.CreateDbContext();
        var projectRows = await db.KeyValueStore
            .Where(kv => kv.Key.StartsWith(NotificationDeliveryStatusStore.ProjectKeyPrefix(projectGuid)))
            .ToListAsync();
        projectRows.Should().BeEmpty();
    }

    [Fact]
    public async Task SendTest_WithTheIdOfAnotherProjectsDestination_IsRefused_AndSendsNothing()
    {
        await SeedAsync();
        var qDestination = await SaveDestinationAsync(ProjectQ, "team-q", OtherDiscordUrl);
        var pAdmin = Client(TestUserTokens.Scoped(ProjectP, AccessRole.Admin));

        var response = await pAdmin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("stolen", "****", qDestination.Id), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync())
            .Should().Contain("Destination 'stolen': the URL must be entered again.");
        _factory.Log.Requests.Should().BeEmpty();
    }

    [Fact]
    [IdorCase("GET /api/ui/settings/projects/{projectId}/notifications/status")]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/notifications/test")]
    public async Task ProjectAdmin_CannotReadTheStatusOrSendTestsOfAnotherProject()
    {
        await SeedAsync();
        var pDestination = await SaveDestinationAsync(ProjectP, "team-p", DiscordUrl);
        var qDestination = await SaveDestinationAsync(ProjectQ, "team-q", OtherDiscordUrl);
        var pAdmin = Client(TestUserTokens.Scoped(ProjectP, AccessRole.Admin));

        var foreignStatus = await pAdmin.GetAsync($"/api/ui/settings/projects/{ProjectQ}/notifications/status");
        var foreignTest = await pAdmin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectQ}/notifications/test",
            Destination("team-q", "****", qDestination.Id), Json);

        foreignStatus.StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreignTest.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreignStatus.Content.ReadAsStringAsync()).Should().NotContain("team-q");
        (await foreignTest.Content.ReadAsStringAsync()).Should().NotContain("team-q");
        _factory.Log.Requests.Should().BeEmpty();

        (await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("team-p", "****", pDestination.Id), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectQ}/notifications/test",
            Destination("team-q", "****", qDestination.Id), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Log.Requests.Should().HaveCount(2);

        var status = await GetStatusAsync(pAdmin, ProjectP);
        var entry = status.Should().ContainSingle().Subject;
        entry.DestinationId.Should().Be(pDestination.Id);
        entry.DestinationName.Should().Be("team-p");
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly)]
    [InlineData(AccessRole.Operator)]
    public async Task AProjectReaderOrOperator_CannotReadTheStatusOrSendTests(AccessRole role)
    {
        await SeedAsync();
        var grant = new AccessGrant(
            AccessRole.None,
            new Dictionary<string, AccessRole> { [ProjectP] = role, [ProjectQ] = AccessRole.Admin },
            []);
        var client = Client(grant);

        var status = await client.GetAsync($"/api/ui/settings/projects/{ProjectP}/notifications/status");
        var test = await client.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("team", DiscordUrl), Json);

        status.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        test.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _factory.Log.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SavingRepeatedIds_AssignsDistinctIds_AndKeepsTheFirst()
    {
        await SeedAsync();
        var repeated = Guid.NewGuid();

        var response = await SaveNotificationsAsync(ProjectP, Notifications(
            Destination("first", DiscordUrl, repeated),
            Destination("second", DiscordUrl, repeated)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var destinations = (await StoredAsync(ProjectP)).Notifications!.Destinations;
        destinations.Should().HaveCount(2);
        var first = destinations.Single(d => d.Name == "first");
        var second = destinations.Single(d => d.Name == "second");
        first.Id.Should().Be(repeated);
        first.Host.Should().Be("discord.com");
        second.Id.Should().NotBe(repeated).And.NotBe(Guid.Empty);
        second.Host.Should().Be("discord.com");
    }

    [Fact]
    public async Task SendTest_WithTheMaskAndNoStoredDestination_IsRefused()
    {
        await SeedAsync();

        var response = await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("team", "****"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync())
            .Should().Contain("Destination 'team': the URL must be entered again.");
        _factory.Log.Requests.Should().BeEmpty();
        (await GetStatusAsync(Admin, ProjectP)).Should().BeEmpty();
    }

    [Fact]
    public async Task SavingAnInvalidProjectTemplateOverride_IsRefused()
    {
        await SeedAsync();

        var response = await SaveNotificationsAsync(ProjectP, new ProjectNotifications
        {
            Destinations = [Destination("team", DiscordUrl)],
            Templates = new Dictionary<string, NotificationTemplate>
            {
                ["run.unknown"] = new("Title", "Body"),
            },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Unknown event 'run.unknown'.");
        (await StoredAsync(ProjectP)).Notifications.Should().BeNull();
    }

    [Fact]
    public async Task MissingOrMalformedProject_Returns404_OnBothRoutes()
    {
        await SeedAsync();

        foreach (var id in new[] { Guid.NewGuid().ToString("D"), "not-a-guid" })
        {
            var status = await Admin.GetAsync($"/api/ui/settings/projects/{id}/notifications/status");
            var test = await Admin.PostAsJsonAsync(
                $"/api/ui/settings/projects/{id}/notifications/test",
                Destination("team", DiscordUrl), Json);

            status.StatusCode.Should().Be(HttpStatusCode.NotFound);
            test.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        _factory.Log.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ProjectStatus_ListsStoredDestinationsInOrder_AndOmitsThoseWithoutRecords()
    {
        await SeedAsync();
        (await SaveNotificationsAsync(ProjectP, Notifications(
            Destination("a", DiscordUrl),
            Destination("b", DiscordUrl),
            Destination("c", DiscordUrl)))).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await StoredAsync(ProjectP)).Notifications!.Destinations;
        var a = stored.Single(d => d.Name == "a");
        var b = stored.Single(d => d.Name == "b");

        (await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("b", "****", b.Id), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Admin.PostAsJsonAsync(
            $"/api/ui/settings/projects/{ProjectP}/notifications/test",
            Destination("a", "****", a.Id), Json)).StatusCode.Should().Be(HttpStatusCode.OK);

        var status = await GetStatusAsync(Admin, ProjectP);
        status.Select(s => s.DestinationName).Should().Equal("a", "b");
        status.Select(s => s.DestinationId).Should().Equal(a.Id, b.Id);
    }
}
