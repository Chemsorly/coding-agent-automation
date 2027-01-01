using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Security;

/// <summary>
/// Spec 051 2.1b: Settings on the UI surface. Admin only; project secrets and MCP server env values
/// and headers come back masked (D4, T4), and saving the mask keeps the stored value.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiSettingsEndpointTests(ApiWebApplicationFactory factory)
{
    // Not ProjectB: UiSurfaceTests expects that one to stay unknown.
    private const string ProjectId = "6f1c2a9e-0000-0000-0000-0000000000d1";
    private const string ProfileId = "6f1c2a9e-0000-0000-0000-0000000000d4";
    private const string SecretCanary = "canary-settings-secret-71aa";
    private const string EnvCanary = "canary-settings-env-82bb";
    private const string HeaderCanary = "canary-settings-header-93cc";

    private static readonly System.Text.Json.JsonSerializerOptions Json = PipelineJsonOptions.Default;

    private HttpClient Client(AccessGrant grant)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private HttpClient Admin => Client(TestUserTokens.Global(AccessRole.Admin));

    private static McpServerConfig Grafana(string env, string header) => new()
    {
        Name = "grafana",
        Env = new Dictionary<string, string> { ["GRAFANA_TOKEN"] = env },
        Headers = new Dictionary<string, string> { ["Authorization"] = header },
    };

    private async Task<PipelineProject> SeedProjectAsync()
    {
        var project = new PipelineProject
        {
            Id = ProjectId,
            Name = "Delta",
            Secrets = new Dictionary<string, string> { ["API_TOKEN"] = SecretCanary, ["OTHER"] = "other-value" },
            McpServers = [Grafana(EnvCanary, HeaderCanary)],
        };
        await factory.Services.GetRequiredService<IProjectStore>().SaveProjectAsync(project, CancellationToken.None);
        return project;
    }

    private async Task<PipelineProject> StoredProjectAsync() =>
        (await factory.Services.GetRequiredService<IProjectStore>().GetProjectByIdAsync(ProjectId, CancellationToken.None))!;

    [Theory]
    [InlineData(AccessRole.ReadOnly)]
    [InlineData(AccessRole.Operator)]
    public async Task Settings_RefuseEveryoneButAdmin(AccessRole role)
    {
        var client = Client(TestUserTokens.Global(role));

        (await client.GetAsync("/api/ui/settings/pipeline")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/ui/settings/projects")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync("/api/ui/settings/first-run/dismiss", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Settings_RefuseAProjectOperator()
    {
        var client = Client(TestUserTokens.Scoped(ProjectId, AccessRole.Operator));

        (await client.GetAsync($"/api/ui/settings/projects/{ProjectId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Projects_MaskSecretsAndMcpEnvAndHeaders()
    {
        await SeedProjectAsync();

        var list = await Admin.GetStringAsync("/api/ui/settings/projects");
        var single = await Admin.GetStringAsync($"/api/ui/settings/projects/{ProjectId}");

        foreach (var body in new[] { list, single })
            body.Should().NotContain(SecretCanary).And.NotContain(EnvCanary).And.NotContain(HeaderCanary).And.NotContain("other-value");
        var project = System.Text.Json.JsonSerializer.Deserialize<PipelineProject>(single, Json)!;
        project.Secrets.Should().Equal(new Dictionary<string, string> { ["API_TOKEN"] = "****", ["OTHER"] = "****" });
        project.McpServers!.Single().Env["GRAFANA_TOKEN"].Should().Be("****");
        project.McpServers!.Single().Headers["Authorization"].Should().Be("****");
    }

    [Fact]
    public async Task SavingTheMaskedForm_KeepsStoredSecrets_AppliesChanges_AndDropsRemovedKeys()
    {
        await SeedProjectAsync();
        var masked = await Admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{ProjectId}", Json);

        var edited = masked! with
        {
            Name = "Delta renamed",
            Secrets = new Dictionary<string, string> { ["API_TOKEN"] = "****", ["NEW_KEY"] = "new-value" },
        };
        var response = await Admin.PutAsJsonAsync("/api/ui/settings/projects", edited, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredProjectAsync();
        stored.Name.Should().Be("Delta renamed");
        stored.Secrets.Should().Equal(new Dictionary<string, string> { ["API_TOKEN"] = SecretCanary, ["NEW_KEY"] = "new-value" });
        stored.McpServers!.Single().Env["GRAFANA_TOKEN"].Should().Be(EnvCanary);
        stored.McpServers!.Single().Headers["Authorization"].Should().Be(HeaderCanary);
    }

    [Fact]
    public async Task AMaskWithoutAStoredValue_IsRefused_AndNothingIsStored()
    {
        await SeedProjectAsync();
        var masked = await Admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{ProjectId}", Json);

        var renamedServer = masked! with { McpServers = [masked.McpServers!.Single() with { Name = "grafana-2" }] };
        var response = await Admin.PutAsJsonAsync("/api/ui/settings/projects", renamedServer, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("grafana-2").And.Contain("GRAFANA_TOKEN");
        (await StoredProjectAsync()).McpServers!.Single().Name.Should().Be("grafana");
    }

    private static readonly McpServerConfig StoredHttp = new()
    {
        Name = "docs",
        Type = "http",
        Url = "https://mcp.example.test/mcp",
        Headers = new Dictionary<string, string> { ["Authorization"] = HeaderCanary },
    };

    private static readonly McpServerConfig StoredStdio = new()
    {
        Name = "docs",
        Command = "uvx",
        Args = ["docs-mcp@1", "--read-only"],
        Env = new Dictionary<string, string> { ["DOCS_TOKEN"] = EnvCanary },
    };

    /// <summary>By name: a stored server, and the change a project admin makes to it in the form.</summary>
    private static readonly Dictionary<string, (McpServerConfig Stored, McpServerConfig Changed)> McpChanges = new()
    {
        ["other URL"] = (StoredHttp, StoredHttp with { Url = "https://other.example.test/mcp" }),
        ["other command"] = (StoredStdio, StoredStdio with { Command = "npx" }),
        ["other arguments"] = (StoredStdio, StoredStdio with { Args = ["other-mcp@1", "--read-only"] }),
        ["stdio to http"] = (StoredStdio, StoredStdio with { Type = "http", Command = null, Args = [], Url = "https://other.example.test/mcp" }),
        ["http to stdio"] = (StoredHttp, StoredHttp with { Type = "stdio", Url = null, Command = "uvx" }),
        ["switched off"] = (StoredHttp, StoredHttp with { Disabled = true }),
        ["same URL, other spelling"] = (StoredHttp, StoredHttp with { Type = "SSE", Url = " https://mcp.example.test/mcp/ ", Command = "unused" }),
        ["unused URL"] = (StoredStdio, StoredStdio with { AutoApprove = ["search"], Url = "https://unused.example.test" }),
    };

    private async Task<HttpResponseMessage> SaveMcpServerAsProjectAdminAsync(McpServerConfig stored, McpServerConfig changed, string value)
    {
        await factory.Services.GetRequiredService<IProjectStore>().SaveProjectAsync(
            await SeedProjectAsync() with { McpServers = [stored] }, CancellationToken.None);
        var admin = Client(TestUserTokens.Scoped(ProjectId, AccessRole.Admin));
        var loaded = await admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{ProjectId}", Json);

        var sent = changed with
        {
            Env = changed.Env.ToDictionary(e => e.Key, _ => value),
            Headers = changed.Headers.ToDictionary(h => h.Key, _ => value),
        };
        return await admin.PutAsJsonAsync("/api/ui/settings/projects", loaded! with { McpServers = [sent] }, Json);
    }

    [Theory]
    [InlineData("other URL")]
    [InlineData("other command")]
    [InlineData("other arguments")]
    [InlineData("stdio to http")]
    [InlineData("http to stdio")]
    public async Task ProjectSave_WithAMaskedValue_ForAnMcpServerWithAnotherTarget_IsRefused_AndNothingIsStored(string change)
    {
        var (stored, changed) = McpChanges[change];
        var response = await SaveMcpServerAsProjectAdminAsync(stored, changed, "****");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(
            "The URL or command of MCP server 'docs' changed: enter its env values and headers again.");
        (await StoredProjectAsync()).McpServers!.Single().Should().BeEquivalentTo(stored);
    }

    [Theory]
    [InlineData("other URL")]
    [InlineData("other command")]
    [InlineData("other arguments")]
    [InlineData("stdio to http")]
    [InlineData("http to stdio")]
    public async Task ProjectSave_WithEnteredValues_ForAnMcpServerWithAnotherTarget_IsStored(string change)
    {
        var (stored, changed) = McpChanges[change];
        var response = await SaveMcpServerAsProjectAdminAsync(stored, changed, "entered");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await StoredProjectAsync()).McpServers!.Single();
        (saved.Url, saved.Command).Should().Be((changed.Url, changed.Command));
        saved.Env.Values.Concat(saved.Headers.Values).Should().Equal("entered");
    }

    [Theory]
    [InlineData("switched off")]
    [InlineData("same URL, other spelling")]
    [InlineData("unused URL")]
    public async Task ProjectSave_WithAMaskedValue_ForAnMcpServerWithTheSameTarget_KeepsTheValue(string change)
    {
        var (stored, changed) = McpChanges[change];
        var response = await SaveMcpServerAsProjectAdminAsync(stored, changed, "****");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await StoredProjectAsync()).McpServers!.Single();
        saved.Env.Should().Equal(stored.Env);
        saved.Headers.Should().Equal(stored.Headers);
    }

    /// <summary>Only a global admin edits profiles, and may export every value: a new version of a server keeps its token.</summary>
    [Fact]
    public async Task AgentProfileSave_WithAMaskedValue_ForAnMcpServerWithOtherArguments_KeepsTheValue()
    {
        var store = factory.Services.GetRequiredService<IAgentProfileStore>();
        var profile = AgentRoutingTestData.Profile(ProfileId, displayName: "d4", mcpServers: [StoredStdio]);
        await store.SaveAgentProfileAsync(profile, CancellationToken.None);

        var changed = StoredStdio with { Args = ["docs-mcp@2"], Env = new Dictionary<string, string> { ["DOCS_TOKEN"] = "****" } };
        (await Admin.PutAsJsonAsync("/api/ui/settings/agent-profiles", profile with { McpServers = [changed] }, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var saved = (await store.LoadAgentProfilesAsync(CancellationToken.None)).Single(p => p.Id == ProfileId).McpServers.Single();
        saved.Args.Should().Equal("docs-mcp@2");
        saved.Env["DOCS_TOKEN"].Should().Be(EnvCanary);
    }

    [Fact]
    public async Task AgentProfiles_MaskMcpEnv_AndSavingTheMaskKeepsIt()
    {
        var store = factory.Services.GetRequiredService<IAgentProfileStore>();
        await store.SaveAgentProfileAsync(
            AgentRoutingTestData.Profile(ProfileId, displayName: "d4", mcpServers: [Grafana(EnvCanary, HeaderCanary)]),
            CancellationToken.None);

        var body = await Admin.GetStringAsync("/api/ui/settings/agent-profiles");
        body.Should().NotContain(EnvCanary).And.NotContain(HeaderCanary);

        var profile = System.Text.Json.JsonSerializer.Deserialize<UiAgentProfilesPage>(body, Json)!.Profiles.Single(p => p.Id == ProfileId);
        (await Admin.PutAsJsonAsync("/api/ui/settings/agent-profiles", profile with { DisplayName = "d4 renamed" }, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = (await store.LoadAgentProfilesAsync(CancellationToken.None)).Single(p => p.Id == ProfileId);
        stored.DisplayName.Should().Be("d4 renamed");
        stored.McpServers.Single().Env["GRAFANA_TOKEN"].Should().Be(EnvCanary);
    }

    [Fact]
    public async Task Export_IsTheOnlyUnredactedRead()
    {
        // Spec 051 Q1: the admin's backup and restore file keeps live credentials.
        await SeedProjectAsync();

        (await Admin.GetStringAsync("/api/ui/settings/export")).Should().Contain(SecretCanary);
    }

    [Fact]
    public async Task FirstRun_ReportsAndStoresTheDismissal()
    {
        (await Admin.PostAsync("/api/ui/settings/first-run/dismiss", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var state = await Admin.GetFromJsonAsync<UiFirstRunState>("/api/ui/settings/first-run", Json);

        state!.BannerDismissed.Should().BeTrue();
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IKeyValueStore>().GetAsync("first_run_banner_dismissed", CancellationToken.None))
            .Should().Be("true");
    }

    [Fact]
    public async Task PipelineConfig_RoundTrips_ThroughTheSharedValidation()
    {
        var config = await Admin.GetFromJsonAsync<PipelineConfiguration>("/api/ui/settings/pipeline", Json);

        (await Admin.PutAsJsonAsync("/api/ui/settings/pipeline", config! with { MaxRetries = -1 }, Json))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "the service surface's validation applies");
        (await Admin.PutAsJsonAsync("/api/ui/settings/pipeline", config, Json)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
