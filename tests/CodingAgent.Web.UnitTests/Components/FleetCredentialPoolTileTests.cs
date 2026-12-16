using CodingAgent.Web.UnitTests.Auth;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The Fleet "Kiro Credentials" stat only makes sense where a Kiro credential pool is configured;
/// a deployment without one (or one that runs no Kiro at all) should not see an empty Kiro tile.
/// </summary>
public class FleetCredentialPoolTileTests : BunitContext
{
    private const string TileLabel = "Kiro Credentials";
    private readonly Mock<IUiAgentClient> _mockAgents = new();

    public FleetCredentialPoolTileTests()
    {
        _mockAgents.Setup(c => c.GetAgentsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AgentEntryDto>());
        Services.AddSingleton(_mockAgents.Object);
        Services.AddTestAccess();
        Services.AddNoCredentials();
        JSInterop.SetupVoid("localStorageSet", _ => true).SetVoidResult();
        JSInterop.Setup<string?>("localStorageGet", _ => true).SetResult(null);
    }

    private static IEnumerable<string> StatLabels(IRenderedComponent<Fleet> cut) =>
        cut.FindAll(".cockpit-stat .cockpit-stat-l").Select(l => l.TextContent.Trim());

    [Fact]
    public void CredentialTile_WhenNoPoolConfigured_ShouldBeHidden()
    {
        _mockAgents.Setup(c => c.GetCredentialPoolAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CredentialPoolStatus(0, 0, 0));

        var cut = Render<Fleet>();

        StatLabels(cut).Should().NotContain(l => l.StartsWith(TileLabel));
        StatLabels(cut).Should().Contain("Agents");
    }

    [Fact]
    public void CredentialTile_WhenPoolStatusUnavailable_ShouldBeHidden()
    {
        _mockAgents.Setup(c => c.GetCredentialPoolAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var cut = Render<Fleet>();

        StatLabels(cut).Should().NotContain(l => l.StartsWith(TileLabel));
    }

    [Fact]
    public void CredentialTile_WhenPoolConfigured_ShouldShowAvailableOverTotal()
    {
        _mockAgents.Setup(c => c.GetCredentialPoolAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CredentialPoolStatus(Total: 2, Available: 1, Claimed: 1));

        var cut = Render<Fleet>();

        var tile = cut.FindAll(".cockpit-stat")
            .Single(s => s.QuerySelector(".cockpit-stat-l")!.TextContent.Trim().StartsWith(TileLabel));
        tile.QuerySelector(".cockpit-stat-v")!.TextContent.Trim().Should().Be("1/2");
    }
}
