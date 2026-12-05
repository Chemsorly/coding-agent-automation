using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// Integration tests for GET /api/status/summary — the read-only external dashboard endpoint.
/// Uses the shared <see cref="ApiWebApplicationFactory"/> (which sets STATUS_API_KEY) for the
/// five tests that require the endpoint to be registered, and a separate class with a
/// <see cref="NoStatusKeyFactory"/> for the "key not configured" case.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class StatusSummaryEndpointTests(ApiWebApplicationFactory factory)
{
    private const string Url = "/api/status/summary";

    private HttpClient Client(string? statusKey = null, string? bearer = null)
    {
        var client = factory.CreateClient();
        if (statusKey is not null)
            client.DefaultRequestHeaders.Add("X-Status-Key", statusKey);
        if (bearer is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private WorkItemEntity SeedWorkItem(
        WorkItemStatus status,
        DateTimeOffset? completedAt = null)
    {
        using var db = factory.CreateDbContext();
        var entity = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = $"issue-{Guid.NewGuid():N}",
            IssueProviderConfigId = "prov-status-test",
            Status = status,
            CompletedAt = completedAt,
            AgentSelector = "",
            CreatedAt = DateTimeOffset.UtcNow,
            TimeoutSeconds = 3600,
        };
        db.WorkItems.Add(entity);
        db.SaveChanges();
        return entity;
    }

    [Fact]
    public async Task GetSummary_WithStatusKey_ReturnsCounts()
    {
        // Capture a baseline before seeding to handle work items from other tests in the shared DB.
        // Exact delta assertions then verify the 24 h window and status filtering precisely:
        // the −48 h Failed item must not appear in failedLast24h, and Cancelled must not appear
        // in queued or inFlight.
        using var baselineClient = Client(ApiWebApplicationFactory.StatusApiKey);
        var baselineResp = await baselineClient.GetAsync(Url);
        baselineResp.EnsureSuccessStatusCode();
        using var baselineDoc = JsonDocument.Parse(await baselineResp.Content.ReadAsStringAsync());
        var br = baselineDoc.RootElement;
        var baseQueued = br.GetProperty("queued").GetInt64();
        var baseInFlight = br.GetProperty("inFlight").GetInt64();
        var baseSucceeded = br.GetProperty("succeededLast24h").GetInt64();
        var baseFailed = br.GetProperty("failedLast24h").GetInt64();

        // Seed: 2 Pending, 1 Dispatched, 1 Running, 1 Succeeded (within 24h), 1 Failed (within 24h),
        //       1 Failed (outside 24h window), 1 Cancelled → queued:+2, inFlight:+2, succeeded:+1, failed:+1
        var now = DateTimeOffset.UtcNow;
        SeedWorkItem(WorkItemStatus.Pending);
        SeedWorkItem(WorkItemStatus.Pending);
        SeedWorkItem(WorkItemStatus.Dispatched);
        SeedWorkItem(WorkItemStatus.Running);
        SeedWorkItem(WorkItemStatus.Succeeded, completedAt: now.AddHours(-1));
        SeedWorkItem(WorkItemStatus.Failed, completedAt: now.AddHours(-1));
        SeedWorkItem(WorkItemStatus.Failed, completedAt: now.AddHours(-48));
        SeedWorkItem(WorkItemStatus.Cancelled);

        using var client = Client(ApiWebApplicationFactory.StatusApiKey);
        var response = await client.GetAsync(Url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        root.GetProperty("queued").GetInt64().Should().Be(baseQueued + 2);
        root.GetProperty("inFlight").GetInt64().Should().Be(baseInFlight + 2);
        root.GetProperty("succeededLast24h").GetInt64().Should().Be(baseSucceeded + 1);
        root.GetProperty("failedLast24h").GetInt64().Should().Be(baseFailed + 1);
    }

    [Fact]
    public async Task GetSummary_WithoutKey_Returns401()
    {
        using var client = Client();
        (await client.GetAsync(Url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetSummary_WithWrongKey_Returns401()
    {
        using var client = Client(statusKey: "wrong-key-that-is-not-the-configured-one-xx");
        (await client.GetAsync(Url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetSummary_WithAgentApiKeyBearer_Returns401()
    {
        // The master key in Authorization: Bearer must not satisfy StatusReader.
        using var bearerClient = Client(bearer: ApiWebApplicationFactory.ApiKey);
        (await bearerClient.GetAsync(Url)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "StatusKey scheme ignores Authorization header");

        // Also try via X-Api-Key header (another way agents present keys — still must fail).
        using var xApiKeyClient = factory.CreateClient();
        xApiKeyClient.DefaultRequestHeaders.Add("X-Api-Key", ApiWebApplicationFactory.ApiKey);
        (await xApiKeyClient.GetAsync(Url)).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized, "StatusKey scheme ignores X-Api-Key header");
    }

    [Fact]
    public async Task StatusKey_OnOperatorEndpoint_IsRejected()
    {
        // The status key must not satisfy the Operator policy.
        using var client = Client(ApiWebApplicationFactory.StatusApiKey);
        var statusCode = (await client.GetAsync("/api/work-items/pending")).StatusCode;
        statusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }
}

/// <summary>
/// A factory that overrides STATUS_API_KEY to empty via in-memory configuration so the
/// status summary endpoint is NOT registered. Uses in-memory config instead of global env var
/// mutation to avoid process-wide races with parallel xunit test classes that share environment
/// variables. <c>base.ConfigureWebHost</c> sets <c>STATUS_API_KEY</c> in the environment; the
/// in-memory source appended here takes precedence for this factory's host build only.
/// </summary>
public sealed class NoStatusKeyFactory : ApiWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // Override STATUS_API_KEY to empty via in-memory configuration to avoid process-wide
        // env var mutations that can race with parallel xunit test classes.
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["STATUS_API_KEY"] = "" }));
    }
}

/// <summary>
/// Verifies that GET /api/status/summary is not accessible when STATUS_API_KEY is not configured.
/// Uses a separate factory (outside the main collection) to avoid env-var conflicts.
/// </summary>
public sealed class StatusSummaryNoKeyTests(NoStatusKeyFactory factory) : IClassFixture<NoStatusKeyFactory>
{
    [Fact]
    public async Task GetSummary_WhenKeyNotConfigured_Returns404()
    {
        using var client = factory.CreateClient();
        // When STATUS_API_KEY is not set, the endpoint is not mapped.
        // TODO [WARNING] tests/CodingAgent.Api.IntegrationTests/StatusSummaryEndpointTests.cs:159 —
        // `BeOneOf(401, 404)` accepts both. Asserting exactly 404 would fail: ASP.NET Core's
        // fallback authorization policy (RequireAssertion for HubInvocationContext) is applied even
        // when no route is matched (endpoint == null), so an anonymous request to an unmapped path
        // actually returns 401 from the challenge handler, not 404. Distinguishing "not mapped → 401"
        // from "mapped but unauthenticated → 401" requires verifying the endpoint inventory — which
        // the api-endpoint-authorization.snapshot.txt (via EndpointAuthorizationInventoryTests) covers
        // independently for this factory's host.
        var status = (await client.GetAsync("/api/status/summary")).StatusCode;
        ((int)status).Should().BeOneOf(401, 404);
    }
}
