using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Ui;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.ModelLists;

/// <summary>
/// Spec 058 req 4.5, 8.3, DD9: a routing save whose models are not on their tool's list is logged once at Information
/// with <c>UnlistedModels</c> as structured data (OpenCode names contain <c>/</c>, so no joined string).
/// </summary>
public sealed class UnlistedModelsLogTests
{
    private readonly List<LogEvent> _events = [];
    private readonly AgentModelListStore _lists = new(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()), Serilog.Core.Logger.None);

    private static readonly IReadOnlyList<AgentProfile> Profiles =
    [
        AgentRoutingTestData.Profile("p-claude", "claude"),
        AgentRoutingTestData.Profile("p-claude-key", "claude", settings: new Dictionary<string, string>
        {
            [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.ApiKey,
        }),
        AgentRoutingTestData.Profile("p-opencode", "opencode"),
    ];

    private static readonly CodingAgent.Kubernetes.JobTemplateStore Templates = AgentRoutingTestData.JobTemplates(
        ("claude", JobTemplateProviderType.Claude), ("opencode", JobTemplateProviderType.Opencode));

    private Task StoreAsync(string tool, params string[] names) =>
        _lists.SaveListAsync(tool, names.Select(n => new AgentModelEntry(n, null)).ToList(), "caa-models-1", DateTimeOffset.UtcNow, CancellationToken.None);

    [Fact]
    public async Task ARoutingWithUnlistedModels_LogsThemAsStructuredData_Spec058Req8_3()
    {
        await StoreAsync("opencode", "inferx/deepseek-v4.1");
        var routing = AgentRoutingTestData.Routing("p-opencode", "inferx/not-defined", "auto",
            (WorkItemTaskType.Review, new AgentRoute("p-opencode", "inferx/deepseek-v4.1", "auto")));

        await UiModelListEndpoints.LogUnlistedAsync(
            (toolOf, lists) => AgentModelLists.Unlisted(routing, toolOf, lists), Profiles, Templates, _lists,
            AgentRoutingTestSupport.Logger(_events), CancellationToken.None);

        var log = _events.Should().ContainSingle().Which;
        log.Level.Should().Be(LogEventLevel.Information);
        log.MessageTemplate.Text.Should().Be("Routing saved with models not on their tool's list: {@UnlistedModels}");
        var models = log.Properties["UnlistedModels"].Should().BeOfType<SequenceValue>().Which.Elements;
        var model = models.Should().ContainSingle().Which.Should().BeOfType<StructureValue>().Which;
        model.Properties.Select(p => (p.Name, p.Value.ToString())).Should().Equal(
            ("Row", "\"Default\""), ("Tool", "\"opencode\""), ("Model", "\"inferx/not-defined\""));
    }

    [Fact]
    public async Task AnApiKeyProfile_IsCheckedAgainstTheApiKeysList_Spec061Req6_1()
    {
        await StoreAsync("claude-subscription", "sonnet");
        await StoreAsync("claude-api-key", "claude-opus-5-5");
        var routing = AgentRoutingTestData.Routing("p-claude-key", "sonnet", "auto");

        await UiModelListEndpoints.LogUnlistedAsync(
            (toolOf, lists) => AgentModelLists.Unlisted(routing, toolOf, lists), Profiles, Templates, _lists,
            AgentRoutingTestSupport.Logger(_events), CancellationToken.None);

        var log = _events.Should().ContainSingle().Which;
        var models = log.Properties["UnlistedModels"].Should().BeOfType<SequenceValue>().Which.Elements;
        var model = models.Should().ContainSingle().Which.Should().BeOfType<StructureValue>().Which;
        model.Properties.Select(p => (p.Name, p.Value.ToString())).Should().Equal(
            ("Row", "\"Default\""), ("Tool", "\"claude-api-key\""), ("Model", "\"sonnet\""));
    }

    [Fact]
    public async Task AllModelsListed_OrNoList_LogsNothing_D6()
    {
        await StoreAsync("claude", "sonnet");
        var routing = AgentRoutingTestData.Routing("p-claude", "sonnet", "auto",
            (WorkItemTaskType.Review, new AgentRoute("p-opencode", "anything/goes", "auto")));

        await UiModelListEndpoints.LogUnlistedAsync(
            (toolOf, lists) => AgentModelLists.Unlisted(routing, toolOf, lists), Profiles, Templates, _lists,
            AgentRoutingTestSupport.Logger(_events), CancellationToken.None);

        _events.Should().BeEmpty("sonnet is listed and OpenCode has no list");
    }

    // A failing check never fails the save: it is logged as a warning and swallowed.
    [Fact]
    public async Task AFailingCheck_IsAWarning_AndNeverThrows_Spec058Req4_5()
    {
        await StoreAsync("claude", "sonnet");

        var act = () => UiModelListEndpoints.LogUnlistedAsync(
            (_, _) => throw new InvalidOperationException("broken"), Profiles, Templates, _lists,
            AgentRoutingTestSupport.Logger(_events), CancellationToken.None);

        await act.Should().NotThrowAsync();
        var log = _events.Should().ContainSingle().Which;
        log.Level.Should().Be(LogEventLevel.Warning);
        log.MessageTemplate.Text.Should().Be("Could not check the saved routing against the model lists");
        log.Exception.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task RepositoryRows_LogWithTheTemplateId_Spec058DD9()
    {
        await StoreAsync("claude", "sonnet");
        var rows = new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Implementation] = new("p-claude", "sonnet", "auto", LightModel: "claude-haiku-typo"),
        };

        await UiModelListEndpoints.LogUnlistedAsync(
            (toolOf, lists) => AgentModelLists.Unlisted(rows, toolOf, lists), Profiles, Templates, _lists,
            AgentRoutingTestSupport.Logger(_events).ForContext("TemplateId", "t-1"), CancellationToken.None);

        var log = _events.Should().ContainSingle().Which;
        log.Properties["TemplateId"].ToString().Should().Be("\"t-1\"");
        log.Properties["UnlistedModels"].ToString().Should().Contain("Implementation (light)").And.Contain("claude-haiku-typo");
    }
}
