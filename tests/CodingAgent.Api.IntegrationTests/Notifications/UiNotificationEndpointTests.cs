using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Api.Notifications;
using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Notifications;

/// <summary>
/// Its own host: the notification destinations and public URL come from configuration and the sender's HttpClient
/// uses the recording fake webhook.
/// </summary>
public sealed class NotificationSettingsFactory : ApiWebApplicationFactory
{
    public NotificationRequestLog Log { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Destinations:0:Name"] = "ops",
            ["Notifications:Destinations:0:Type"] = "discord",
            ["Notifications:Destinations:0:Url"] = "https://discord.com/api/webhooks/123456789012345678/canary-global-webhook-token-4f2e",
            ["Notifications:Destinations:0:Events:0"] = "run.failed",
            ["Notifications:Destinations:1:Name"] = "old-teams",
            ["Notifications:Destinations:1:Type"] = "teams",
            ["Notifications:Destinations:1:Url"] = "https://prod-00.westeurope.logic.azure.com/workflows/abc/triggers/manual/paths/invoke?sig=canary-invalid-sig-71b0",
            ["WebUI:PublicUrl"] = "https://caa.example.test",
        }));
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.AddHttpClient(ApiNotificationServiceExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new RecordingNotificationHandler(Log));
        // The gap between two messages to one destination (2 s for Discord) has its own tests; here it is always over.
        services.AddSingleton(sp => new NotificationSender(sp.GetRequiredService<IHttpClientFactory>(), new GapIsOverClock()));
    }

    /// <summary>Every reading is one gap after the one before.</summary>
    private sealed class GapIsOverClock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private int _readings;

        public override DateTimeOffset GetUtcNow() => _start + Interlocked.Increment(ref _readings) * NotificationSender.DiscordGap;
    }
}

[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiNotificationEndpointTests : IClassFixture<NotificationSettingsFactory>
{
    private const string OpsToken = "canary-global-webhook-token-4f2e";
    private const string InvalidTeamsSig = "canary-invalid-sig-71b0";
    private const string TemplatesPath = "/api/ui/settings/notifications/templates";
    private const string TestPath = "/api/ui/settings/notifications/test";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly NotificationTemplate ValidOverride = new("Custom: {{issue.title}}", "Body {{issue.id}}");

    private readonly NotificationSettingsFactory _factory;
    private readonly HttpClient _admin;

    public UiNotificationEndpointTests(NotificationSettingsFactory factory)
    {
        _factory = factory;
        _admin = Client(TestUserTokens.Global(AccessRole.Admin));
        _factory.Log.Clear();
        ClearStoredState();
    }

    private HttpClient Client(AccessGrant grant)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private void ClearStoredState()
    {
        using var db = _factory.CreateDbContext();
        var rows = db.KeyValueStore
            .Where(kv => kv.Key == NotificationTemplateStore.StorageKey || kv.Key.StartsWith(NotificationDeliveryStatusStore.KeyPrefix))
            .ToList();
        db.KeyValueStore.RemoveRange(rows);
        db.SaveChanges();
    }

    private async Task<UiNotificationSettings> GetSettingsAsync(HttpClient? client = null)
    {
        var response = await (client ?? _admin).GetAsync("/api/ui/settings/notifications");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<UiNotificationSettings>(Json))!;
    }

    private async Task ResetTemplatesAsync()
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _admin.PutAsync(TemplatesPath, content);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetSettingsAsync()).Templates.Should().BeEmpty();
    }

    private async Task SeedValidOverrideAsync()
    {
        var overrides = new Dictionary<string, NotificationTemplate> { [NotificationEventKinds.RunFailed] = ValidOverride };
        var response = await _admin.PutAsJsonAsync(TemplatesPath, overrides, Json);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetNotifications_ShowsThePublicUrlTheDestinationsAndNoUrl_T4()
    {
        var response = await _admin.GetAsync("/api/ui/settings/notifications");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain(OpsToken).And.NotContain(InvalidTeamsSig);

        var settings = JsonSerializer.Deserialize<UiNotificationSettings>(raw, Json)!;
        settings.PublicUrl.Should().Be("https://caa.example.test");
        settings.Destinations.Select(d => d.Name).Should().Equal("ops", "old-teams");

        var ops = settings.Destinations.Single(d => d.Name == "ops");
        ops.Valid.Should().BeTrue();
        ops.Host.Should().Be("discord.com");
        ops.Events.Should().Equal("run.failed");

        var oldTeams = settings.Destinations.Single(d => d.Name == "old-teams");
        oldTeams.Valid.Should().BeFalse();
        oldTeams.Host.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveTemplates_StoresTheOverrides_AndGetReturnsThem()
    {
        var template = new NotificationTemplate("Custom: {{issue.title}}", "Body {{issue.id}}");
        var overrides = new Dictionary<string, NotificationTemplate> { [NotificationEventKinds.RunFailed] = template };
        try
        {
            var response = await _admin.PutAsJsonAsync(TemplatesPath, overrides, Json);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);

            var settings = await GetSettingsAsync();
            settings.Templates.Should().ContainKey(NotificationEventKinds.RunFailed);
            settings.Templates[NotificationEventKinds.RunFailed].Should().Be(template);
        }
        finally
        {
            await ResetTemplatesAsync();
        }
    }

    [Fact]
    public async Task SaveTemplates_WithAnEmptyBody_RemovesTheStoredOverrides()
    {
        await SeedValidOverrideAsync();
        (await GetSettingsAsync()).Templates.Should().ContainKey(NotificationEventKinds.RunFailed);

        await ResetTemplatesAsync();
    }

    [Fact]
    public async Task SaveTemplates_WithAnUnknownPlaceholder_Is400_AndStoresNothing()
    {
        await SeedValidOverrideAsync();
        try
        {
            var overrides = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.RunFailed] = new("Title {{issue.title}}", "Body {{bogus.placeholder}}"),
            };

            var response = await _admin.PutAsJsonAsync(TemplatesPath, overrides, Json);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("bogus.placeholder");
            var templates = (await GetSettingsAsync()).Templates;
            templates.Should().ContainKey(NotificationEventKinds.RunFailed);
            templates[NotificationEventKinds.RunFailed].Should().Be(ValidOverride);
            templates.Should().HaveCount(1);
        }
        finally
        {
            await ResetTemplatesAsync();
        }
    }

    [Fact]
    public async Task SaveTemplates_WithAnUnknownEvent_Is400()
    {
        await SeedValidOverrideAsync();
        try
        {
            var overrides = new Dictionary<string, NotificationTemplate>
            {
                ["run.unknown"] = new("Title", "Body"),
            };

            var response = await _admin.PutAsJsonAsync(TemplatesPath, overrides, Json);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("Unknown event 'run.unknown'.");
            var templates = (await GetSettingsAsync()).Templates;
            templates.Should().ContainKey(NotificationEventKinds.RunFailed);
            templates[NotificationEventKinds.RunFailed].Should().Be(ValidOverride);
            templates.Should().HaveCount(1);
        }
        finally
        {
            await ResetTemplatesAsync();
        }
    }

    [Fact]
    public async Task SaveTemplates_WithANullBody_Is400_AndSaysTheTemplatesAreMissing()
    {
        using var content = new StringContent("null", Encoding.UTF8, "application/json");
        var response = await _admin.PutAsync(TemplatesPath, content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("The notification templates are missing.");
    }

    [Fact]
    public async Task SaveTemplates_WithSeveralErrors_ListsThemInOrdinalKeyOrder()
    {
        const string json = """
            {
              "zeta.unknown": { "title": "Title", "body": "Body" },
              "run.failed": { "title": "", "body": "Body" },
              "alpha.unknown": { "title": "Title", "body": "Body" }
            }
            """;
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _admin.PutAsync(TemplatesPath, content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var raw = await response.Content.ReadAsStringAsync();
        var message = JsonSerializer.Deserialize<string>(raw, Json)!;
        message.Split('\n').Should().Equal(
            "Unknown event 'alpha.unknown'.",
            "Template 'run.failed': the title must be 1 to 200 characters.",
            "Unknown event 'zeta.unknown'.");
    }

    [Fact]
    public async Task SaveTemplates_WritesTheInformationLogLine()
    {
        var events = new List<LogEvent>();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new ListSink(events))
            .CreateLogger();
        try
        {
            var overrides = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.RunFailed] = new("Custom: {{issue.title}}", "Body {{issue.id}}"),
            };
            var response = await _admin.PutAsJsonAsync(TemplatesPath, overrides, Json);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);

            var information = events.Where(e => e.Level == LogEventLevel.Information).ToList();
            information.Should().ContainSingle(e => e.MessageTemplate.Text == "Notification templates saved by {User}: {Count} overrides");
            var logEvent = information.Single(e => e.MessageTemplate.Text == "Notification templates saved by {User}: {Count} overrides");
            logEvent.Properties["User"].ToString().Should().Be("\"tester\"");
            logEvent.Properties["Count"].ToString().Should().Be("1");
        }
        finally
        {
            Serilog.Log.Logger = previous;
            await ResetTemplatesAsync();
        }
    }

    [Fact]
    public async Task SaveTemplates_InvalidatesTheDeliveryTemplateCache()
    {
        await ResetTemplatesAsync();
        try
        {
            var delivery = _factory.Services.GetRequiredService<NotificationDeliveryService>();
            var notification = new NotificationEvent
            {
                Kind = NotificationEventKinds.RunFailed,
                Values = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["issue.title"] = "Test issue",
                    ["issue.id"] = "xyz123",
                },
            };

            await delivery.DeliverAsync(notification, CancellationToken.None);
            _factory.Log.Requests.Should().ContainSingle();
            _factory.Log.Requests[0].Body.Should().Contain("Run failed: Test issue");

            var overrides = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.RunFailed] = new("Custom: {{issue.title}}", "Changed {{issue.id}}"),
            };
            (await _admin.PutAsJsonAsync(TemplatesPath, overrides, Json)).StatusCode.Should().Be(HttpStatusCode.NoContent);

            await delivery.DeliverAsync(notification, CancellationToken.None);
            _factory.Log.Requests.Should().HaveCount(2);
            _factory.Log.Requests[1].Body.Should().Contain("Custom: Test issue").And.Contain("Changed xyz123");
        }
        finally
        {
            await ResetTemplatesAsync();
        }
    }

    [Fact]
    public async Task SendTest_ToAGlobalDestination_PostsOnceToTheCanonicalUrl_AndAnswersSuccess()
    {
        var response = await _admin.PostAsJsonAsync(TestPath, new UiNotificationTestRequest("ops"), Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain(OpsToken);
        var result = JsonSerializer.Deserialize<UiNotificationTestResult>(raw, Json)!;
        result.Success.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        result.Message.Should().Be("Test notification delivered.");

        var request = _factory.Log.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.ToString().Should().Be(
            "https://discord.com/api/v10/webhooks/123456789012345678/canary-global-webhook-token-4f2e?wait=true");
    }

    [Fact]
    public async Task SendTest_ARejectedDelivery_AnswersTheReason_AndShowsAsLastDelivery_WithoutTheUrl()
    {
        _factory.Log.Status = HttpStatusCode.NotFound;
        _factory.Log.ResponseBody = "{\"message\":\"Unknown Webhook\",\"code\":10015}";

        var response = await _admin.PostAsJsonAsync(TestPath, new UiNotificationTestRequest("ops"), Json);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain(OpsToken);
        var result = JsonSerializer.Deserialize<UiNotificationTestResult>(raw, Json)!;
        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.Message.Should().Be("Not delivered: rejected 404 (webhook deleted)");

        var getResponse = await _admin.GetAsync("/api/ui/settings/notifications");
        var getRaw = await getResponse.Content.ReadAsStringAsync();
        getRaw.Should().NotContain(OpsToken);
        var settings = JsonSerializer.Deserialize<UiNotificationSettings>(getRaw, Json)!;
        var ops = settings.Destinations.Single(d => d.Name == "ops");
        ops.LastDelivery.Should().NotBeNull();
        ops.LastDelivery!.Outcome.Should().Be(NotificationOutcomes.Rejected);
        ops.LastDelivery.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task SendTest_ToAnUnknownOrInvalidDestination_Is404()
    {
        foreach (var name in new[] { "nobody", "old-teams" })
        {
            var response = await _admin.PostAsJsonAsync(TestPath, new UiNotificationTestRequest(name), Json);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        _factory.Log.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Notifications_RefuseEveryoneButTheGlobalAdmin()
    {
        var projectAdmin = Client(TestUserTokens.Scoped(TestUserTokens.ProjectA, AccessRole.Admin));
        var globalOperator = Client(TestUserTokens.Global(AccessRole.Operator));

        foreach (var client in new[] { projectAdmin, globalOperator })
        {
            (await client.GetAsync("/api/ui/settings/notifications")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var templates = new StringContent("{}", Encoding.UTF8, "application/json");
            (await client.PutAsync(TemplatesPath, templates)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.PostAsJsonAsync(TestPath, new UiNotificationTestRequest("ops"), Json)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public void ToTestResult_AFailedResultWithoutStatusCode_FormatsTheReason()
    {
        var result = UiNotificationEndpoints.ToTestResult(
            new NotificationSendResult(NotificationOutcomes.Failed, null, 1, "timed out after 10 s"));

        result.Success.Should().BeFalse();
        result.StatusCode.Should().BeNull();
        result.Message.Should().Be("Not delivered: failed (timed out after 10 s)");
    }

    [Fact]
    public void ToTestResult_ARejectedResultWithStatusCodeAndError_FormatsTheReason()
    {
        var result = UiNotificationEndpoints.ToTestResult(
            new NotificationSendResult(NotificationOutcomes.Rejected, 404, 1, "webhook deleted"));

        result.Success.Should().BeFalse();
        result.StatusCode.Should().Be(404);
        result.Message.Should().Be("Not delivered: rejected 404 (webhook deleted)");
    }

    [Fact]
    public void CurrentUser_FallsBackToSubjectThenUnknown_AndSanitizes()
    {
        var subjectOnly = new Mock<IUserAccess>();
        subjectOnly.SetupGet(a => a.Username).Returns((string?)null);
        subjectOnly.SetupGet(a => a.Subject).Returns("subject-1");
        UiNotificationEndpoints.CurrentUser(subjectOnly.Object).Should().Be("subject-1");

        var anonymous = new Mock<IUserAccess>();
        anonymous.SetupGet(a => a.Username).Returns((string?)null);
        anonymous.SetupGet(a => a.Subject).Returns((string?)null);
        UiNotificationEndpoints.CurrentUser(anonymous.Object).Should().Be("unknown");

        var newline = new Mock<IUserAccess>();
        newline.SetupGet(a => a.Username).Returns("alice\nbob");
        newline.SetupGet(a => a.Subject).Returns((string?)null);
        UiNotificationEndpoints.CurrentUser(newline.Object).Should().Be("alice\\nbob");
    }

    private sealed class ListSink(List<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Add(logEvent);
    }
}
