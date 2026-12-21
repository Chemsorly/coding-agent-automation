using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Orchestration.Health;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.ModelLists;

/// <summary>An API host whose model list update runs over a faked Kubernetes client and agent answer.</summary>
public sealed class ModelListApiFactory : ApiWebApplicationFactory
{
    public Mock<IModelFetchReceiver> Receiver { get; } = new();

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        var kube = new Mock<IKubernetesJobClient>();
        kube.Setup(k => k.ReadJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, string _, CancellationToken _) => new V1Job { Metadata = new V1ObjectMeta { Name = name, Uid = "uid" } });
        var config = new Mock<IPipelineConfigStore>();
        config.Setup(c => c.LoadPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        var templates = AgentRoutingTestData.JobTemplates(
            ("dotnet,kiro", JobTemplateProviderType.Kiro), ("claude", JobTemplateProviderType.Claude), ("opencode", JobTemplateProviderType.Opencode));
        services.RemoveAll<ModelListUpdateService>();
        services.AddSingleton(sp => new ModelListUpdateService(
            new ModelFetchJobService(new ModelFetchJobDependencies(
                kube.Object, templates,
                new DispatchServiceOptions { Namespace = "ns", AgentApiKeyValue = "test-master-key", KiroPvcPool = ["pvc-0"] },
                config.Object, Receiver.Object, AgentStartGateFakes.AllowAll(),
                PollTimeoutSecondsOverride: 1, PollIntervalMs: 1, Logger: Serilog.Core.Logger.None)),
            sp.GetRequiredService<AgentModelListStore>(),
            sp.GetRequiredService<IDistributedLockProvider>(),
            TimeProvider.System,
            Serilog.Core.Logger.None));
    }
}

/// <summary>Spec 058 DD3, req 2.2, 2.9, 10.1 T1/T2: <c>POST /api/ui/settings/models/{credential}/update</c>.</summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiModelListEndpointTests : IClassFixture<ModelListApiFactory>
{
    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private readonly ModelListApiFactory _factory;

    public UiModelListEndpointTests(ModelListApiFactory factory) => _factory = factory;

    private HttpClient Admin()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(TestUserTokens.Global(AccessRole.Admin)));
        return client;
    }

    private void Answer(ModelFetchReceiveResult result, Action<string>? onTool = null)
    {
        _factory.Receiver.Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string tool, int _, int _, CancellationToken _) => onTool?.Invoke(tool))
            .ReturnsAsync(result);
        _factory.Receiver.Setup(r => r.WaitAndFetchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string tool, string? _, int _, int _, CancellationToken _) => onTool?.Invoke(tool))
            .ReturnsAsync(result);
    }

    [Fact]
    public async Task AnUnknownTool_Is400()
    {
        var response = await Admin().PostAsync("/api/ui/settings/models/gemini/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Unknown agent credential 'gemini'.");
    }

    [Fact]
    public async Task AProviderConfigName_IsNotACredential_Spec061S14()
    {
        var response = await Admin().PostAsync("/api/ui/settings/models/ClaudeCode/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Unknown agent credential 'ClaudeCode'.");
    }

    [Fact]
    public async Task AClaudeCredential_FetchesWithTheClaudeTool_AndReturnsItsList_Spec061Req6_1()
    {
        string? sentTool = null;
        Answer(ModelFetchReceiveResult.Success([new AgentModelInfo { ModelId = "sonnet" }]), t => sentTool = t);

        var response = await Admin().PostAsync("/api/ui/settings/models/claude-subscription/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sentTool.Should().Be("claude");
        var list = await response.Content.ReadFromJsonAsync<AgentModelList>();
        list!.Tool.Should().Be("claude");
        list.Credential.Should().Be("claude-subscription");
    }

    [Fact]
    public async Task AnOpenCodeBackend_UpdatesTheOpenCodeList_Spec061Req6_1()
    {
        Answer(ModelFetchReceiveResult.Success([new AgentModelInfo { ModelId = "sonnet" }]));

        var response = await Admin().PostAsync($"/api/ui/settings/models/{Uri.EscapeDataString("opencode:commandcode")}/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync();
        json.Should().Contain("\"tool\":\"opencode\"").And.Contain("\"credential\":\"opencode\"");
    }

    [Fact]
    public async Task Success_Is200_WithTheStoredList()
    {
        Answer(ModelFetchReceiveResult.Success([
            new AgentModelInfo { ModelId = "inferx/deepseek-v4.1-flash", Description = "DeepSeek V4.1 Flash" },
            new AgentModelInfo { ModelId = "inferx/deepseek-v4.1" }]));

        var response = await Admin().PostAsync("/api/ui/settings/models/opencode/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync();
        json.Should().Contain("\"tool\":\"opencode\"").And.Contain("\"entries\":[").And.Contain("\"updatedAt\":");
        var list = System.Text.Json.JsonSerializer.Deserialize<AgentModelList>(json, WebJson);
        list!.Entries.Should().Equal(new AgentModelEntry("inferx/deepseek-v4.1-flash", "DeepSeek V4.1 Flash"), new AgentModelEntry("inferx/deepseek-v4.1", null));
    }

    [Fact]
    public async Task AFailedUpdate_Is502_WithTheReasonAsAJsonString()
    {
        Answer(ModelFetchReceiveResult.Failed(ModelFetchFailure.ToolError, "kiro-cli exited with code 1: boom"));

        var response = await Admin().PostAsync("/api/ui/settings/models/kiro/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await response.Content.ReadFromJsonAsync<string>()).Should().Be("kiro-cli exited with code 1: boom");
    }

    [Fact]
    public async Task WhileAnUpdateOfTheToolRuns_Is409()
    {
        var locks = _factory.Services.GetRequiredService<IDistributedLockProvider>();
        await using var held = await locks.AcquireAsync(AgentModelList.KeyOf("claude-subscription"));

        var response = await Admin().PostAsync("/api/ui/settings/models/claude-subscription/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("An update of the Claude subscription model list is running.");
    }

    // Spec 058 req 1.5: the routing page answer carries the stored lists.
    [Fact]
    public async Task TheRoutingPage_CarriesTheModelLists_Spec058Req1_5()
    {
        var store = _factory.Services.GetRequiredService<AgentModelListStore>();
        await store.SaveListAsync("kiro", [new AgentModelEntry("claude-sonnet-4.6", "Balanced")], "caa-models-1", DateTimeOffset.UtcNow, CancellationToken.None);

        var page = await Admin().GetFromJsonAsync<UiAgentRoutingPage>("/api/ui/settings/agent-routing");

        page!.ModelLists.Should().Contain(l => l.Tool == "kiro" && l.Entries.Any(e => e.Name == "claude-sonnet-4.6"));
    }

    // T2: operators and readers may not update.
    [Theory]
    [InlineData(AccessRole.Operator)]
    [InlineData(AccessRole.ReadOnly)]
    public async Task NonAdmins_Get403(AccessRole role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(TestUserTokens.Global(role)));

        (await client.PostAsync("/api/ui/settings/models/claude/update", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
