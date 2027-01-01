using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Security;

/// <summary>
/// Spec 051 2.1a: the configuration reads of the UI surface. A project-scoped user sees only its
/// own projects (T3), and no Settings-only value (secrets, MCP server env) leaves the API (T4).
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiConfigEndpointTests(ApiWebApplicationFactory factory)
{
    // Project C exists but is never granted. Project B stays unknown: UiSurfaceTests relies on that.
    private const string ProjectC = "6f1c2a9e-0000-0000-0000-00000000000c";
    private const string TemplateA = "7a000000-0000-0000-0000-00000000000a";
    private const string TemplateC = "7a000000-0000-0000-0000-00000000000c";
    private const string SecretCanary = "canary-project-secret-5e1f";
    private const string McpEnvCanary = "canary-mcp-env-9b2c";

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    private HttpClient Client(AccessGrant grant)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private async Task SeedAsync()
    {
        var store = factory.Services.GetRequiredService<IProjectStore>();
        await store.SaveProjectAsync(new PipelineProject
        {
            Id = TestUserTokens.ProjectA,
            Name = "Alpha",
            Secrets = new Dictionary<string, string> { ["API_TOKEN"] = SecretCanary },
            McpServers = [new McpServerConfig { Name = "grafana", Env = new Dictionary<string, string> { ["GRAFANA_TOKEN"] = McpEnvCanary } }],
        }, CancellationToken.None);
        await store.SaveProjectAsync(new PipelineProject { Id = ProjectC, Name = "Charlie", Enabled = false }, CancellationToken.None);
        await store.SaveTemplateAsync(TestUserTokens.ProjectA,
            new PipelineJobTemplate { Id = TemplateA, Name = "alpha-api", IssueProviderId = "ip", RepoProviderId = "rp" }, CancellationToken.None);
        await store.SaveTemplateAsync(ProjectC,
            new PipelineJobTemplate { Id = TemplateC, Name = "charlie-api", IssueProviderId = "ip", RepoProviderId = "rp", Enabled = false }, CancellationToken.None);
    }

    [Fact]
    public async Task Projects_AGlobalReaderSeesAll_WithoutSecrets()
    {
        await SeedAsync();

        var response = await Client(TestUserTokens.Global(AccessRole.ReadOnly)).GetAsync("/api/ui/projects");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var projects = System.Text.Json.JsonSerializer.Deserialize<List<UiProject>>(body, Json)!;
        projects.Should().Contain(new UiProject(TestUserTokens.ProjectA, "Alpha", true));
        projects.Should().Contain(new UiProject(ProjectC, "Charlie", false));
        body.Should().NotContain(SecretCanary).And.NotContain(McpEnvCanary);
    }

    [Fact]
    public async Task Projects_AScopedUserSeesOnlyItsOwn()
    {
        await SeedAsync();

        var projects = await Client(TestUserTokens.Scoped(TestUserTokens.ProjectA, AccessRole.ReadOnly))
            .GetFromJsonAsync<List<UiProject>>("/api/ui/projects", Json);

        projects.Should().Equal(new UiProject(TestUserTokens.ProjectA, "Alpha", true));
    }

    [Fact]
    public async Task Templates_OfAReadableProject_AreListed()
    {
        await SeedAsync();

        var templates = await Client(TestUserTokens.Scoped(TestUserTokens.ProjectA, AccessRole.ReadOnly))
            .GetFromJsonAsync<List<UiTemplate>>($"/api/ui/projects/{TestUserTokens.ProjectA}/templates", Json);

        templates.Should().Equal(new UiTemplate(TemplateA, "alpha-api", true));
    }

    [IdorCase("GET /api/ui/projects/{projectId}/templates")]
    [Fact]
    public async Task Templates_OfAnotherProject_Are404_LikeAMissingProject()
    {
        await SeedAsync();
        var scoped = Client(TestUserTokens.Scoped(TestUserTokens.ProjectA, AccessRole.Operator));

        (await scoped.GetAsync($"/api/ui/projects/{ProjectC}/templates")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "the project exists, but the user may not know that");
        (await scoped.GetAsync("/api/ui/projects/6f1c2a9e-0000-0000-0000-0000000000ff/templates")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Templates_OfAMissingProject_Are404_ForAGlobalReader()
    {
        var admin = Client(TestUserTokens.Global(AccessRole.Admin));

        (await admin.GetAsync("/api/ui/projects/6f1c2a9e-0000-0000-0000-0000000000ff/templates")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetAsync("/api/ui/projects/not-a-project/templates")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PipelineSettings_CarryTheGlobalValues()
    {
        var stored = await factory.Services.GetRequiredService<IPipelineConfigStore>().LoadPipelineConfigAsync(CancellationToken.None);

        var settings = await Client(TestUserTokens.Scoped(TestUserTokens.ProjectA, AccessRole.ReadOnly))
            .GetFromJsonAsync<UiPipelineSettings>("/api/ui/pipeline-settings", Json);

        settings.Should().Be(new UiPipelineSettings(stored.MaxRetries, stored.TriageRetentionDays));
    }

    [Theory]
    [InlineData("/api/ui/projects")]
    [InlineData("/api/ui/pipeline-names")]
    [InlineData("/api/ui/pipeline-settings")]
    [InlineData("/api/ui/projects/6f1c2a9e-0000-0000-0000-00000000000a/templates")]
    public async Task ConfigReads_RefuseATokenWithoutAnyRole(string path)
    {
        (await Client(AccessGrant.None).GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PipelineNames_AScopedUserSeesOnlyItsOwnProjects()
    {
        await SeedAsync();

        var names = await Client(TestUserTokens.Scoped(TestUserTokens.ProjectA, AccessRole.ReadOnly))
            .GetFromJsonAsync<List<UiPipelineName>>("/api/ui/pipeline-names", Json);

        names.Should().Contain(new UiPipelineName(TemplateA, "alpha-api", true, "Alpha", "ip", "rp"));
        names.Should().NotContain(n => n.Name == "charlie-api" || n.Id == TemplateC);
    }

    [Fact]
    public async Task PipelineNames_AGlobalReaderSeesDisabledOnesToo()
    {
        await SeedAsync();

        var names = await Client(TestUserTokens.Global(AccessRole.ReadOnly))
            .GetFromJsonAsync<List<UiPipelineName>>("/api/ui/pipeline-names", Json);

        names.Should().Contain(new UiPipelineName(TemplateC, "charlie-api", false, "Charlie", "ip", "rp"));
    }

    [Fact]
    public async Task PipelineNames_Handler_OrdersIgnoreCase_KeepsProjectlessForGlobal_AndHidesUnreadableProjects()
    {
        var beta = new PipelineJobTemplate
        {
            Id = "t-beta", Name = "Beta", Enabled = true, IssueProviderId = "i-beta", RepoProviderId = "r-beta",
        };
        var alpha = new PipelineJobTemplate
        {
            Id = "t-alpha", Name = "alpha", Enabled = false, IssueProviderId = "i-alpha", RepoProviderId = "r-alpha",
        };
        var orphan = new PipelineJobTemplate
        {
            Id = "t-orphan", Name = "orphan", Enabled = false, IssueProviderId = "i-orphan", RepoProviderId = "r-orphan",
        };
        var projects = new[]
        {
            new PipelineProject { Id = "p-a", Name = "Alpha", TemplateIds = ["t-beta"] },
            new PipelineProject { Id = "p-b", Name = "Omega", TemplateIds = ["t-alpha"] },
        };
        var store = new Mock<IProjectStore>();
        store.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(projects);
        store.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineJobTemplate[] { beta, alpha, orphan });

        var global = new Mock<IUserAccess>();
        global.Setup(a => a.CanRead(It.IsAny<string?>())).Returns(true);
        var globalResult = await UiConfigEndpoints.GetPipelineNames(global.Object, store.Object, CancellationToken.None);
        var globalOk = globalResult.Should().BeOfType<Ok<List<UiPipelineName>>>().Subject;
        globalOk.Value.Should().Equal(
            new UiPipelineName("t-alpha", "alpha", false, "Omega", "i-alpha", "r-alpha"),
            new UiPipelineName("t-beta", "Beta", true, "Alpha", "i-beta", "r-beta"),
            new UiPipelineName("t-orphan", "orphan", false, null, "i-orphan", "r-orphan"));

        var scoped = new Mock<IUserAccess>();
        scoped.Setup(a => a.CanRead(It.IsAny<string?>())).Returns<string?>(id => id == "p-a");
        var scopedResult = await UiConfigEndpoints.GetPipelineNames(scoped.Object, store.Object, CancellationToken.None);
        var scopedOk = scopedResult.Should().BeOfType<Ok<List<UiPipelineName>>>().Subject;
        scopedOk.Value.Should().Equal(new UiPipelineName("t-beta", "Beta", true, "Alpha", "i-beta", "r-beta"));
    }
}
