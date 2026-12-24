using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Security;

/// <summary>
/// #4815: the UI reads of job templates carry no repository secret value, and setup commands and steering only for who
/// can administer the template's project. A save of the masked template keeps the stored values. The service surface and
/// the export keep the real ones.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiTemplateSecretTests(ApiWebApplicationFactory factory)
{
    private const string ProjectP = "6f1c2a9e-0000-0000-0000-000000000c01";
    private const string ProjectQ = "6f1c2a9e-0000-0000-0000-000000000c02";
    private const string TemplateP = "6f1c2a9e-0000-0000-0000-000000000c03";
    private const string TemplateQ = "6f1c2a9e-0000-0000-0000-000000000c04";
    private const string SecretCanary = "canary-template-secret-4815a";
    private const string OtherCanary = "canary-template-other-4815b";
    private const string CommandCanary = "echo canary-setup-command-4815c";
    private const string SteeringCanary = "canary steering text 4815d";

    private static readonly System.Text.Json.JsonSerializerOptions Json = PipelineJsonOptions.Default;

    private HttpClient Client(AccessGrant grant)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private HttpClient GlobalAdmin => Client(TestUserTokens.Global(AccessRole.Admin));

    private IProjectStore Store => factory.Services.GetRequiredService<IProjectStore>();

    private static PipelineJobTemplate Template(string id, string name, string suffix) => new()
    {
        Id = id,
        Name = name,
        IssueProviderId = "issue-secret-" + suffix,
        RepoProviderId = "repo-secret-" + suffix,
        Enabled = true,
        Secrets = new Dictionary<string, string> { ["NUGET_TOKEN"] = SecretCanary, ["OTHER"] = OtherCanary },
        SetupSteps = [new SetupStep { Name = "restore", Command = CommandCanary }],
        SteeringContent = SteeringCanary,
    };

    private async Task SeedAsync()
    {
        foreach (var (projectId, templateId, name, suffix) in new[]
                 {
                     (ProjectP, TemplateP, "Secret Papa", "p"),
                     (ProjectQ, TemplateQ, "Secret Quebec", "q"),
                 })
        {
            await Store.SaveProjectAsync(new PipelineProject { Id = projectId, Name = name, Enabled = true }, CancellationToken.None);
            await Store.SaveTemplateAsync(projectId, Template(templateId, name + " repo", suffix), CancellationToken.None);
        }
    }

    private async Task<PipelineJobTemplate> StoredTemplateAsync(string projectId, string templateId) =>
        (await Store.LoadTemplatesForProjectAsync(projectId, CancellationToken.None)).Single(t => t.Id == templateId);

    private static async Task<string> BodyAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        return await response.Content.ReadAsStringAsync();
    }

    private static PipelineJobTemplate PageTemplate(string body, string templateId) =>
        System.Text.Json.JsonSerializer.Deserialize<UiPipelinesPage>(body, Json)!.Templates.Single(t => t.Id == templateId);

    private static async Task<PipelineJobTemplate> LoadFromPageAsync(HttpClient client, string templateId) =>
        PageTemplate(await BodyAsync(client, "/api/ui/pipelines"), templateId);

    private static Task<HttpResponseMessage> SaveAsync(HttpClient client, PipelineJobTemplate template) =>
        client.PutAsJsonAsync($"/api/ui/settings/projects/{ProjectP}/templates", template, Json);

    private static void ShouldHaveMaskedSecrets(PipelineJobTemplate template, string who) =>
        template.Secrets.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["NUGET_TOKEN"] = "****", ["OTHER"] = "****" }, who);

    private static void ShouldHaveRealSecrets(PipelineJobTemplate template) =>
        template.Secrets.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["NUGET_TOKEN"] = SecretCanary, ["OTHER"] = OtherCanary });

    private static void ShouldHaveNoCommandsAndNoSteering(PipelineJobTemplate template, string who)
    {
        template.SetupSteps.Should().Equal([new SetupStep { Name = "restore", Command = "****" }], who);
        template.SteeringContent.Should().BeNull(who);
    }

    private static void ShouldHaveCommandsAndSteering(PipelineJobTemplate template, string who)
    {
        template.SetupSteps.Should().Equal([new SetupStep { Name = "restore", Command = CommandCanary }], who);
        template.SteeringContent.Should().Be(SteeringCanary, who);
    }

    [Fact]
    public async Task NoUiRead_CarriesARepositorySecretValue()
    {
        await SeedAsync();
        var grants = new (string Who, AccessGrant Grant)[]
        {
            ("global readonly", TestUserTokens.Global(AccessRole.ReadOnly)),
            ("global operator", TestUserTokens.Global(AccessRole.Operator)),
            ("global admin", TestUserTokens.Global(AccessRole.Admin)),
            ("readonly on P", TestUserTokens.Scoped(ProjectP, AccessRole.ReadOnly)),
            ("admin on P", TestUserTokens.Scoped(ProjectP, AccessRole.Admin)),
        };

        foreach (var (who, grant) in grants)
        {
            var body = await BodyAsync(Client(grant), "/api/ui/pipelines");

            body.Should().NotContain(SecretCanary, who).And.NotContain(OtherCanary, who);
            ShouldHaveMaskedSecrets(PageTemplate(body, TemplateP), who);
        }

        var settings = await BodyAsync(GlobalAdmin, "/api/ui/settings/templates");

        settings.Should().NotContain(SecretCanary).And.NotContain(OtherCanary);
        var templates = System.Text.Json.JsonSerializer.Deserialize<List<PipelineJobTemplate>>(settings, Json)!;
        ShouldHaveMaskedSecrets(templates.Single(t => t.Id == TemplateP), "settings templates");
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly)]
    [InlineData(AccessRole.Operator)]
    public async Task WithoutAdminOnTheProject_ATemplateHasNoSetupCommandsAndNoSteering(AccessRole role)
    {
        await SeedAsync();

        foreach (var (who, grant) in new[]
                 {
                     ("global " + role, TestUserTokens.Global(role)),
                     (role + " on P", TestUserTokens.Scoped(ProjectP, role)),
                 })
        {
            var body = await BodyAsync(Client(grant), "/api/ui/pipelines");

            body.Should().NotContain(CommandCanary, who).And.NotContain(SteeringCanary, who);
            ShouldHaveNoCommandsAndNoSteering(PageTemplate(body, TemplateP), who);
        }
    }

    [Fact]
    public async Task ProjectAdmin_GetsSetupCommandsAndSteering_OfTheirOwnProjectOnly()
    {
        await SeedAsync();
        var adminOfPReaderOfQ = new AccessGrant(
            AccessRole.None,
            new Dictionary<string, AccessRole> { [ProjectP] = AccessRole.Admin, [ProjectQ] = AccessRole.ReadOnly },
            []);

        var scoped = await BodyAsync(Client(adminOfPReaderOfQ), "/api/ui/pipelines");
        var global = await BodyAsync(GlobalAdmin, "/api/ui/pipelines");

        ShouldHaveCommandsAndSteering(PageTemplate(scoped, TemplateP), "admin of P reads P");
        ShouldHaveNoCommandsAndNoSteering(PageTemplate(scoped, TemplateQ), "admin of P reads Q");
        ShouldHaveCommandsAndSteering(PageTemplate(global, TemplateP), "global admin reads P");
        ShouldHaveCommandsAndSteering(PageTemplate(global, TemplateQ), "global admin reads Q");
    }

    [Fact]
    public async Task AOneClickSwitch_SendingTheLoadedTemplateBack_KeepsTheStoredSecrets()
    {
        await SeedAsync();
        var loaded = await LoadFromPageAsync(GlobalAdmin, TemplateP);
        ShouldHaveMaskedSecrets(loaded, "the switch sends back what the page loaded");

        using var response = await SaveAsync(GlobalAdmin, loaded with { TriageEnabled = true, AgentRoutes = null });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var stored = await StoredTemplateAsync(ProjectP, TemplateP);
        stored.TriageEnabled.Should().BeTrue();
        ShouldHaveRealSecrets(stored);
        ShouldHaveCommandsAndSteering(stored, "stored after the switch");
    }

    [Fact]
    public async Task ProjectAdmin_SavesTheMaskedBehaviour_KeepsAddsAndRemovesSecrets()
    {
        await SeedAsync();
        var adminOfP = Client(TestUserTokens.Scoped(ProjectP, AccessRole.Admin));
        var loaded = await LoadFromPageAsync(adminOfP, TemplateP);

        using var response = await SaveAsync(adminOfP, loaded with
        {
            Secrets = new Dictionary<string, string> { ["NUGET_TOKEN"] = "****", ["NEW_KEY"] = "new-value" },
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var stored = await StoredTemplateAsync(ProjectP, TemplateP);
        stored.Secrets.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["NUGET_TOKEN"] = SecretCanary, ["NEW_KEY"] = "new-value" });
        ShouldHaveCommandsAndSteering(stored, "stored after the Behaviour save");
    }

    [Fact]
    public async Task AMaskWithoutAStoredValue_IsRefused_AndNothingIsStored()
    {
        await SeedAsync();
        var loaded = await LoadFromPageAsync(GlobalAdmin, TemplateP);

        using var unknownKey = await SaveAsync(GlobalAdmin, loaded with
        {
            Secrets = new Dictionary<string, string> { ["UNKNOWN"] = "****" },
        });

        unknownKey.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unknownKey.Content.ReadAsStringAsync()).Should().Contain("repository secret").And.Contain("UNKNOWN");
        ShouldHaveRealSecrets(await StoredTemplateAsync(ProjectP, TemplateP));

        // Its own name and repository, so that only the mask can refuse it.
        var newId = Guid.NewGuid().ToString();
        using var newTemplate = await SaveAsync(GlobalAdmin, Template(newId, "Secret New repo", "new") with
        {
            Secrets = new Dictionary<string, string> { ["A"] = "****" },
        });

        newTemplate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await newTemplate.Content.ReadAsStringAsync()).Should().Contain("repository secret");
        (await Store.LoadTemplatesForProjectAsync(ProjectP, CancellationToken.None)).Should().NotContain(t => t.Id == newId);
    }

    [Fact]
    public async Task TheServiceSurfaceAndTheExport_KeepTheRealValues()
    {
        await SeedAsync();
        var service = factory.CreateClient();
        service.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiWebApplicationFactory.ApiKey);

        var templates = await BodyAsync(service, "/api/config/templates");
        var export = await BodyAsync(GlobalAdmin, "/api/ui/settings/export");

        templates.Should().Contain(SecretCanary).And.Contain(CommandCanary);
        export.Should().Contain(SecretCanary);
    }
}
