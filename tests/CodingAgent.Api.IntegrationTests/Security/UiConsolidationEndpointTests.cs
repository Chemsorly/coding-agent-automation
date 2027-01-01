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
using CodingAgent.Web.Ui;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Security;

/// <summary>
/// Spec 051 2.4b: the Consolidation page on the UI surface. Reading needs global read and triggering
/// global operator, as the page required before; a project role is not enough, because a brain and its
/// consolidation can serve several projects. The web's real <see cref="UiConsolidationClient"/> drives
/// the round trips, so this doubles as its contract test. ConsolidationPageServiceTests cover what the
/// cards say.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiConsolidationEndpointTests(ApiWebApplicationFactory factory)
{
    private const string Project = "6f1c2a9e-0000-0000-0000-0000000000d1";
    private const string Template = "7a000000-0000-0000-0000-0000000000d1";
    private const string RepoProvider = "8b000000-0000-0000-0000-0000000000d1";
    private const string Profile = "9c000000-0000-0000-0000-0000000000d1";
    private const string ScopedProject = "6f1c2a9e-0000-0000-0000-0000000000d2";
    private const string ScopedTemplate = "7a000000-0000-0000-0000-0000000000d2";
    private const string OtherProject = "6f1c2a9e-0000-0000-0000-0000000000d3";
    private static readonly string[] Labels = ["consolidation-ui-test"];

    private sealed class FixedToken(string token) : IUiAccessTokenSource
    {
        public ValueTask<string?> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(token);
    }

    private UiConsolidationClient Client(AccessGrant grant) => new(factory.CreateClient(), new FixedToken(TestUserTokens.For(grant)));

    private HttpClient Http(AccessGrant grant)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private Task SeedAsync() => SeedProjectAsync(Project, "Delta", Template, "delta-api");

    private Task SeedScopedAsync() => SeedProjectAsync(ScopedProject, "Echo", ScopedTemplate, "echo-api");

    private async Task SeedProjectAsync(string projectId, string projectName, string templateId, string templateName)
    {
        var projects = factory.Services.GetRequiredService<IProjectStore>();
        await projects.SaveProjectAsync(new PipelineProject { Id = projectId, Name = projectName, MaxRefactoringProposals = 9 }, CancellationToken.None);
        await projects.SaveTemplateAsync(projectId, new PipelineJobTemplate
        {
            Id = templateId,
            Name = templateName,
            IssueProviderId = "ip-delta",
            RepoProviderId = RepoProvider,
            BrainProviderId = "brain-delta",
            Enabled = true,
            RequiredLabels = [.. Labels],
            // Spec 053: the template's Consolidation row routes its consolidations.
            AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Consolidation] = AgentRoutingTestData.Route(Profile) },
        }, CancellationToken.None);
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IProviderConfigStore>().SaveProviderConfigAsync(new ProviderConfig
        {
            Id = RepoProvider,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Delta repo",
        }, CancellationToken.None);
        await factory.Services.GetRequiredService<IAgentProfileStore>().SaveAgentProfileAsync(
            AgentRoutingTestData.Profile(Profile, displayName: "Delta agent"), CancellationToken.None);
    }

    [IdorCase("GET /api/ui/consolidation/templates/{templateId}/refactoring-scan")]
    [Fact]
    public async Task Reading_NeedsGlobalRead_AProjectRoleIsNotEnough()
    {
        var projectOperator = Http(TestUserTokens.Scoped(Project, AccessRole.Operator));

        (await projectOperator.GetAsync("/api/ui/consolidation")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await projectOperator.GetAsync($"/api/ui/consolidation/templates/{Template}/refactoring-scan")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Http(TestUserTokens.Global(AccessRole.ReadOnly)).GetAsync("/api/ui/consolidation")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Triggering_NeedsGlobalOperate()
    {
        var body = new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, null, false);

        (await Http(TestUserTokens.Global(AccessRole.ReadOnly)).PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Http(TestUserTokens.Scoped(Project, AccessRole.Operator)).PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Overview_AndRefactoringScan_RoundTripThroughTheClient()
    {
        await SeedAsync();
        var reader = Client(TestUserTokens.Global(AccessRole.ReadOnly));

        var overview = await reader.GetOverviewAsync();
        var scan = await reader.GetRefactoringScanSettingsAsync(Template);

        overview.Templates.Should().ContainEquivalentOf(new UiConsolidationTemplate(Template, "delta-api", Project, "Delta", true));
        overview.Brains.Should().Contain(b => b.Id == "brain-delta" && b.TemplateIds.Contains(Template));
        scan.MaxProposals.Should().Be(9);
        scan.MaxProposalsIsProjectOverride.Should().BeTrue();
    }

    [Fact]
    public async Task Trigger_QueuesTheRun_AndASecondIsRefusedWithTheReason()
    {
        await SeedAsync();
        var operatorClient = Client(TestUserTokens.Global(AccessRole.Operator));

        var queued = await operatorClient.TriggerAsync(ConsolidationRunType.RefactoringDetection, Template, autoDispatch: false);
        var again = () => operatorClient.TriggerAsync(ConsolidationRunType.RefactoringDetection, Template, autoDispatch: false);

        queued.Should().Be("Refactoring Scan queued — waiting for an idle agent.");
        (await again.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("Refactoring scan rejected for delta-api — already running*");
    }

    [Fact]
    public async Task RefactoringScan_ProjectOperatorOfTheTemplatesProject_QueuesIt()
    {
        await SeedScopedAsync();

        var queued = await Client(TestUserTokens.Scoped(ScopedProject, AccessRole.Operator))
            .TriggerAsync(ConsolidationRunType.RefactoringDetection, ScopedTemplate, autoDispatch: false);

        queued.Should().EndWith("queued — waiting for an idle agent.");
    }

    [Fact]
    public async Task RefactoringScan_OperatorOfAnotherProject_IsNotFound()
    {
        await SeedScopedAsync();
        var body = new UiConsolidationTriggerRequest(ConsolidationRunType.RefactoringDetection, ScopedTemplate, false);

        (await Http(TestUserTokens.Scoped(OtherProject, AccessRole.Operator))
                .PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RefactoringScan_ProjectReader_IsForbidden()
    {
        var body = new UiConsolidationTriggerRequest(ConsolidationRunType.RefactoringDetection, ScopedTemplate, false);

        (await Http(TestUserTokens.Scoped(ScopedProject, AccessRole.ReadOnly))
                .PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RefactoringScan_ReaderOfTemplatesProject_IsForbidden()
    {
        await SeedScopedAsync();
        var body = new UiConsolidationTriggerRequest(ConsolidationRunType.RefactoringDetection, ScopedTemplate, false);
        // Operator on another project passes AnyOperator, so the handler's DemandOperate on the
        // template's project must refuse the read-only role there.
        var operatorOfOtherReaderOfScoped = new AccessGrant(AccessRole.None,
            new Dictionary<string, AccessRole>
            {
                [OtherProject] = AccessRole.Operator,
                [ScopedProject] = AccessRole.ReadOnly,
            }, []);

        (await Http(operatorOfOtherReaderOfScoped).PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BrainConsolidation_WithAProjectOwnedTemplate_IsForbiddenForProjectOperator()
    {
        await SeedScopedAsync();
        var body = new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, ScopedTemplate, false);

        (await Http(TestUserTokens.Scoped(ScopedProject, AccessRole.Operator))
                .PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RefactoringScan_ProjectOperator_WithoutATemplate_IsForbidden()
    {
        // Both null and empty template IDs fall back to the global-operator check.
        var withoutTemplate = new UiConsolidationTriggerRequest(ConsolidationRunType.RefactoringDetection, null, false);
        var withEmptyTemplate = new UiConsolidationTriggerRequest(ConsolidationRunType.RefactoringDetection, "", false);
        var client = Http(TestUserTokens.Scoped(ScopedProject, AccessRole.Operator));

        (await client.PostAsJsonAsync("/api/ui/consolidation/runs", withoutTemplate))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/ui/consolidation/runs", withEmptyTemplate))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RefactoringScan_ProjectOperator_WithAnUnknownTemplate_IsForbidden()
    {
        var body = new UiConsolidationTriggerRequest(
            ConsolidationRunType.RefactoringDetection, "7a000000-0000-0000-0000-0000000000ff", false);

        (await Http(TestUserTokens.Scoped(ScopedProject, AccessRole.Operator))
                .PostAsJsonAsync("/api/ui/consolidation/runs", body))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AutoCounters_NeedsGlobalRead_AndReturnsEmptyWhenThresholdsAreZero()
    {
        // Authorization: a project-scoped role is not enough (same as the overview endpoint).
        (await Http(TestUserTokens.Scoped(Project, AccessRole.Operator))
            .GetAsync("/api/ui/consolidation/auto-counters"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // With global read and all auto-start thresholds at their default (0), all counter
        // dictionaries are empty.
        var counters = await Client(TestUserTokens.Global(AccessRole.ReadOnly)).GetAutoCountersAsync();

        counters.BrainCounters.Should().BeEmpty();
        counters.RefactoringCounters.Should().BeEmpty();
    }
}
