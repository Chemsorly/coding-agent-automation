using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// Spec 062 DD3: every route that changes connections, their owner, or what names them runs its handler under the
/// connection lock. A new such route is added here.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class ConnectionLockRouteTests(ApiWebApplicationFactory factory)
{
    private static readonly string[] LockedRoutes =
    [
        "DELETE /api/ui/settings/projects/{id}",
        "DELETE /api/ui/settings/projects/{projectId}/connections/{connectionId}",
        "DELETE /api/ui/settings/projects/{projectId}/repositories/{templateId}",
        "DELETE /api/ui/settings/projects/{projectId}/templates/{templateId}",
        "DELETE /api/ui/settings/provider-configs/{id}",
        "POST /api/config/import",
        "POST /api/ui/settings/import",
        "POST /api/ui/settings/templates/move",
        "PUT /api/ui/settings/projects",
        "PUT /api/ui/settings/projects/{projectId}/epic-tracker",
        "PUT /api/ui/settings/projects/{projectId}/repositories/{templateId}/binding",
        "PUT /api/ui/settings/projects/{projectId}/templates",
        "PUT /api/ui/settings/provider-configs",
        "PUT /api/ui/settings/provider-configs/owner",
    ];

    private IReadOnlyList<RouteEndpoint> Locked => factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
        .OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<ConnectionLockMarker>() is not null).ToList();

    [Fact]
    public void TheRoutesThatChangeConnections_AreLocked() =>
        Locked.Select(e => $"{string.Join(",", e.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods)} {e.RoutePattern.RawText}")
            .Should().BeEquivalentTo(LockedRoutes);

    /// <summary>The lock is not reentrant: a handler behind the filter that took it again would always answer 409.</summary>
    [Fact]
    public void NoHandlerBehindTheFilter_TakesTheLockAgain() =>
        Locked.SelectMany(e => e.Metadata.GetRequiredMetadata<MethodInfo>().GetParameters())
            .Should().NotContain(p => p.ParameterType == typeof(ConnectionLock));

    [Fact]
    public async Task ASaveWhileAnotherOneRuns_Answers409_AndSavesNothing()
    {
        await using var host = factory.WithWebHostBuilder(builder => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(
            builder, services => services.Replace(ServiceDescriptor.Singleton(sp => new ConnectionLock(
                sp.GetRequiredService<IDistributedLockProvider>(), TimeProvider.System, TimeSpan.FromMilliseconds(50))))));
        var admin = host.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", TestUserTokens.For(TestUserTokens.Global(AccessRole.Admin)));
        var project = new PipelineProject { Id = Guid.NewGuid().ToString(), Name = "Locked out" };
        Task<HttpResponseMessage> SaveAsync() => admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        await using (await host.Services.GetRequiredService<IDistributedLockProvider>().AcquireAsync(ConnectionLock.LockName))
        {
            var refused = await SaveAsync();
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await refused.Content.ReadFromJsonAsync<string>()).Should().Be("Another change is being saved. Try again.");
        }

        (await admin.GetAsync($"/api/ui/settings/projects/{project.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SaveAsync()).StatusCode.Should().Be(HttpStatusCode.OK, "the lock is free again");
    }
}
