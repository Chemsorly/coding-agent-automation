using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Client;
using CodingAgent.Api.IntegrationTests.Connections;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// Integration tests for /api/config endpoints.
/// All endpoints require OperatorApiKey (raw master key with no agentId).
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class ConfigEndpointTests
{
    private static readonly System.Text.Json.JsonSerializerOptions CaseInsensitiveOptions =
        new() { PropertyNameCaseInsensitive = true };
    private static readonly System.Text.Json.JsonSerializerOptions CamelCaseEnumOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly HttpClient _admin;

    public ConfigEndpointTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        // Operator auth: master key, no agentId query parameter
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiWebApplicationFactory.ApiKey);
        // Spec 051: Settings writes, import and export moved to the UI surface (/api/ui/settings, admin).
        _admin = factory.CreateClient();
        _admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", Security.TestUserTokens.For(Security.TestUserTokens.Global(CodingAgent.Contracts.Auth.AccessRole.Admin)));
    }

    // ── AgentProfiles ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AgentProfiles_TwoPutsWithSameId_ProduceOneRow()
    {
        var profileId = Guid.NewGuid().ToString();  // must be a parseable Guid (PostgresConfigurationStore validation)
        var profile = AgentRoutingTestData.Profile(profileId, displayName: $"Upsert agent {profileId[..8]}");

        // Two PUTs with the same Id
        var r1 = await _admin.PutAsJsonAsync("/api/ui/settings/agent-profiles", profile, PipelineJsonOptions.Default);
        r1.StatusCode.Should().Be(HttpStatusCode.OK);

        var profileUpdated = profile with { DisplayName = $"Updated agent {profileId[..8]}" };
        var r2 = await _admin.PutAsJsonAsync("/api/ui/settings/agent-profiles", profileUpdated, PipelineJsonOptions.Default);
        r2.StatusCode.Should().Be(HttpStatusCode.OK);

        // GET should return the profile (upsert — only one row)
        var response = await _admin.GetAsync("/api/ui/settings/agent-profiles");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var profiles = (await response.Content.ReadFromJsonAsync<UiAgentProfilesPage>(PipelineJsonOptions.Default))?.Profiles;
        profiles.Should().NotBeNull();
        profiles!.Where(p => p.Id == profileId).Should().HaveCount(1,
            "two PUTs with the same ID must produce exactly one row (upsert semantics)");
    }

    // TODO: [WARNING] A test required by issue #3560 is missing from this file: "An export and import round trip
    // keeps jobTemplate" — verifies export/import path preserves the field. (The jobTemplate round trip and the
    // unknown-key 400 are in AgentRoutingSettingsEndpointTests.)

    // ── ProviderConfigs ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ProviderConfigs_SaveThenGetReturnsRedactedValues()
    {
        var config = new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),  // must be a parseable Guid (PostgresConfigurationStore validation)
            Kind = ProviderKind.Issue,
            DisplayName = "Test Provider",
            // TODO: this fixture uses lowercase "github" which relies on OrdinalIgnoreCase comparison in
            //       ProviderFactory. If comparisons ever change to case-sensitive (e.g. direct == on
            //       ProviderTypes.GitHub constant), this fixture would silently stop exercising the right
            //       branch. Migrate to ProviderTypes.GitHub for correctness.
            //       Tracked by correctness review finding (WARNING).
            ProviderType = "github",
            Settings = new Dictionary<string, string>
            {
                ["apiToken"] = "super-secret-token",
                ["baseUrl"] = "https://api.github.com"
            },
            Secrets = new Dictionary<string, string>
            {
                ["privateKeyPem"] = "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAK...",
                ["webhookSecret"] = "wh-secret-value"
            }
        };

        // PUT with real values
        var put = await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", config, PipelineJsonOptions.Default);
        put.StatusCode.Should().Be(HttpStatusCode.OK);

        // GET should return redacted values ("****")
        var response = await _client.GetAsync($"/api/config/provider-configs?kind={config.Kind}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var configs = await response.Content.ReadFromJsonAsync<List<ProviderConfig>>(PipelineJsonOptions.Default);
        configs.Should().NotBeNull();

        var saved = configs!.FirstOrDefault(c => c.Id == config.Id);
        saved.Should().NotBeNull();
        saved!.Settings.Should().NotBeNull();
        saved.Settings!.Values.Should().AllSatisfy(v => v.Should().Be("****"),
            "GET /api/config/provider-configs must redact all Settings values");
        saved.Settings.Keys.Should().BeEquivalentTo(config.Settings.Keys,
            "Settings key names must be preserved");
        saved.Secrets.Should().NotBeNull();
        saved.Secrets!.Values.Should().AllSatisfy(v => v.Should().Be("****"),
            "GET /api/config/provider-configs must redact all Secrets values");
        saved.Secrets.Keys.Should().BeEquivalentTo(config.Secrets.Keys,
            "Secrets key names must be preserved");
    }

    [Fact]
    public async Task SaveRepositoryProvider_WithSecrets_Returns400()
    {
        // A repository provider must not carry the five repository-settings fields;
        // they live on the pipeline job template now (issue #3575).
        // TODO: [WARNING] This test exercises only the Secrets field. The validation in
        // ConfigEndpoints.SaveProviderConfig checks all five fields (RequiredLabels, Secrets,
        // SetupSteps, SteeringContent, BlacklistedPaths) in a single OR condition. If any one of
        // the other four branches were accidentally removed, this test would still pass. Add separate
        // tests (or parametrize) for each of the remaining four fields to satisfy the acceptance
        // criterion "Saving a repository provider with any of the five fields is refused."
        var config = new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),
            Kind = ProviderKind.Repository,
            DisplayName = "Repo with secrets",
            ProviderType = "github",
            Settings = new Dictionary<string, string>
            {
                ["owner"] = "myorg",
                ["repo"] = "myrepo",
                ["baseBranch"] = "main",
            },
            Secrets = new Dictionary<string, string>
            {
                ["MY_SECRET"] = "should-be-refused"
            }
        };

        var put = await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", config, PipelineJsonOptions.Default);

        put.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "saving a repository provider with Secrets set must be refused (settings moved to the template)");
        var body = await put.Content.ReadAsStringAsync();
        body.Should().Contain("pipeline job template",
            "the error message must tell the user where to set the fields");
    }

    [Fact]
    public async Task SaveTemplate_WithInvalidSecretName_Returns400()
    {
        // Template saves go through /api/ui/settings/projects/{projectId}/templates (admin, spec 051 2.1b).
        // Create a fresh project so the template won't collide with templates from other tests.
        var projectGuid = Guid.NewGuid();
        var projectId = projectGuid.ToString();
        var project = new PipelineProject { Id = projectId, Name = $"TestProject-{projectGuid:N}" };
        await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = $"Template-{Guid.NewGuid()}",
            IssueProviderId = Guid.NewGuid().ToString(),
            RepoProviderId = Guid.NewGuid().ToString(),
            Enabled = true,
            Secrets = new Dictionary<string, string>
            {
                ["123invalid"] = "value"  // starts with digit — invalid
            }
        };

        var put = await PutTemplateAsync(projectId, template);

        put.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a secret name starting with a digit must be refused");
        var body = await put.Content.ReadAsStringAsync();
        body.Should().Contain("123invalid", "the error message must name the invalid key");
    }

    // ── Secret names and setup steps (#5018) ─────────────────────────────────────

    private const string InvalidNameReason =
        "Secret name 'MY-TOKEN' is invalid; names must start with a letter or underscore and contain only letters, digits and underscores.";
    private const string IncompleteStepReason = "Each setup step must have a name and a command.";
    private const string RefusedImport = "Invalid secrets or setup steps: ";

    [Fact]
    public async Task SaveProject_WithInvalidSecretName_Returns400_AndKeepsTheStoredProject()
    {
        var project = ProjectWithSecrets(("MY_TOKEN", "old"));
        using var seeded = await PutProjectAsync(project);
        seeded.StatusCode.Should().Be(HttpStatusCode.OK, "seeding the project must succeed");
        var before = await StoredProjectSettingsAsync(project.Id);

        using var response = await PutProjectAsync(
            project with { Secrets = new() { ["MY_TOKEN"] = "new", ["MY-TOKEN"] = "value" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<string>()).Should().Be(InvalidNameReason);
        (await StoredProjectSettingsAsync(project.Id)).Should().Be(before);
    }

    [Fact]
    public async Task SaveProject_NewProjectWithInvalidSecretName_Returns400_AndStoresNothing()
    {
        var project = ProjectWithSecrets(("MY-TOKEN", "value"));

        using var response = await PutProjectAsync(project);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await using var db = _factory.CreateDbContext();
        (await db.Projects.AnyAsync(p => p.Id == Guid.Parse(project.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task SaveProject_WithValidSecretName_StoresIt()
    {
        var project = ProjectWithSecrets(("MY_TOKEN", "value"));

        using var response = await PutProjectAsync(project);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = JsonSerializer.Deserialize<PipelineProject>(
            await StoredProjectSettingsAsync(project.Id), PipelineJsonOptions.Default);
        stored!.Secrets.Should().BeEquivalentTo(new Dictionary<string, string> { ["MY_TOKEN"] = "value" });
    }

    [Theory]
    [InlineData("", "dotnet restore")]
    [InlineData("Restore", "  ")]
    [InlineData(null, null)]
    public async Task SaveTemplate_WithIncompleteSetupStep_Returns400_AndStoresNothing(string? name, string? command)
    {
        var projectId = await CreateProjectAsync($"Setup Steps {Guid.NewGuid():N}");
        var template = NewTemplate("Setup Steps", $"repo-{Guid.NewGuid():N}") with { SetupSteps = [Step(name, command)] };

        using var response = await PutTemplateAsync(projectId, template);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<string>()).Should().Be(IncompleteStepReason);
        await using var db = _factory.CreateDbContext();
        (await db.PipelineJobTemplates.AnyAsync(t => t.Id == Guid.Parse(template.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task ConfigImport_InvalidProjectSecretName_Returns400NamingTheProject()
    {
        using var response = await PostProjectBundleAsync([ImportedProject("Shop", ("MY-TOKEN", "value"))], []);

        (await RefusedImportMessageAsync(response)).Should().Be($"{RefusedImport}Project 'Shop': {InvalidNameReason}");
    }

    [Theory]
    [InlineData("MY-TOKEN", "Restore", "dotnet restore", InvalidNameReason)]
    [InlineData("MY_TOKEN", "", "dotnet restore", IncompleteStepReason)]
    [InlineData("MY_TOKEN", "Restore", "  ", IncompleteStepReason)]
    [InlineData("MY_TOKEN", null, "dotnet restore", IncompleteStepReason)]
    [InlineData("MY_TOKEN", "Restore", null, IncompleteStepReason)]
    [InlineData("MY_TOKEN", null, null, IncompleteStepReason)]
    public async Task ConfigImport_TemplateThatASaveWouldRefuse_Returns400NamingIt(
        string secretName, string? stepName, string? stepCommand, string reason)
    {
        var project = ImportedProject("Shop");

        using var response = await PostProjectBundleAsync(
            [project], [ImportedTemplate(project.Id, "Shop API", secretName, Step(stepName, stepCommand))]);

        (await RefusedImportMessageAsync(response)).Should().Be($"{RefusedImport}Template 'Shop API': {reason}");
    }

    [Fact]
    public async Task ConfigImport_SeveralInvalidEntries_NamesEachOfThem_AndKeepsTheConfiguration()
    {
        var storedProject = ProjectWithSecrets(("MY_TOKEN", "old"));
        using var seededProject = await PutProjectAsync(storedProject);
        seededProject.StatusCode.Should().Be(HttpStatusCode.OK, "seeding the project must succeed");
        var storedTemplate = NewTemplate("Stored before import", $"repo-{Guid.NewGuid():N}");
        using var seededTemplate = await PutTemplateAsync(storedProject.Id, storedTemplate);
        seededTemplate.StatusCode.Should().Be(HttpStatusCode.OK, "seeding the template must succeed");
        var settingsBefore = await StoredProjectSettingsAsync(storedProject.Id);
        var configurationBefore = await StoredTemplateConfigurationAsync(storedTemplate.Id);
        var shop = ImportedProject("Shop", ("MY-TOKEN", "value"));
        var billing = ImportedProject("Billing", ("MY_TOKEN", "value"));
        var warehouse = ImportedProject("Warehouse", ("MY_TOKEN", "value"), ("MY-TOKEN", "value"));
        var complete = Step("Restore", "dotnet restore");
        var templates = new[]
        {
            ImportedTemplate(shop.Id, "Shop API", "MY-TOKEN", complete),
            ImportedTemplate(billing.Id, "Billing API", "MY_TOKEN", complete),
            ImportedTemplate(warehouse.Id, "Warehouse API", "MY_TOKEN", complete, Step("Build", "")),
        };

        using var response = await PostProjectBundleAsync([shop, billing, warehouse], templates);

        (await RefusedImportMessageAsync(response)).Should().Be(
            $"{RefusedImport}Project 'Shop': {InvalidNameReason} Project 'Warehouse': {InvalidNameReason} " +
            $"Template 'Shop API': {InvalidNameReason} Template 'Warehouse API': {IncompleteStepReason}");
        (await StoredProjectSettingsAsync(storedProject.Id)).Should().Be(settingsBefore, "a refused import must not change the configuration");
        (await StoredTemplateConfigurationAsync(storedTemplate.Id)).Should().Be(configurationBefore);
        await using var read = _factory.CreateDbContext();
        (await read.Projects.AnyAsync(p => p.Id == billing.Id)).Should().BeFalse("a refused import must not store any of its projects");
        (await read.PipelineJobTemplates.AnyAsync(t => t.Id == templates[1].Id)).Should().BeFalse();
    }

    [Fact]
    public async Task ConfigImport_ValidSecretNamesAndSetupSteps_AreStored()
    {
        var project = ImportedProject("Shop", ("MY_TOKEN", "value"));
        var template = ImportedTemplate(project.Id, "Shop API", "REPO_TOKEN", Step("Restore", "dotnet restore"));

        using var response = await PostProjectBundleAsync([project], [template]);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = _factory.CreateDbContext();
        (await db.Projects.SingleAsync(p => p.Id == project.Id)).Settings.Should().Be(project.Settings);
        var stored = JsonSerializer.Deserialize<PipelineJobTemplate>(
            await StoredTemplateConfigurationAsync(template.Id.ToString()), PipelineJsonOptions.Lenient);
        stored!.Secrets.Should().ContainKey("REPO_TOKEN");
        stored.SetupSteps.Should().Equal(Step("Restore", "dotnet restore"));
    }

    [Fact]
    public async Task ConfigImport_TemplateWithPascalCaseKeys_IsCheckedAsTheStoreReadsIt()
    {
        var project = ImportedProject("Shop");
        var id = Guid.NewGuid();
        var template = new JobTemplateDto
        {
            Id = id,
            ProjectId = project.Id,
            Name = "Shop API",
            // Serialized without the camelCase policy, so every key starts with a capital letter.
            Configuration = JsonSerializer.Serialize(new
            {
                Id = id,
                Name = "Shop API",
                IssueProviderId = "issues",
                RepoProviderId = "repo",
                Secrets = new Dictionary<string, string> { ["MY-TOKEN"] = "value" }
            })
        };

        using var response = await PostProjectBundleAsync([project], [template]);

        (await RefusedImportMessageAsync(response)).Should().Be($"{RefusedImport}Template 'Shop API': {InvalidNameReason}");
    }

    [Fact]
    public async Task ConfigImport_EntriesWithoutContent_AreNotRefused()
    {
        var project = new ProjectDto { Id = Guid.NewGuid(), Name = "Empty", Settings = "null" };
        var templates = new[] { null, " ", "null" }
            .Select(configuration => new JobTemplateDto
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                Name = "Empty",
                Configuration = configuration
            })
            .ToArray();

        using var response = await PostProjectBundleAsync([project], templates);
        // The entries cannot be loaded, so the import that stored them is replaced before the next test reads them.
        using var cleared = await PostProjectBundleAsync([], []);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        cleared.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static PipelineProject ProjectWithSecrets(params (string Name, string Value)[] secrets) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = $"Secret names {Guid.NewGuid():N}",
        Secrets = secrets.ToDictionary(s => s.Name, s => s.Value)
    };

    private Task<HttpResponseMessage> PutProjectAsync(PipelineProject project) =>
        _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

    private async Task<string> StoredProjectSettingsAsync(string projectId)
    {
        await using var db = _factory.CreateDbContext();
        return (await db.Projects.AsNoTracking().SingleAsync(p => p.Id == Guid.Parse(projectId))).Settings!;
    }

    private async Task<string> StoredTemplateConfigurationAsync(string templateId)
    {
        await using var db = _factory.CreateDbContext();
        return (await db.PipelineJobTemplates.AsNoTracking().SingleAsync(t => t.Id == Guid.Parse(templateId))).Configuration!;
    }

    /// <summary>A setup step, or a null entry (a JSON body can hold one) when it has neither a name nor a command.</summary>
    private static SetupStep Step(string? name, string? command) =>
        name is null && command is null ? null! : new SetupStep { Name = name!, Command = command! };

    private static ProjectDto ImportedProject(string name, params (string Name, string Value)[] secrets)
    {
        var id = Guid.NewGuid();
        var settings = ProjectWithSecrets(secrets) with { Id = id.ToString(), Name = name };
        return new ProjectDto
        {
            Id = id,
            Name = name,
            Enabled = true,
            Settings = JsonSerializer.Serialize(settings, PipelineJsonOptions.Default)
        };
    }

    private static JobTemplateDto ImportedTemplate(Guid projectId, string name, string secretName, params SetupStep[] steps)
    {
        var id = Guid.NewGuid();
        var template = NewTemplate(name, $"repo-{id:N}") with
        {
            Id = id.ToString(),
            Secrets = new() { [secretName] = "value" },
            SetupSteps = steps
        };
        return new JobTemplateDto
        {
            Id = id,
            ProjectId = projectId,
            Name = name,
            Configuration = JsonSerializer.Serialize(template, PipelineJsonOptions.Default)
        };
    }

    private Task<HttpResponseMessage> PostProjectBundleAsync(ProjectDto[] projects, JobTemplateDto[] templates) =>
        PostImportFileAsync(JsonSerializer.Serialize(
            new ConfigBundle { ProviderConfigs = [], Projects = [.. projects], JobTemplates = [.. templates] },
            CamelCaseEnumOptions));

    private static async Task<string> RefusedImportMessageAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result!.Success.Should().BeFalse();
        return result.Message;
    }

    [Fact]
    public async Task ImportBundle_WithProviderCarryingLabelsAndSecrets_MovesThemOntoTemplate()
    {
        // Build a bundle that simulates an older export where the repository provider still
        // carries the five repository-settings fields. After import the migration helper
        // MigrateRepositorySettingsFromProvidersAsync should copy them onto the template
        // and clear them from the provider.
        var projectGuid = Guid.NewGuid();
        var providerGuid = Guid.NewGuid();
        const string providerId = "rp-import-migrate-1";
        var templateGuid = Guid.NewGuid();

        var providerConfig = new ProviderConfig
        {
            Id = providerId,
            Kind = ProviderKind.Repository,
            ProviderType = "github",
            DisplayName = "Bundle Provider",
            Settings = new Dictionary<string, string> { ["owner"] = "org", ["repo"] = "repo" },
            RequiredLabels = ["kiro", "dotnet"],
            Secrets = new Dictionary<string, string> { ["API_KEY"] = "bundle-secret" },
        };
        var template = new PipelineJobTemplate
        {
            Id = templateGuid.ToString(),
            Name = "Bundle Template",
            IssueProviderId = "ip-bundle-1",
            RepoProviderId = providerId,
            Enabled = true,
            // No RequiredLabels or Secrets — they should come from the provider during migration
        };
        var issueProvider = new ProviderConfig
        {
            Id = "ip-bundle-1",
            Kind = ProviderKind.Issue,
            ProviderType = "github",
            DisplayName = "Bundle Issue",
            Settings = new Dictionary<string, string>(),
        };

        var bundleOptions = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        var bundle = new
        {
            providerConfigs = new[]
            {
                new { id = providerGuid, kind = ProviderKind.Repository, displayName = "Bundle Provider", providerType = "github", enabled = true,
                      configuration = System.Text.Json.JsonSerializer.Serialize(providerConfig, PipelineJsonOptions.Default) },
                new { id = Guid.NewGuid(), kind = ProviderKind.Issue, displayName = "Bundle Issue", providerType = "github", enabled = true,
                      configuration = System.Text.Json.JsonSerializer.Serialize(issueProvider, PipelineJsonOptions.Default) },
            },
            projects = new[]
            {
                new { id = projectGuid, name = "Bundle Project", enabled = true, description = (string?)null, settings = (string?)null }
            },
            jobTemplates = new[]
            {
                new { id = templateGuid, projectId = projectGuid, name = "Bundle Template",
                      configuration = System.Text.Json.JsonSerializer.Serialize(template, PipelineJsonOptions.Default) }
            }
        };

        var bundleJson = System.Text.Json.JsonSerializer.Serialize(bundle, bundleOptions);
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(bundleJson))
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") }
        }, "file", "bundle.json");

        var importResponse = await _client.PostAsync("/api/config/import", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK, "import must succeed");

        // Verify: template must now carry RequiredLabels and Secrets (migrated from provider)
        var templatesResponse = await _client.GetAsync("/api/config/templates");
        templatesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var templates = await templatesResponse.Content.ReadFromJsonAsync<List<PipelineJobTemplate>>(PipelineJsonOptions.Default);
        var importedTemplate = templates!.FirstOrDefault(t => t.Id == templateGuid.ToString());
        importedTemplate.Should().NotBeNull("imported template must be retrievable");
        importedTemplate!.RequiredLabels.Should().BeEquivalentTo(["kiro", "dotnet"],
            "RequiredLabels must be migrated from provider to template");
        importedTemplate.Secrets.Should().ContainKey("API_KEY").WhoseValue.Should().Be("bundle-secret",
            "Secrets must be migrated to template (the template GET endpoint does not redact secret values — only the provider config GET does)");

        // Verify: provider must no longer carry the five fields
        var providersResponse = await _client.GetAsync($"/api/config/provider-configs?kind=Repository");
        providersResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var providers = await providersResponse.Content.ReadFromJsonAsync<List<ProviderConfig>>(PipelineJsonOptions.Default);
        var importedProvider = providers!.FirstOrDefault(p => p.Id == providerId);
        importedProvider.Should().NotBeNull("imported provider must be retrievable");
        importedProvider!.RequiredLabels.Should().BeNullOrEmpty(
            "RequiredLabels must be cleared from provider after migration");
        importedProvider.Secrets.Should().BeNullOrEmpty(
            "Secrets must be cleared from provider after migration");
    }

    // ── Auth: operator vs agent key ────────────────────────────────────────────────

    [Fact]
    public async Task ConfigEndpoint_RequiresOperatorKey_RejectsAgentDerivedKey()
    {
        // Agent-derived key: agentId query param triggers HMAC derivation path in auth handler
        // which emits auth_kind=agent claim → OperatorApiKey policy rejects it
        using var agentClient = _factory.CreateClient();
        var agentId = "test-agent-123";
        var hmac = new System.Security.Cryptography.HMACSHA256(
            System.Text.Encoding.UTF8.GetBytes(ApiWebApplicationFactory.ApiKey));
        var derivedKey = Convert.ToHexString(
            hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(agentId))).ToLowerInvariant();

        agentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", derivedKey);

        // Derived key without ?agentId would be treated as an unknown master key → 401
        // With ?agentId it becomes auth_kind=agent → 403 on OperatorApiKey policy
        var response = await agentClient.GetAsync($"/api/config/quality-gate-configs?agentId={agentId}");
        // Should be Forbidden (403) because auth_kind=agent is rejected by OperatorApiKey
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfigEndpoint_SucceedsWithMasterKey_NoAgentId()
    {
        // Master key with no agentId → auth_kind=operator → OperatorApiKey passes
        var response = await _admin.GetAsync("/api/ui/settings/agent-profiles");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Builds an HttpClient authenticated as <paramref name="agentId"/> with the key the Job
    /// Controller would derive for it — HMAC-SHA256(master, agentId), matching
    /// <c>AgentApiKeyAuthHandler</c>.
    /// </summary>
    private HttpClient CreateAgentClient(string agentId)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(
            System.Text.Encoding.UTF8.GetBytes(ApiWebApplicationFactory.ApiKey));
        var derivedKey = Convert.ToHexString(
            hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(agentId))).ToLowerInvariant();

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", derivedKey);
        return client;
    }

    /// <summary>
    /// An agent-derived key reaches the assignment for the work item it was dispatched for.
    /// </summary>
    [Fact]
    public async Task WorkItemAssignment_AllowsAgentDerivedKey_ForItsOwnWorkItem()
    {
        var agentId = "work-item-agent-456";
        var workItemId = SeedWorkItemAssignedTo(agentId);

        using var agentClient = CreateAgentClient(agentId);

        var response = await agentClient.GetAsync(
            $"/api/work-items/{workItemId}/assignment?agentId={agentId}");

        // Authorization passes; the seeded payload has no configs to enrich, so the endpoint
        // answers 503 (retry) rather than serving an assignment without configs.
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// The same key must not reach another work item's assignment. The payload carries repository
    /// tokens and project secrets, so an unbound agent key would expose every credential in the
    /// system to any single compromised pod.
    /// </summary>
    [Fact]
    public async Task WorkItemAssignment_RejectsAgentDerivedKey_ForAnotherAgentsWorkItem()
    {
        var callerAgentId = "nosy-agent-1";
        var otherAgentId = "victim-agent-2";
        SeedWorkItemAssignedTo(callerAgentId);
        var foreignWorkItemId = SeedWorkItemAssignedTo(otherAgentId);

        using var agentClient = CreateAgentClient(callerAgentId);

        var response = await agentClient.GetAsync(
            $"/api/work-items/{foreignWorkItemId}/assignment?agentId={callerAgentId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an agent key must only reach the work item it was dispatched for");
    }

    /// <summary>
    /// Control-plane routes are operator-only. An agent that could claim, requeue or enumerate
    /// work items could starve or hijack the whole queue.
    /// </summary>
    [Theory]
    [InlineData("/api/work-items/pending")]
    [InlineData("/api/work-items/active")]
    [InlineData("/api/work-items/staleness")]
    public async Task WorkItemControlPlaneEndpoints_RejectAgentDerivedKey(string path)
    {
        var agentId = "control-plane-agent-789";
        using var agentClient = CreateAgentClient(agentId);

        var response = await agentClient.GetAsync($"{path}?agentId={agentId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            $"{path} is control plane and must require the operator key");
    }

    [Fact]
    public async Task WorkItemControlPlaneEndpoints_AllowOperatorKey()
    {
        var response = await _client.GetAsync("/api/work-items/pending");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Seeds a Dispatched work item owned by <paramref name="agentId"/>, mirroring what the Job
    /// Controller records when it claims an item (AssignedAgentId = the K8s Job name, which the
    /// pod reports as its AGENT_ID).
    /// </summary>
    private Guid SeedWorkItemAssignedTo(string agentId)
    {
        var id = Guid.NewGuid();
        using var db = _factory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id,
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = $"issue-{id:N}",
            IssueProviderConfigId = "prov-1",
            Status = WorkItemStatus.Dispatched,
            AgentSelector = "",
            CreatedAt = DateTimeOffset.UtcNow,
            DispatchedAt = DateTimeOffset.UtcNow,
            AssignedAgentId = agentId,
            TimeoutSeconds = 3600,
            Payload = JsonSerializer.Serialize(new JobDistributionRequest
            {
                IssueIdentifier = new IssueIdentifier($"issue-{id:N}"),
                IssueProviderConfigId = "prov-1",
                RepoProviderConfigId = "repo-1",
                InitiatedBy = "test",
                TaskType = WorkItemTaskType.Implementation,
                AgentSelector = "",
                TimeoutSeconds = 3600
            }, PipelineJsonOptions.Default)
        });
        db.SaveChanges();
        return id;
    }

    // ── Provider config redaction ─────────────────────────────────────────────────

    /// <summary>
    /// The default read is redacted — this is what the Blazor settings pages receive.
    /// </summary>
    [Fact]
    public async Task GetProviderConfigs_RedactsByDefault()
    {
        SeedProviderConfig(ProviderKind.Repository, "redact-default", "tok-live-value");

        var configs = await _client.GetFromJsonAsync<List<ProviderConfig>>(
            $"/api/config/provider-configs?kind={ProviderKind.Repository}", PipelineJsonOptions.Default);

        var config = configs!.Single(c => c.Id == "redact-default");
        config.Secrets!["token"].Should().Be("****", "the UI must never receive live credentials");
        config.Settings!["baseUrl"].Should().Be("****");
    }

    /// <summary>
    /// includeSecrets=true returns live values — what
    /// <c>IPipelineApiConfigClient.GetProviderConfigsWithSecretsAsync</c> requests. The monolith's
    /// config-store adapters use that form because the configs they load are embedded verbatim in
    /// the job payload an agent executes with: RunEnvironmentSetupStep writes Secrets into the run
    /// environment and the provider resolvers read tokens and base URLs from Settings. Serving the
    /// dispatch path redacted ships every job with "****" in place of its credentials.
    /// </summary>
    [Fact]
    public async Task GetProviderConfigs_WithIncludeSecrets_ReturnsLiveValues()
    {
        SeedProviderConfig(ProviderKind.Pipeline, "redact-optin", "tok-live-value");

        var configs = await _client.GetFromJsonAsync<List<ProviderConfig>>(
            $"/api/config/provider-configs?kind={ProviderKind.Pipeline}&includeSecrets=true",
            PipelineJsonOptions.Default);

        var config = configs!.Single(c => c.Id == "redact-optin");
        config.Secrets!["token"].Should().Be("tok-live-value",
            "the dispatch path cannot build a working job payload from masked credentials");
        config.Settings!["baseUrl"].Should().Be("https://live.example");
    }

    /// <summary>
    /// The unredacted form stays behind the operator key, like the rest of /api/config.
    /// </summary>
    [Fact]
    public async Task GetProviderConfigs_WithIncludeSecrets_RejectsAgentDerivedKey()
    {
        var agentId = "secret-peeker-1";
        using var agentClient = CreateAgentClient(agentId);

        var response = await agentClient.GetAsync(
            $"/api/config/provider-configs?kind={ProviderKind.Repository}&includeSecrets=true&agentId={agentId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AgentProviderConfigs_AreGone_KindAgentIs400_AndTheProfileReadFails()
    {
        // Spec 053 req 7.13, 10.3: the API builds the agent config from the profile and its route; a previous-release
        // Scheduler or browser tab fails rather than reads or stores one.
        (await _client.GetAsync($"/api/config/provider-configs?kind={ProviderKind.Agent}&includeSecrets=true"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync("/api/config/agent-profiles")).IsSuccessStatusCode.Should().BeFalse(
            "the read is gone, so a previous-release Scheduler fails instead of routing");

        var save = await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "From an old tab",
        }, PipelineJsonOptions.Default);

        save.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await save.Content.ReadAsStringAsync()).Should().Contain("Agent provider configs no longer exist");
    }

    private void SeedProviderConfig(ProviderKind kind, string id, string secretValue)
    {
        var config = new ProviderConfig
        {
            Id = id,
            Kind = kind,
            DisplayName = id,
            ProviderType = "github",
            Settings = new Dictionary<string, string> { ["baseUrl"] = "https://live.example" },
            Secrets = new Dictionary<string, string> { ["token"] = secretValue }
        };

        using var db = _factory.CreateDbContext();
        db.ProviderConfigs.Add(new ProviderConfigEntity
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            DisplayName = config.DisplayName,
            ProviderType = config.ProviderType,
            Enabled = true,
            Configuration = JsonSerializer.Serialize(config, PipelineJsonOptions.Default)
        });
        db.SaveChanges();
    }

    // ── Config export ─────────────────────────────────────────────────────────────

    /// <summary>
    /// GET /api/config/export must emit provider Settings and Secrets unredacted so that
    /// export → import restores a working configuration.
    ///
    /// POST /api/config/import writes the bundle verbatim, so redacting the export would make
    /// the documented backup/restore path silently replace every credential with a mask string.
    /// Redaction belongs on the read endpoints (<c>GET /api/config/providers*</c>), which are
    /// covered separately; export is operator-tier and is treated as a secret artefact.
    /// </summary>
    [Fact]
    public async Task ConfigExport_EmitsProviderSecretsAndSettingsUnredacted()
    {
        var providerId = Guid.NewGuid();
        var providerConfig = new ProviderConfig
        {
            Id = providerId.ToString(),
            Kind = ProviderKind.Issue,
            DisplayName = "Export Test Provider",
            ProviderType = "github",
            Settings = new Dictionary<string, string>
            {
                ["token"] = "my-secret-value"
            },
            Secrets = new Dictionary<string, string>
            {
                ["apiKey"] = "real-key"
            }
        };

        // Seed ProviderConfigEntity with Configuration = serialized ProviderConfig JSON
        using (var db = _factory.CreateDbContext())
        {
            db.ProviderConfigs.Add(new ProviderConfigEntity
            {
                Id = providerId,
                Kind = ProviderKind.Issue,
                DisplayName = providerConfig.DisplayName,
                ProviderType = providerConfig.ProviderType,
                Enabled = true,
                Configuration = JsonSerializer.Serialize(providerConfig, PipelineJsonOptions.Default)
            });
            db.SaveChanges();
        }

        var response = await _client.GetAsync("/api/config/export");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Verify Content-Type and Content-Disposition filename
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentDisposition.Should().NotBeNull();
        response.Content.Headers.ContentDisposition!.FileName.Should().NotBeNullOrEmpty();

        var json = await response.Content.ReadAsStringAsync();

        // Deserialize the bundle and inspect the ProviderConfig blob
        var bundle = JsonSerializer.Deserialize<ConfigBundle>(json,
            CaseInsensitiveOptions);
        bundle.Should().NotBeNull();
        bundle!.ProviderConfigs.Should().NotBeNullOrEmpty();

        var exported = bundle.ProviderConfigs!.FirstOrDefault(c => c.Id == providerId);
        exported.Should().NotBeNull("the seeded provider config must appear in the export");

        // Parse the embedded Configuration blob
        var parsedConfig = JsonSerializer.Deserialize<ProviderConfig>(exported!.Configuration!,
            PipelineJsonOptions.Default);
        parsedConfig.Should().NotBeNull();

        parsedConfig!.Settings.Should().ContainKey("token");
        parsedConfig.Settings!["token"].Should().Be("my-secret-value",
            "an export that masks Settings values cannot be imported back into a working system");

        parsedConfig.Secrets.Should().ContainKey("apiKey");
        parsedConfig.Secrets!["apiKey"].Should().Be("real-key",
            "an export that masks Secrets values cannot be imported back into a working system");

        parsedConfig.Settings["token"].Should().NotBe("****");
        parsedConfig.Secrets["apiKey"].Should().NotBe("****");
    }

    /// <summary>
    /// The full backup/restore path: export the config, wipe a provider's credentials, import the
    /// exported bundle, and confirm the original values are back. This is the behaviour the
    /// redacted export silently broke — the round-trip completed "successfully" while replacing
    /// every credential with a mask string.
    /// </summary>
    [Fact]
    public async Task ConfigExportThenImport_RestoresProviderCredentials()
    {
        var providerId = Guid.NewGuid();
        var original = new ProviderConfig
        {
            Id = providerId.ToString(),
            Kind = ProviderKind.Repository,
            DisplayName = "Round Trip Provider",
            ProviderType = "github",
            Settings = new Dictionary<string, string> { ["baseUrl"] = "https://ghe.internal" },
            Secrets = new Dictionary<string, string> { ["pat"] = "ghp_roundtrip_value" }
        };

        using (var db = _factory.CreateDbContext())
        {
            db.ProviderConfigs.Add(new ProviderConfigEntity
            {
                Id = providerId,
                Kind = original.Kind,
                DisplayName = original.DisplayName,
                ProviderType = original.ProviderType,
                Enabled = true,
                Configuration = JsonSerializer.Serialize(original, PipelineJsonOptions.Default)
            });
            db.SaveChanges();
        }

        var exportResponse = await _client.GetAsync("/api/config/export");
        exportResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var exportedBytes = await exportResponse.Content.ReadAsByteArrayAsync();

        // Simulate a restore into a cluster whose credentials have been lost.
        using (var db = _factory.CreateDbContext())
        {
            var entity = db.ProviderConfigs.Single(p => p.Id == providerId);
            entity.Configuration = JsonSerializer.Serialize(
                new ProviderConfig
                {
                    Id = original.Id,
                    Kind = original.Kind,
                    DisplayName = original.DisplayName,
                    ProviderType = original.ProviderType,
                    Settings = new Dictionary<string, string> { ["baseUrl"] = "wiped" },
                    Secrets = new Dictionary<string, string> { ["pat"] = "wiped" }
                },
                PipelineJsonOptions.Default);
            db.SaveChanges();
        }

        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(exportedBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(fileContent, "file", "pipeline-config-export.json");

        var importResponse = await _client.PostAsync("/api/config/import", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var db = _factory.CreateDbContext())
        {
            var restored = JsonSerializer.Deserialize<ProviderConfig>(
                db.ProviderConfigs.Single(p => p.Id == providerId).Configuration!,
                PipelineJsonOptions.Default);

            restored.Should().NotBeNull();
            restored!.Settings!["baseUrl"].Should().Be("https://ghe.internal",
                "import must restore the exported Settings values");
            restored.Secrets!["pat"].Should().Be("ghp_roundtrip_value",
                "import must restore the exported Secrets values");
        }
    }

    [Fact]
    public async Task ConfigExport_RequiresOperatorKey_RejectsAgentDerivedKey()
    {
        var agentId = "export-agent-789";
        var hmac = new System.Security.Cryptography.HMACSHA256(
            Encoding.UTF8.GetBytes(ApiWebApplicationFactory.ApiKey));
        var derivedKey = Convert.ToHexString(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(agentId))).ToLowerInvariant();

        using var agentClient = _factory.CreateClient();
        agentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", derivedKey);

        var response = await agentClient.GetAsync($"/api/config/export?agentId={agentId}");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "GET /api/config/export must reject agent-derived keys (OperatorApiKey policy)");
    }

    // ── Config import ─────────────────────────────────────────────────────────────

    /// <summary>
    /// POST /api/config/import is destructive: it clears all existing config rows before
    /// inserting the bundle. Verify the original provider is gone and the imported one exists.
    /// </summary>
    [Fact]
    public async Task ConfigImport_IsDestructive_ClearsExistingAndInsertsBundle()
    {
        // Seed an existing ProviderConfig via the API so it has a valid Configuration blob
        // and is visible through GET /api/config/provider-configs
        var originalId = Guid.NewGuid().ToString();
        var originalConfig = new ProviderConfig
        {
            Id = originalId,
            Kind = ProviderKind.Issue,
            DisplayName = "Original Provider (should be deleted)",
            ProviderType = "github",
            Settings = [],
            Secrets = []
        };
        var seedResponse = await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", originalConfig, PipelineJsonOptions.Default);
        seedResponse.StatusCode.Should().Be(HttpStatusCode.OK, "seeding original provider must succeed");

        // Verify original exists before import
        var beforeResponse = await _client.GetAsync($"/api/config/provider-configs?kind={ProviderKind.Issue}");
        beforeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var beforeConfigs = await beforeResponse.Content.ReadFromJsonAsync<List<ProviderConfig>>(PipelineJsonOptions.Default);
        beforeConfigs.Should().Contain(c => c.Id == originalId,
            "seeded provider must exist before import");

        // Build an import bundle with a different ProviderConfig
        var newProviderId = Guid.NewGuid();
        var newProvider = new ProviderConfig
        {
            Id = newProviderId.ToString(),
            Kind = ProviderKind.Issue,
            DisplayName = "Imported Provider",
            ProviderType = "gitlab",
            Settings = new Dictionary<string, string> { ["url"] = "https://gitlab.example.com" },
            Secrets = []
        };

        var bundle = new ConfigBundle
        {
            ProviderConfigs =
            [
                new ProviderConfigDto
                {
                    Id = newProviderId,
                    Kind = ProviderKind.Issue,
                    DisplayName = newProvider.DisplayName,
                    ProviderType = newProvider.ProviderType,
                    Enabled = true,
                    Configuration = JsonSerializer.Serialize(newProvider, PipelineJsonOptions.Default)
                }
            ]
        };

        var bundleJson = JsonSerializer.Serialize(bundle, CamelCaseEnumOptions);

        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(bundleJson))
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") }
        }, "file", "import.json");

        var importResponse = await _client.PostAsync("/api/config/import", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "POST /api/config/import must succeed with a valid bundle");

        var importResult = await importResponse.Content.ReadFromJsonAsync<ImportExportResult>(
            CaseInsensitiveOptions);
        importResult.Should().NotBeNull();
        importResult!.Success.Should().BeTrue();

        // Original provider must be gone (destructive import)
        var afterResponse = await _client.GetAsync($"/api/config/provider-configs?kind={ProviderKind.Issue}");
        afterResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterConfigs = await afterResponse.Content.ReadFromJsonAsync<List<ProviderConfig>>(PipelineJsonOptions.Default);
        afterConfigs.Should().NotBeNull();

        afterConfigs!.Should().NotContain(c => c.Id == originalId,
            "import is destructive — the original provider config must be removed");
        afterConfigs.Should().Contain(c => c.Id == newProviderId.ToString(),
            "the imported provider config must be present after import");
    }

    [Fact]
    public async Task ConfigImport_RequiresOperatorKey_RejectsAgentDerivedKey()
    {
        var agentId = "import-agent-012";
        var hmac = new System.Security.Cryptography.HMACSHA256(
            Encoding.UTF8.GetBytes(ApiWebApplicationFactory.ApiKey));
        var derivedKey = Convert.ToHexString(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(agentId))).ToLowerInvariant();

        using var agentClient = _factory.CreateClient();
        agentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", derivedKey);

        // Send a minimal valid multipart body — auth rejection happens before body parsing
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("{}")), "file", "import.json");

        var response = await agentClient.PostAsync($"/api/config/import?agentId={agentId}", content);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "POST /api/config/import must reject agent-derived keys (OperatorApiKey policy)");
    }

    [Fact]
    public async Task ConfigImport_EmptyFile_Returns400()
    {
        // POST with empty file body
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([]), "file", "empty.json");

        var response = await _client.PostAsync("/api/config/import", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "POST /api/config/import with an empty file must return 400");
    }

    [Fact]
    public async Task ConfigImport_MalformedJson_Returns400()
    {
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("{ this is not valid json }")),
            "file", "bad.json");

        var response = await _client.PostAsync("/api/config/import", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "POST /api/config/import with malformed JSON must return 400");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"name":"app","version":"1.0.0","dependencies":{"left-pad":"1.3.0"}}""")]
    [InlineData("""{"projects":[{"name":"app"}]}""")]
    [InlineData("""{"providerConfigs":[],"projects":[]}""")]
    [InlineData("""{"projects":[],"jobTemplates":[]}""")]
    [InlineData("""{"providerConfigs":[],"jobTemplates":[]}""")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task ConfigImport_FileThatIsNotAnExport_Returns400_AndKeepsTheConfiguration(string json)
    {
        var providerId = Guid.NewGuid().ToString();
        var provider = new ProviderConfig
        {
            Id = providerId,
            Kind = ProviderKind.Issue,
            DisplayName = "Provider that a refused import must keep",
            ProviderType = "github",
            Settings = [],
            Secrets = []
        };
        using var seedResponse = await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", provider, PipelineJsonOptions.Default);
        seedResponse.StatusCode.Should().Be(HttpStatusCode.OK, "seeding the provider must succeed");

        using var response = await PostImportFileAsync(json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
        result.Message.Should().Be("This file is not a configuration export. Nothing was changed.");

        using var afterResponse = await _client.GetAsync($"/api/config/provider-configs?kind={ProviderKind.Issue}");
        afterResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var configs = await afterResponse.Content.ReadFromJsonAsync<List<ProviderConfig>>(PipelineJsonOptions.Default);
        configs.Should().Contain(c => c.Id == providerId, "a refused import must not delete the configuration");
    }

    [Theory]
    [InlineData("""{"\uD800":1}""")] // lone surrogate
    [InlineData("""{"prénom":"x"}""")] // sent as Windows-1252, so the name is not UTF-8
    public async Task ConfigImport_PropertyNameThatIsNotText_Returns400(string json)
    {
        using var response = await PostImportFileAsync(json, Encoding.Latin1);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result.Should().NotBeNull();
        result!.Success.Should().BeFalse();
        result.Message.Should().StartWith("Invalid JSON: ");
    }

    [Fact]
    public async Task ConfigImport_EmptyBundleOfTheFirstRelease_IsAccepted()
    {
        using var response = await PostImportFileAsync(
            """{"pipelineConfig":null,"providerConfigs":[],"agentProfiles":[],"qualityGateConfigs":[],"reviewerConfigs":[],"projects":[],"jobTemplates":[]}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<HttpResponseMessage> PostImportFileAsync(string json, Encoding? encoding = null)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent((encoding ?? Encoding.UTF8).GetBytes(json)), "file", "import.json");
        return await _client.PostAsync("/api/config/import", content);
    }

    // ── QualityGateConfigs ─────────────────────────────────────────────────────────

    [Fact]
    public async Task QualityGateConfigs_PutGetDelete_RoundTrip()
    {
        var config = new QualityGateConfiguration
        {
            Id = Guid.NewGuid().ToString(),
            DisplayName = "Test Gate",
            CompilationCommand = "dotnet",
            Enabled = true
        };

        var put = await _admin.PutAsJsonAsync("/api/ui/settings/quality-gate-configs", config, PipelineJsonOptions.Default);
        put.StatusCode.Should().Be(HttpStatusCode.OK);

        var get = await _admin.GetAsync("/api/ui/settings/quality-gate-configs");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        var configs = await get.Content.ReadFromJsonAsync<List<QualityGateConfiguration>>(PipelineJsonOptions.Default);
        configs!.Should().Contain(c => c.Id == config.Id);

        var delete = await _admin.DeleteAsync($"/api/ui/settings/quality-gate-configs/{config.Id}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("No command gate", null, null, "at least one gate")]
    [InlineData("Blank command gate", "", "  ", "at least one gate")]
    [InlineData("  ", "dotnet", null, "DisplayName")]
    public async Task QualityGateConfigs_PutInvalidGate_Returns400_AndDoesNotStoreIt(
        string displayName, string? compilationCommand, string? testCommand, string expectedReason)
    {
        var config = new QualityGateConfiguration
        {
            Id = Guid.NewGuid().ToString(),
            DisplayName = displayName,
            CompilationCommand = compilationCommand,
            TestCommand = testCommand
        };

        using var response = await _admin.PutAsJsonAsync("/api/ui/settings/quality-gate-configs", config, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<string>()).Should().Contain(expectedReason);
        await using var db = _factory.CreateDbContext();
        (await db.QualityGateConfigs.AnyAsync(q => q.Id == Guid.Parse(config.Id)))
            .Should().BeFalse("a refused gate must not be stored");
    }

    [Fact]
    public async Task ConfigImport_GatesWithoutCommands_Returns400NamingThem_AndKeepsTheConfiguration()
    {
        var seededId = Guid.NewGuid();
        var seeded = new QualityGateConfiguration { Id = seededId.ToString(), DisplayName = "Stored before import", TestCommand = "dotnet" };
        using var seedResponse = await _admin.PutAsJsonAsync("/api/ui/settings/quality-gate-configs", seeded, PipelineJsonOptions.Default);
        seedResponse.StatusCode.Should().Be(HttpStatusCode.OK, "seeding the gate must succeed");
        var validId = Guid.NewGuid();

        using var response = await PostGateBundleAsync(
            ImportedGate(Guid.NewGuid(), "No command gate"),
            ImportedGate(validId, "Valid gate", compilationCommand: "dotnet"),
            ImportedGate(Guid.NewGuid(), "Blank command gate", compilationCommand: "  "));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result!.Success.Should().BeFalse();
        const string reason = "A quality gate configuration must define at least one gate (CompilationCommand or TestCommand).";
        result.Message.Should().Be(
            $"Invalid quality gates: Quality gate 'No command gate': {reason} Quality gate 'Blank command gate': {reason}");
        await using var db = _factory.CreateDbContext();
        (await db.QualityGateConfigs.AnyAsync(q => q.Id == seededId)).Should().BeTrue("a refused import must not delete the configuration");
        (await db.QualityGateConfigs.AnyAsync(q => q.Id == validId)).Should().BeFalse("a refused import must not store any of its gates");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{invalid}")]
    public async Task ConfigImport_GateThatCannotBeRead_Returns400NamingIt(string? configuration)
    {
        using var response = await PostGateBundleAsync(
            new NamedConfigDto { Id = Guid.NewGuid(), Name = "Unreadable gate", Configuration = configuration });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result!.Success.Should().BeFalse();
        result.Message.Should().StartWith("Invalid quality gates: Quality gate 'Unreadable gate' cannot be read: ");
    }

    [Fact]
    public async Task ConfigImport_GateWithBlankName_Returns400NamingItById()
    {
        var gateId = Guid.NewGuid();

        using var response = await PostGateBundleAsync(ImportedGate(gateId, "  ", compilationCommand: "dotnet"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result!.Message.Should().Be($"Invalid quality gates: Quality gate '{gateId}': DisplayName must not be empty or whitespace.");
    }

    [Fact]
    public async Task ConfigImport_NullGateEntry_Returns400()
    {
        using var response = await PostGateBundleAsync([null!]);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result!.Success.Should().BeFalse();
        result.Message.Should().Be("Invalid quality gates: A quality gate entry cannot be read: it is null.");
    }

    /// <summary>A bundle row as an export writes it: the row name is the gate's display name.</summary>
    private static NamedConfigDto ImportedGate(Guid id, string displayName, string? compilationCommand = null) => new()
    {
        Id = id,
        Name = displayName,
        Configuration = JsonSerializer.Serialize(
            new QualityGateConfiguration { Id = id.ToString(), DisplayName = displayName, CompilationCommand = compilationCommand },
            PipelineJsonOptions.Default)
    };

    private Task<HttpResponseMessage> PostGateBundleAsync(params NamedConfigDto[] gates) =>
        PostImportFileAsync(JsonSerializer.Serialize(
            new ConfigBundle { ProviderConfigs = [], Projects = [], JobTemplates = [], QualityGateConfigs = [.. gates] },
            CamelCaseEnumOptions));

    // ── ReviewerConfigs ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ReviewerConfigs_PutGetDelete_RoundTrip()
    {
        var config = new ReviewerConfiguration
        {
            Id = Guid.NewGuid().ToString(),
            DisplayName = "Test Reviewer",
            Agents = [new ReviewAgent { Name = "Reviewer", Prompt = "Review this." }],
            Enabled = true
        };

        var put = await _admin.PutAsJsonAsync("/api/ui/settings/reviewer-configs", config, PipelineJsonOptions.Default);
        put.StatusCode.Should().Be(HttpStatusCode.OK);

        var get = await _admin.GetAsync("/api/ui/settings/reviewer-configs");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        var configs = await get.Content.ReadFromJsonAsync<List<ReviewerConfiguration>>(PipelineJsonOptions.Default);
        configs!.Should().Contain(c => c.Id == config.Id);

        var delete = await _admin.DeleteAsync($"/api/ui/settings/reviewer-configs/{config.Id}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReviewerConfigs_ResetToDefaults_Returns200()
    {
        var response = await _admin.PostAsync("/api/ui/settings/reviewer-configs/reset-to-defaults", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReviewerConfigs_PutEmptyPrompt_Returns400_AndDoesNotStoreIt()
    {
        var config = new ReviewerConfiguration
        {
            Id = Guid.NewGuid().ToString(),
            DisplayName = "Reviewer without instructions",
            Agents = [new ReviewAgent { Name = "Correctness", Prompt = "" }]
        };

        using var response = await _admin.PutAsJsonAsync("/api/ui/settings/reviewer-configs", config, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<string>()).Should().Be("Agent #1 (Correctness): Prompt is required.");
        await using var db = _factory.CreateDbContext();
        (await db.ReviewerConfigs.AnyAsync(r => r.Id == Guid.Parse(config.Id)))
            .Should().BeFalse("a refused reviewer must not be stored");
    }

    [Fact]
    public async Task ConfigImport_InvalidReviewers_Returns400NamingThem_AndKeepsTheConfiguration()
    {
        var seededId = Guid.NewGuid();
        var seeded = new ReviewerConfiguration
        {
            Id = seededId.ToString(),
            DisplayName = "Stored before import",
            Agents = [new ReviewAgent { Name = "Correctness", Prompt = "Review this." }]
        };
        using var seedResponse = await _admin.PutAsJsonAsync("/api/ui/settings/reviewer-configs", seeded, PipelineJsonOptions.Default);
        seedResponse.StatusCode.Should().Be(HttpStatusCode.OK, "seeding the reviewer must succeed");
        var validId = Guid.NewGuid();

        using var response = await PostReviewerBundleAsync(
            ImportedReviewer(Guid.NewGuid(), "No prompt", new ReviewAgent { Name = "Correctness", Prompt = "  " }),
            ImportedReviewer(validId, "Valid reviewer", new ReviewAgent { Name = "Correctness", Prompt = "Review this." }),
            ImportedReviewer(Guid.NewGuid(), "No agents"));

        (await RefusedImportMessageAsync(response)).Should().Be(
            "Invalid reviewers: Reviewer 'No prompt': Agent #1 (Correctness): Prompt is required. " +
            "Reviewer 'No agents': At least one agent is required.");
        await using var db = _factory.CreateDbContext();
        (await db.ReviewerConfigs.AnyAsync(r => r.Id == seededId)).Should().BeTrue("a refused import must not delete the configuration");
        (await db.ReviewerConfigs.AnyAsync(r => r.Id == validId)).Should().BeFalse("a refused import must not store any of its reviewers");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    public async Task ConfigImport_ReviewerWithoutConfiguration_Returns400NamingIt(string? configuration)
    {
        using var response = await PostReviewerBundleAsync(
            new NamedConfigDto { Id = Guid.NewGuid(), Name = "Empty reviewer", Configuration = configuration });

        (await RefusedImportMessageAsync(response)).Should().Be(
            "Invalid reviewers: Reviewer 'Empty reviewer' cannot be read: it has no configuration.");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{invalid}")]
    public async Task ConfigImport_ReviewerThatCannotBeRead_Returns400NamingIt(string configuration)
    {
        using var response = await PostReviewerBundleAsync(
            new NamedConfigDto { Id = Guid.NewGuid(), Name = "Unreadable reviewer", Configuration = configuration });

        (await RefusedImportMessageAsync(response)).Should()
            .StartWith("Invalid reviewers: Reviewer 'Unreadable reviewer' cannot be read: ")
            .And.NotContain("it has no configuration");
    }

    [Fact]
    public async Task ConfigImport_ReviewerWithBlankName_Returns400NamingItById()
    {
        var reviewerId = Guid.NewGuid();

        using var response = await PostReviewerBundleAsync(
            ImportedReviewer(reviewerId, "  ", new ReviewAgent { Name = "Correctness", Prompt = "Review this." }));

        (await RefusedImportMessageAsync(response)).Should().Be(
            $"Invalid reviewers: Reviewer '{reviewerId}': Display Name is required.");
    }

    [Fact]
    public async Task ConfigImport_NullReviewerEntry_Returns400()
    {
        using var response = await PostReviewerBundleAsync([null!]);

        (await RefusedImportMessageAsync(response)).Should().Be(
            "Invalid reviewers: A reviewer entry cannot be read: it is null.");
    }

    [Fact]
    public async Task ConfigImport_ReviewerWithPascalCaseKeys_IsCheckedAsTheStoreReadsIt()
    {
        var id = Guid.NewGuid();
        var reviewer = new NamedConfigDto
        {
            Id = id,
            Name = "Edited export",
            // Serialized without the camelCase policy, so every key starts with a capital letter.
            Configuration = JsonSerializer.Serialize(new
            {
                Id = id.ToString(),
                DisplayName = "Edited export",
                Agents = new[] { new { Name = "Correctness", Prompt = "Review this." } }
            })
        };

        using var response = await PostReviewerBundleAsync(reviewer);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = _factory.CreateDbContext();
        (await db.ReviewerConfigs.AnyAsync(r => r.Id == id)).Should().BeTrue("the store can load this reviewer");
    }

    /// <summary>A bundle row as an export writes it: the row name is the reviewer's display name.</summary>
    private static NamedConfigDto ImportedReviewer(Guid id, string displayName, params ReviewAgent[] agents) => new()
    {
        Id = id,
        Name = displayName,
        Configuration = JsonSerializer.Serialize(
            new ReviewerConfiguration { Id = id.ToString(), DisplayName = displayName, Agents = agents },
            PipelineJsonOptions.Default)
    };

    private Task<HttpResponseMessage> PostReviewerBundleAsync(params NamedConfigDto[] reviewers) =>
        PostImportFileAsync(JsonSerializer.Serialize(
            new ConfigBundle { ProviderConfigs = [], Projects = [], JobTemplates = [], ReviewerConfigs = [.. reviewers] },
            CamelCaseEnumOptions));

    // ── Projects ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Projects_PutGetByIdDelete_RoundTrip()
    {
        var project = new PipelineProject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Test Project",
            Description = "Integration test project",
            Enabled = true
        };

        var put = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);
        put.StatusCode.Should().Be(HttpStatusCode.OK);

        var getAll = await _admin.GetAsync("/api/ui/settings/projects");
        getAll.StatusCode.Should().Be(HttpStatusCode.OK);
        var projects = await getAll.Content.ReadFromJsonAsync<List<PipelineProject>>(PipelineJsonOptions.Default);
        projects!.Should().Contain(p => p.Id == project.Id);

        var getById = await _admin.GetAsync($"/api/ui/settings/projects/{project.Id}");
        getById.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getById.Content.ReadFromJsonAsync<PipelineProject>(PipelineJsonOptions.Default);
        fetched!.Name.Should().Be(project.Name);

        var delete = await _admin.DeleteAsync($"/api/ui/settings/projects/{project.Id}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetProjectById_Returns404_WhenNotFound()
    {
        var response = await _admin.GetAsync($"/api/ui/settings/projects/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Templates: membership and binding rules ───────────────────────────────────

    [Fact]
    public async Task SaveTemplate_RepositoryOfAnotherEnabledTemplate_Returns400WithTheReason()
    {
        var projectId = await CreateProjectAsync("Binding rules");
        var repo = $"repo-{Guid.NewGuid():N}";
        (await PutTemplateAsync(projectId, NewTemplate("First", repo))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PutTemplateAsync(projectId, NewTemplate("Second", repo));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("repository").And.Contain("First");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task SaveProject_WithoutAName_Returns400_AndStoresNothing(string name)
    {
        var id = Guid.NewGuid().ToString();

        var response = await _admin.PutAsJsonAsync(
            "/api/ui/settings/projects", new PipelineProject { Id = id, Name = name }, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Name is required.");
        (await _admin.GetStringAsync("/api/ui/settings/projects")).Should().NotContain(id);
    }

    [Fact]
    public async Task SaveTemplate_RepositoryThroughAnotherConnection_Returns400WithTheReason()
    {
        var projectId = await CreateProjectAsync("Binding rules, two connections");
        var repository = $"api-{Guid.NewGuid():N}";
        var first = await PutRepositoryConnectionAsync(repository);
        var second = await PutRepositoryConnectionAsync(repository);
        (await PutTemplateAsync(projectId, NewTemplate("First", first))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PutTemplateAsync(projectId, NewTemplate("Second", second));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("repository").And.Contain("First");
    }

    private async Task<string> PutRepositoryConnectionAsync(string repository)
    {
        var connection = new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),
            DisplayName = repository,
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitHub,
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = repository }
        };
        (await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", connection, PipelineJsonOptions.Default))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return connection.Id;
    }

    [Fact]
    public async Task SaveTemplate_DisabledDuplicate_IsAccepted()
    {
        var projectId = await CreateProjectAsync("Disabled duplicate");
        var repo = $"repo-{Guid.NewGuid():N}";
        (await PutTemplateAsync(projectId, NewTemplate("First", repo))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PutTemplateAsync(projectId, NewTemplate("Second", repo) with { Enabled = false });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SaveTemplate_UnknownProject_Returns404()
    {
        var template = NewTemplate("Lost", $"repo-{Guid.NewGuid():N}");
        var response = await PutTemplateAsync(Guid.NewGuid().ToString(), template);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Verify the specific template was not written to the database (acceptance criterion: "writes nothing")
        await using var db = _factory.CreateDbContext();
        var templateInDb = await db.PipelineJobTemplates.FindAsync(Guid.Parse(template.Id));
        templateInDb.Should().BeNull("no template row should be written when the project does not exist");
    }

    [Fact]
    public async Task MoveTemplate_UpdatesTheMembershipOfBothProjects()
    {
        var source = await CreateProjectAsync("Move source");
        var target = await CreateProjectAsync("Move target");
        var template = NewTemplate("Mover", $"repo-{Guid.NewGuid():N}");
        (await PutTemplateAsync(source, template)).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PostMoveAsync(source, target, template.Id);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetProjectAsync(source)).TemplateIds.Should().NotContain(template.Id);
        (await GetProjectAsync(target)).TemplateIds.Should().Equal(template.Id);
    }

    [Fact]
    public async Task MoveTemplate_NameTakenInTheTargetProject_Returns400()
    {
        var source = await CreateProjectAsync("Name source");
        var target = await CreateProjectAsync("Name target");
        var moving = NewTemplate("Shared name", $"repo-{Guid.NewGuid():N}");
        (await PutTemplateAsync(source, moving)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutTemplateAsync(target, NewTemplate("shared name", $"repo-{Guid.NewGuid():N}"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await PostMoveAsync(source, target, moving.Id);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetProjectAsync(source)).TemplateIds.Should().Equal(moving.Id);
    }

    [Fact]
    public async Task SaveProject_TemplateIdsInTheBody_DoNotChangeMembership()
    {
        var home = await CreateProjectAsync("Home");
        var other = await CreateProjectAsync("Other");
        var template = NewTemplate("Resident", $"repo-{Guid.NewGuid():N}");
        (await PutTemplateAsync(home, template)).StatusCode.Should().Be(HttpStatusCode.OK);

        var claim = new PipelineProject { Id = other, Name = "Other", TemplateIds = [template.Id] };
        (await _admin.PutAsJsonAsync("/api/ui/settings/projects", claim, PipelineJsonOptions.Default))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await GetProjectAsync(home)).TemplateIds.Should().Equal(template.Id);
        (await GetProjectAsync(other)).TemplateIds.Should().BeEmpty();
    }

    private async Task<string> CreateProjectAsync(string name)
    {
        var project = new PipelineProject { Id = Guid.NewGuid().ToString(), Name = name, Enabled = true };
        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return project.Id;
    }

    private async Task<PipelineProject> GetProjectAsync(string id)
    {
        var project = await _admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{id}", PipelineJsonOptions.Default);
        return project!;
    }

    private static PipelineJobTemplate NewTemplate(string name, string repoProviderId) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = name,
        IssueProviderId = StoredConnections.IdOf($"issues-{Guid.NewGuid():N}"),
        RepoProviderId = StoredConnections.IdOf(repoProviderId)
    };

    private async Task<HttpResponseMessage> PutTemplateAsync(string projectId, PipelineJobTemplate template)
    {
        await StoredConnections.StoreForAsync(_factory.Services, template);
        return await _admin.PutAsJsonAsync($"/api/ui/settings/projects/{projectId}/templates", template, PipelineJsonOptions.Default);
    }

    private Task<HttpResponseMessage> PostMoveAsync(string sourceProjectId, string targetProjectId, string templateId) =>
        _admin.PostAsJsonAsync(
            "/api/ui/settings/templates/move",
            new { SourceProjectId = sourceProjectId, TargetProjectId = targetProjectId, TemplateId = templateId },
            PipelineJsonOptions.Default);

    // ── AgentProfiles DELETE ──────────────────────────────────────────────────────

    [Fact]
    public async Task AgentProfiles_Delete_Returns200()
    {
        var profileId = Guid.NewGuid().ToString();
        var profile = AgentRoutingTestData.Profile(profileId, displayName: $"Profile To Delete {profileId[..8]}");
        (await _admin.PutAsJsonAsync("/api/ui/settings/agent-profiles", profile, PipelineJsonOptions.Default))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var delete = await _admin.DeleteAsync($"/api/ui/settings/agent-profiles/{profileId}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── AgentTimeout minimum validation ──────────────────────────────────────────

    /// <summary>
    /// Unit test: calls <see cref="CodingAgent.Api.Ui.UiSettingsEndpoints.SavePipelineConfig"/> directly (no HTTP host)
    /// with an <c>AgentTimeout</c> below the 60s minimum.
    /// Verifies the method returns 400 and never calls the store.
    /// This is the unit test required by the acceptance criterion.
    /// </summary>
    [Fact]
    public async Task SavePipelineConfig_AgentTimeoutBelowMinimum_DirectCall_Returns400()
    {
        var config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromSeconds(30)
        };
        var mockStore = new Moq.Mock<CodingAgent.Pipeline.Interfaces.IPipelineConfigStore>();

        var result = await CodingAgent.Api.Ui.UiSettingsEndpoints.SavePipelineConfig(config, mockStore.Object, CancellationToken.None);

        // Result must be a 400 IResult
        result.Should().BeAssignableTo<Microsoft.AspNetCore.Http.IResult>("a sub-60s AgentTimeout must be rejected");
        var badRequest = result as Microsoft.AspNetCore.Http.HttpResults.BadRequest<string>;
        badRequest.Should().NotBeNull("result must be a typed BadRequest<string>");
        // AgentTimeoutMinimum_IsTheReconciliationCanaryMinimum ties this minimum to PipelineConstants.TimeoutCanaryMinAgeSeconds.
        badRequest!.Value.Should().Contain("AgentTimeout must be between 00:01:00", "the error message names the setting and its minimum");

        // Store must never have been called
        mockStore.Verify(s => s.UpdatePipelineConfigAsync(
            Moq.It.IsAny<Func<PipelineConfiguration, PipelineConfiguration>>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never,
            "the store must not be called when AgentTimeout is below the minimum");
    }

    /// <summary>
    /// HTTP integration test: PUT /api/ui/settings/pipeline (as the admin) with AgentTimeout = 30s must return 400
    /// with a descriptive error body that references the 60s minimum.
    /// </summary>
    [Fact]
    public async Task SavePipelineConfig_AgentTimeoutBelowMinimum_Http_Returns400()
    {
        var config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromSeconds(30)
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/pipeline", config, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "AgentTimeout below 60s must be rejected at the API layer");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("AgentTimeout must be between 00:01:00",
            "the error body must name the setting and its minimum so the operator knows what to fix");
    }

    /// <summary>
    /// HTTP integration test: PUT /api/ui/settings/pipeline (as the admin) with AgentTimeout = exactly 60s must
    /// return 200. The boundary value must be accepted (strict less-than comparison).
    /// </summary>
    [Fact]
    public async Task SavePipelineConfig_AgentTimeoutExactlyAtMinimum_Http_Returns200()
    {
        var config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromSeconds(60)
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/pipeline", config, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "AgentTimeout of exactly 60s is the minimum acceptable value and must not be rejected");
        // TODO: [WARNING] This test only asserts the HTTP status code. A bug where the endpoint returns 200
        // but silently drops the write would pass undetected. Add a read-back assertion via the corresponding
        // GET /api/ui/settings/pipeline endpoint to confirm the AgentTimeout was actually persisted.
    }

    /// <summary>
    /// HTTP integration test: PUT /api/config/projects with a project whose AgentTimeout override
    /// is below 60s must return 400. A project-level sub-60s override causes the same silent
    /// bypass as a global sub-60s timeout.
    /// </summary>
    [Fact]
    public async Task SaveProject_AgentTimeoutBelowMinimum_Returns400()
    {
        var project = new PipelineProject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Timeout Test Project",
            AgentTimeout = TimeSpan.FromSeconds(30)
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a project-level AgentTimeout below 60s must be rejected to prevent the same silent bypass");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("AgentTimeout must be between 00:01:00",
            "the error body must name the override and its minimum");
    }

    /// <summary>
    /// HTTP integration test: PUT /api/config/projects with AgentTimeout = exactly 60s must
    /// return 200. The boundary value must be accepted (strict less-than comparison).
    /// </summary>
    [Fact]
    public async Task SaveProject_AgentTimeoutExactlyAtMinimum_Returns200()
    {
        var project = new PipelineProject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Boundary Project",
            AgentTimeout = TimeSpan.FromSeconds(60)
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "AgentTimeout of exactly 60s is the minimum acceptable value and must not be rejected for projects");
    }

    /// <summary>
    /// HTTP integration test: PUT /api/config/projects with no AgentTimeout override (null)
    /// must return 200. A null override means "inherit the global timeout" and must not be validated.
    /// </summary>
    [Fact]
    public async Task SaveProject_NullAgentTimeout_Returns200()
    {
        var project = new PipelineProject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "No Timeout Override Project",
            AgentTimeout = null
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a project with no AgentTimeout override must be accepted — null means inherit the global timeout");
    }

    // ── Settings ranges (#3144) ───────────────────────────────────────────────────

    [Fact]
    public void AgentTimeoutMinimum_IsTheReconciliationCanaryMinimum()
    {
        var minimum = TimeSpan.Parse((string)PipelineSettingsValidator.RangeOf(nameof(PipelineConfiguration.AgentTimeout))!.Minimum,
            System.Globalization.CultureInfo.InvariantCulture);

        minimum.Should().Be(TimeSpan.FromSeconds(PipelineConstants.TimeoutCanaryMinAgeSeconds),
            "a timeout below the canary minimum could never be enforced, so the setting must not allow it");
    }

    [Fact]
    public async Task SavePipelineConfig_OutOfRangeSetting_Returns400NamingIt()
    {
        var config = new PipelineConfiguration { MaxRetries = 11 };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/pipeline", config, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("MaxRetries must be between 0 and 10 (was 11).");
    }

    [Fact]
    public async Task SaveProject_OutOfRangeOverride_Returns400NamingIt()
    {
        var project = new PipelineProject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Out Of Range Project",
            MaxRetries = 4,
            MaxDecompositionSubIssues = 25,
            CodeReview = new CodeReviewOverrides
            {
                InlineComments = new CodingAgent.Pipeline.CodeReview.Models.InlineCommentOverrides { MaxInlineComments = 500 },
            },
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("MaxDecompositionSubIssues must be between 1 and 20 (was 25).");
        body.Should().Contain("CodeReview.InlineComments.MaxInlineComments must be between 1 and 50 (was 500).");
        body.Should().NotContain("MaxRetries", "valid overrides are not reported");
    }

    [Fact]
    public async Task SaveProject_InRangeOverrides_Returns200()
    {
        var project = new PipelineProject
        {
            Id = Guid.NewGuid().ToString(),
            Name = "In Range Project",
            MaxDecompositionSubIssues = 20,
            CodeReview = new CodeReviewOverrides { MaxIterations = 0 },
        };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Import_WithOutOfRangeProjectOverride_Returns400()
    {
        var projectSettings = JsonSerializer.Serialize(
            new PipelineProject { Id = Guid.NewGuid().ToString(), Name = "Imported", MaxDecompositionSubIssues = 25 },
            PipelineJsonOptions.Default);
        var bundle = new
        {
            pipelineConfig = JsonSerializer.Serialize(new PipelineConfiguration(), PipelineJsonOptions.Default),
            providerConfigs = Array.Empty<object>(),
            projects = new[] { new { id = Guid.NewGuid(), name = "Imported", enabled = true, settings = projectSettings } },
            jobTemplates = Array.Empty<object>(),
        };
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "config.json");

        var response = await _client.PostAsync("/api/config/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("message").GetString().Should().Contain("Project 'Imported': MaxDecompositionSubIssues must be between 1 and 20 (was 25).");
    }

    [Fact]
    public async Task Import_WithInRangeProjectOverrides_StoresThem()
    {
        var projectId = Guid.NewGuid();
        var settingsJson = JsonSerializer.Serialize(
            new PipelineProject { Id = projectId.ToString(), Name = "Imported", MaxRetries = 5, MaxDecompositionSubIssues = 12 },
            PipelineJsonOptions.Default);
        var bundle = new ConfigBundle
        {
            Projects = [new ProjectDto { Id = projectId, Name = "Imported", Enabled = true, Settings = settingsJson }],
        };
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle, CamelCaseEnumOptions)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "config.json");

        var response = await _client.PostAsync("/api/config/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var project = await _admin.GetFromJsonAsync<PipelineProject>($"/api/ui/settings/projects/{projectId}", PipelineJsonOptions.Default);
        project.Should().NotBeNull();
        project!.MaxRetries.Should().Be(5);
        project.MaxDecompositionSubIssues.Should().Be(12);
    }

    [Fact]
    public async Task ConfigImport_Projects_UpdatesStored_AddsNew_DeletesMissing()
    {
        var keptId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        var addedId = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.AddRange(
                new ProjectEntity { Id = keptId, Name = "Shop", Enabled = true, Description = "Old text", Settings = "{}" },
                new ProjectEntity { Id = missingId, Name = "Warehouse", Enabled = true });
            await db.SaveChangesAsync();
        }
        var settings = JsonSerializer.Serialize(
            new PipelineProject { Id = keptId.ToString(), Name = "Warehouse", MaxRetries = 5 },
            PipelineJsonOptions.Default);
        var bundle = new ConfigBundle
        {
            Projects =
            [
                new ProjectDto { Id = keptId, Name = "Warehouse", Enabled = false, Settings = settings },
                new ProjectDto { Id = addedId, Name = "Billing", Enabled = true, Description = "New project" },
            ],
        };
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle, CamelCaseEnumOptions)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "config.json");

        using var response = await _client.PostAsync("/api/config/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var read = _factory.CreateDbContext();
        var projects = await read.Projects.AsNoTracking().ToDictionaryAsync(p => p.Id);
        projects.Keys.Should().BeEquivalentTo(new[] { keptId, addedId });
        projects[keptId].Name.Should().Be("Warehouse");
        projects[keptId].Enabled.Should().BeFalse();
        projects[keptId].Description.Should().BeNull("the bundle has no description");
        projects[keptId].Settings.Should().Be(settings);
        projects[addedId].Name.Should().Be("Billing");
        projects[addedId].Enabled.Should().BeTrue();
        projects[addedId].Description.Should().Be("New project");
    }

    [Fact]
    public async Task ConfigImport_BundleWithoutProjects_DeletesStoredProjects()
    {
        var storedId = Guid.NewGuid();
        await using (var db = _factory.CreateDbContext())
        {
            db.Projects.Add(new ProjectEntity { Id = storedId, Name = "Shop", Enabled = true });
            await db.SaveChangesAsync();
        }
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ConfigBundle(), CamelCaseEnumOptions)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "config.json");

        using var response = await _client.PostAsync("/api/config/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var read = _factory.CreateDbContext();
        (await read.Projects.AsNoTracking().ToListAsync()).Should().BeEmpty("the bundle has no projects");
    }

    /// <summary>
    /// Characterization test — regression harness for the ImportConfigAsync decomposition.
    /// Posts a bundle containing all seven config types and reads each back to confirm every
    /// entity-mapping block is intact after the refactor.
    /// FK note: JobTemplates.ProjectId must reference a Projects entry in the same bundle.
    /// </summary>
    // TODO [WARNING]: This test starts from a clean database and imports once, so the ClearExistingConfig
    // step is not exercised against pre-existing rows. If ClearExistingConfig silently stopped deleting
    // one or more entity types, a second import would accumulate rows and this test would still pass.
    // Add a second import of a different bundle (different IDs) and assert the first import's IDs are
    // absent to lock in the clear behaviour. See Issue #3267 review findings (TestQualityReviewer [WARNING]).
    //
    // TODO [WARNING]: The ValidateAndDeserializeBundle error paths are not covered by any test. The helper
    // handles four distinct early-return branches: (a) null/empty file, (b) JsonException, (c) null
    // deserialized result, (d) ValidateImportedSettings failures. Add tests for at least: posting no file,
    // posting malformed JSON, and posting a bundle that fails settings validation.
    // See Issue #3267 review findings (TestQualityReviewer [WARNING]).
    [Fact]
    public async Task ConfigImport_AllSevenTypes_RoundTrip()
    {
        var projectId = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        var agentProfileId = Guid.NewGuid();
        var qgcId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var templateId = Guid.NewGuid();

        var provider = new ProviderConfig
        {
            Id = providerId.ToString(),
            Kind = ProviderKind.Agent,
            DisplayName = "AllTypes Provider",
            ProviderType = "github",
            Settings = new Dictionary<string, string> { ["url"] = "https://example.com" },
            Secrets = []
        };
        var agentProfile = new AgentProfile
        {
            Id = agentProfileId.ToString(),
            DisplayName = "AllTypes Profile",
        };
        var qgc = new QualityGateConfiguration
        {
            Id = qgcId.ToString(),
            DisplayName = "AllTypes Gate",
            TestCommand = "dotnet",
            Enabled = true
        };
        var reviewer = new ReviewerConfiguration
        {
            Id = reviewerId.ToString(),
            DisplayName = "AllTypes Reviewer",
            Agents = [new ReviewAgent { Name = "Rev", Prompt = "Review this." }],
            Enabled = true
        };
        var template = new PipelineJobTemplate
        {
            Id = templateId.ToString(),
            Name = "AllTypes Template",
            IssueProviderId = providerId.ToString(),
            RepoProviderId = providerId.ToString()
        };

        var bundle = new ConfigBundle
        {
            PipelineConfig = JsonSerializer.Serialize(new PipelineConfiguration(), PipelineJsonOptions.Default),
            ProviderConfigs =
            [
                new ProviderConfigDto
                {
                    Id = providerId,
                    Kind = ProviderKind.Agent,
                    DisplayName = provider.DisplayName,
                    ProviderType = provider.ProviderType,
                    Enabled = true,
                    Configuration = JsonSerializer.Serialize(provider, PipelineJsonOptions.Default)
                }
            ],
            AgentProfiles =
            [
                new NamedConfigDto
                {
                    Id = agentProfileId,
                    Name = agentProfile.DisplayName,
                    // A profile as a bundle from before spec 053 has it, naming its agent provider config.
                    Configuration = AgentRoutingLegacyFixture.LegacyProfileJson(
                        agentProfileId.ToString(), agentProfile.DisplayName, [], providerId.ToString())
                }
            ],
            QualityGateConfigs =
            [
                new NamedConfigDto
                {
                    Id = qgcId,
                    Name = qgc.DisplayName,
                    Configuration = JsonSerializer.Serialize(qgc, PipelineJsonOptions.Default)
                }
            ],
            ReviewerConfigs =
            [
                new NamedConfigDto
                {
                    Id = reviewerId,
                    Name = reviewer.DisplayName,
                    Configuration = JsonSerializer.Serialize(reviewer, PipelineJsonOptions.Default)
                }
            ],
            Projects =
            [
                new ProjectDto
                {
                    Id = projectId,
                    Name = "AllTypes Project",
                    Enabled = true
                }
            ],
            // ProjectId must reference the Projects entry above to satisfy the FK constraint.
            JobTemplates =
            [
                new JobTemplateDto
                {
                    Id = templateId,
                    ProjectId = projectId,
                    Name = template.Name,
                    Configuration = JsonSerializer.Serialize(template, PipelineJsonOptions.Default)
                }
            ]
        };

        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle, CamelCaseEnumOptions)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "all-types.json");

        var importResponse = await _client.PostAsync("/api/config/import", content);
        importResponse.StatusCode.Should().Be(HttpStatusCode.OK, "all-seven-types import must succeed");
        var result = await importResponse.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result!.Success.Should().BeTrue();

        // ── Assert each type round-tripped ────────────────────────────────────────
        // TODO [WARNING]: Assertions below only check that the imported ID is present in the GET response.
        // If ApplyBundle maps a non-ID field (DisplayName, Kind, ProviderType, Enabled, etc.) incorrectly,
        // the test still passes because the entity row exists. A stronger regression harness should verify
        // at least one non-ID field per entity type to catch field-mapping bugs in ApplyBundle.
        // See Issue #3267 review findings (TestQualityReviewer [WARNING]).

        // ProviderConfigs and AgentProfiles: the bundle predates agent routing, so the import converts it in its
        // transaction (spec 053 req 7.12): the agent provider config goes into its profile, and a routing table is stored.
        await using (var db = _factory.CreateDbContext())
        {
            (await db.ProviderConfigs.AnyAsync(p => p.Id == providerId)).Should().BeFalse("the move deletes agent provider configs");
            (await db.KeyValueStore.AnyAsync(kv => kv.Key == CodingAgent.Pipeline.Models.AgentRouting.StorageKey)).Should().BeTrue();
        }
        var profiles = await _factory.Services.GetRequiredService<CodingAgent.Pipeline.Interfaces.IAgentProfileStore>()
            .LoadAgentProfilesAsync(CancellationToken.None);
        profiles.Should().ContainSingle(p => p.Id == agentProfileId.ToString(), "the imported profile is kept")
            .Which.Settings.Should().NotBeNull("the move writes the profile in the spec 053 shape");

        // QualityGateConfigs
        var gates = await _client.GetFromJsonAsync<List<QualityGateConfiguration>>(
            "/api/config/quality-gate-configs", PipelineJsonOptions.Default);
        gates.Should().Contain(g => g.Id == qgcId.ToString(),
            "imported QualityGateConfig must appear in GET /api/config/quality-gate-configs");

        // ReviewerConfigs
        var reviewers = await _client.GetFromJsonAsync<List<ReviewerConfiguration>>(
            "/api/config/reviewer-configs", PipelineJsonOptions.Default);
        reviewers.Should().Contain(r => r.Id == reviewerId.ToString(),
            "imported ReviewerConfig must appear in GET /api/config/reviewer-configs");

        // Projects
        var projects = await _client.GetFromJsonAsync<List<PipelineProject>>(
            "/api/config/projects", PipelineJsonOptions.Default);
        projects.Should().Contain(p => p.Id == projectId.ToString(),
            "imported Project must appear in GET /api/config/projects");

        // JobTemplates (via the all-templates endpoint the Scheduler reads)
        var templates = await _client.GetFromJsonAsync<List<PipelineJobTemplate>>(
            "/api/config/templates", PipelineJsonOptions.Default);
        templates.Should().Contain(t => t.Id == templateId.ToString(),
            "imported JobTemplate must appear in GET /api/config/templates");
    }

    // ── IDs that are not GUIDs ────────────────────────────────────────────────────

    [Fact]
    public async Task SaveProviderConfig_IdThatIsNotAGuid_Returns400()
    {
        var config = new ProviderConfig { Id = "repo-web", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Web repo" };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/provider-configs", config, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a bad ID is the caller's mistake, not a server failure");
        (await response.Content.ReadAsStringAsync()).Should().Contain("Invalid provider config ID: repo-web");
    }

    [Fact]
    public async Task SaveProject_IdThatIsNotAGuid_Returns400()
    {
        var project = new PipelineProject { Id = "proj-platform", Name = "Platform" };

        var response = await _admin.PutAsJsonAsync("/api/ui/settings/projects", project, PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a bad ID is the caller's mistake, not a server failure");
        (await response.Content.ReadAsStringAsync()).Should().Contain("Invalid project ID: proj-platform");
    }

    // ── JsonException catch blocks in bundle validation (#4409) ───────────────────

    /// <summary>
    /// Covers the JsonException catch at ValidateImportedSettings (PipelineConfig branch).
    /// POSTing a bundle where pipelineConfig is not parseable as PipelineConfiguration must
    /// return 400 with an error message that mentions "pipeline settings", not a 500.
    /// </summary>
    [Fact]
    public async Task ImportBundle_WithMalformedPipelineConfig_Returns400MentioningPipelineSettings()
    {
        // The pipelineConfig field is a string in ConfigBundle.
        // Setting it to "{invalid}" means its content is not parseable as PipelineConfiguration.
        // ValidateImportedSettings catches the JsonException and adds:
        //   "The pipeline settings cannot be read: ..."
        // ValidateAndDeserializeBundle returns BadRequest with that message.
        var bundle = new { pipelineConfig = "{invalid}", providerConfigs = Array.Empty<object>(), projects = Array.Empty<object>(), jobTemplates = Array.Empty<object>() };
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "config.json");

        var response = await _client.PostAsync("/api/config/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "malformed PipelineConfig JSON must be rejected with 400, not cause a 500");
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result.Should().NotBeNull();
        result!.Message.Should().Contain("pipeline settings",
            "the error message must mention 'pipeline settings' so the operator knows which field is malformed");
    }

    /// <summary>
    /// Covers the JsonException catch at ValidateImportedSettings (per-project Settings branch).
    /// POSTing a bundle where a project's settings string is not parseable as PipelineProject must
    /// return 400 with a per-project error message, not a 500.
    /// </summary>
    [Fact]
    public async Task ImportBundle_WithMalformedProjectSettings_Returns400WithPerProjectError()
    {
        // A project's Settings field is a string in ProjectDto.
        // Setting it to "{invalid}" means its content is not parseable as PipelineProject.
        // ValidateImportedSettings catches the JsonException and adds:
        //   "Project '{name}': its settings cannot be read: ..."
        // ValidateAndDeserializeBundle returns BadRequest with that message.
        const string projectName = "MalformedSettingsProject";
        var bundle = new
        {
            providerConfigs = Array.Empty<object>(),
            projects = new[] { new { id = Guid.NewGuid(), name = projectName, enabled = true, settings = "{invalid}" } },
            jobTemplates = Array.Empty<object>(),
        };
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bundle)));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "file", "config.json");

        var response = await _client.PostAsync("/api/config/import", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "malformed project settings JSON must be rejected with 400, not cause a 500");
        var result = await response.Content.ReadFromJsonAsync<ImportExportResult>(CaseInsensitiveOptions);
        result.Should().NotBeNull();
        result!.Message.Should().Contain(projectName,
            "the error message must name the project so the operator knows which project has malformed settings");
        result.Message.Should().Contain("settings cannot be read",
            "the error message must state that the settings field could not be read");
    }
}
