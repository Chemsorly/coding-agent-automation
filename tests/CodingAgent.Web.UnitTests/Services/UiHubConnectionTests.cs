using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.SignalR;

namespace CodingAgent.Web.UnitTests.Services;

public class UiHubConnectionTests
{
    private sealed class NoToken : IUiAccessTokenSource
    {
        public ValueTask<string?> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }

    /// <summary>
    /// DisposeAsync stops the inner connection before disposing it; the other order throws
    /// ObjectDisposedException. Exercised without ever connecting.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_WithoutEverConnecting_DoesNotThrow()
    {
        var connection = new UiHubConnection(new Uri("http://localhost:59999/hubs/ui"), new NoToken());

        await FluentActions.Awaiting(() => connection.DisposeAsync().AsTask()).Should().NotThrowAsync();
    }

    /// <summary>
    /// The published client is trimmed: a hub payload that <see cref="UiJsonContext"/> does not list loses its values
    /// there. This test also catches the next payload type somebody adds to the hub.
    /// </summary>
    [Fact]
    public void UiJsonContext_KnowsEveryArgumentType_OfTheHubEvents()
    {
        var types = typeof(IUiHubClient).GetMethods()
            .SelectMany(m => m.GetParameters())
            .Select(p => p.ParameterType)
            .Distinct()
            .ToList();

        types.Should().Contain(typeof(RunStateSnapshot));
        foreach (var type in types)
        {
            UiJsonContext.Default.GetTypeInfo(type).Should().NotBeNull(
                "the UI hub sends {0}: add [JsonSerializable(typeof({0}))] to UiJsonContext", type);
        }
    }

    [Fact]
    public void UseUiJsonContext_PutsTheContextFirst()
    {
        var options = new JsonHubProtocolOptions();

        UiHubConnection.UseUiJsonContext(options);

        options.PayloadSerializerOptions.GetTypeInfo(typeof(RunStateSnapshot)).OriginatingResolver
            .Should().BeSameAs(UiJsonContext.Default);
    }

    /// <summary>The server writes with SignalR's default JSON options: camelCase, enums as numbers.</summary>
    [Fact]
    public void HubPayloads_WrittenByTheServersOptions_AreReadByTheClients()
    {
        var server = new JsonHubProtocolOptions().PayloadSerializerOptions;
        var clientOptions = new JsonHubProtocolOptions();
        UiHubConnection.UseUiJsonContext(clientOptions);
        var client = clientOptions.PayloadSerializerOptions;

        var snapshot = JsonSerializer.Deserialize<RunStateSnapshot>(
            JsonSerializer.Serialize(
                new RunStateSnapshot
                {
                    CurrentStep = PipelineStep.RunningQualityGates,
                    HighWaterMark = PipelineStep.RunningQualityGates,
                    IssueLabels = ["agent:next"],
                    FilesChangedCount = 4,
                    RunType = PipelineRunType.Implementation,
                    LatestQualityReport = new QualityGateReport
                    {
                        Compilation = new GateResult { GateName = "build", Passed = true },
                        Tests = new GateResult { GateName = "tests", Passed = false },
                    },
                },
                server),
            client);

        snapshot.Should().NotBeNull();
        snapshot!.CurrentStep.Should().Be(PipelineStep.RunningQualityGates);
        snapshot.HighWaterMark.Should().Be(PipelineStep.RunningQualityGates);
        snapshot.IssueLabels.Should().Equal("agent:next");
        snapshot.FilesChangedCount.Should().Be(4);
        snapshot.RunType.Should().Be(PipelineRunType.Implementation);
        snapshot.LatestQualityReport.Should().NotBeNull();
        snapshot.LatestQualityReport!.Compilation.GateName.Should().Be("build");
        snapshot.LatestQualityReport.Compilation.Passed.Should().BeTrue();
        snapshot.LatestQualityReport.Tests.GateName.Should().Be("tests");
        snapshot.LatestQualityReport.Tests.Passed.Should().BeFalse();

        var completedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.FromHours(1));
        var completion = JsonSerializer.Deserialize<JobCompletionPayload>(
            JsonSerializer.Serialize(
                new JobCompletionPayload
                {
                    FinalStep = PipelineStep.Completed,
                    CompletedAt = completedAt,
                    FailureCategory = FailureReason.AgentError,
                },
                server),
            client);

        completion.Should().NotBeNull();
        completion!.FinalStep.Should().Be(PipelineStep.Completed);
        completion.CompletedAt.Should().Be(completedAt);
        completion.FailureCategory.Should().Be(FailureReason.AgentError);
    }
}
