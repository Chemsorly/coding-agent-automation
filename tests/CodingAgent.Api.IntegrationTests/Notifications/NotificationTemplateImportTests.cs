using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Notifications;

/// <summary>Its own database: an import that fails half-way on InMemory (no transactions) leaves rows behind.</summary>
public sealed class NotificationTemplateImportFactory : ApiWebApplicationFactory;

/// <summary>
/// Spec 059: the config bundle carries the global notification template overrides; an import restores them, a bundle
/// without them clears them, and a bundle with invalid templates is refused before anything is cleared.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class NotificationTemplateImportTests : IClassFixture<NotificationTemplateImportFactory>
{
    private static readonly JsonSerializerOptions BundleOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly NotificationTemplate Custom = new("Run failed: {{issue.title}}", "Body {{issue.id}}");
    private static readonly Dictionary<string, NotificationTemplate> CustomTemplates = new(StringComparer.Ordinal)
    {
        [NotificationEventKinds.RunFailed] = Custom,
    };

    private readonly NotificationTemplateImportFactory _factory;
    private readonly HttpClient _operator;

    public NotificationTemplateImportTests(NotificationTemplateImportFactory factory)
    {
        _factory = factory;
        _operator = factory.CreateClient();
        _operator.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiWebApplicationFactory.ApiKey);
    }

    private INotificationTemplateStore Store => _factory.Services.GetRequiredService<INotificationTemplateStore>();

    private async Task<HttpResponseMessage> ImportAsync(string bundleJson)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(bundleJson));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "bundle.json");
        return await _operator.PostAsync("/api/config/import", content);
    }

    private Task<HttpResponseMessage> ImportAsync(ConfigBundle bundle) => ImportAsync(JsonSerializer.Serialize(bundle, BundleOptions));

    [Fact]
    public async Task ExportThenImport_RestoresTheTemplates()
    {
        await Store.SaveAsync(CustomTemplates, CancellationToken.None);

        var exported = await _operator.GetStringAsync("/api/config/export");
        JsonElement.Parse(exported).GetProperty("notificationTemplates").GetString().Should().NotBeNullOrEmpty();
        await Store.SaveAsync(new Dictionary<string, NotificationTemplate>(), CancellationToken.None);

        (await ImportAsync(exported)).StatusCode.Should().Be(HttpStatusCode.OK);

        var loaded = await Store.GetAsync(CancellationToken.None);
        loaded.Should().ContainKey(NotificationEventKinds.RunFailed);
        loaded[NotificationEventKinds.RunFailed].Should().Be(Custom);
    }

    [Fact]
    public async Task ABundleWithoutTemplates_ClearsTheStoredOverrides()
    {
        await Store.SaveAsync(CustomTemplates, CancellationToken.None);

        (await ImportAsync(new ConfigBundle())).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Store.GetAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        """{"templates":{"run.failed":{"title":"Title {{issue.title}}","body":"Body {{bogus.placeholder}}"}}}""",
        "bogus.placeholder")]
    [InlineData(
        """{"templates":{"run.unknown":{"title":"Title","body":"Body"}}}""",
        "Unknown event 'run.unknown'.")]
    [InlineData("{not json", "cannot be read")]
    public async Task ABundleWithInvalidTemplates_Is400_AndChangesNothing(string notificationTemplates, string reason)
    {
        await Store.SaveAsync(CustomTemplates, CancellationToken.None);

        var response = await ImportAsync(new ConfigBundle { NotificationTemplates = notificationTemplates });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Invalid notification templates").And.Contain(reason);
        (await Store.GetAsync(CancellationToken.None))[NotificationEventKinds.RunFailed].Should().Be(Custom,
            "the bundle was refused before anything was cleared");
    }
}
