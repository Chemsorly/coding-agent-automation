using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;
using Moq;

namespace CodingAgent.Web.UnitTests.TestUtilities;

/// <summary>
/// #3577: a project admin's project page reads the templates and issue trackers from the Pipelines page
/// (<see cref="IUiConfigClient.GetPipelinesPageAsync"/>) instead of the Settings lists.
/// </summary>
public static class ProjectPageClients
{
    public static Mock<IUiConfigClient> UiConfig(IReadOnlyList<PipelineJobTemplate>? templates = null, IReadOnlyList<ProviderConfig>? issueProviders = null)
    {
        var client = new Mock<IUiConfigClient>();
        client.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelinesPage([], templates ?? [], issueProviders ?? [], [], [], [], [], [], new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(), 3));
        return client;
    }

    /// <summary>What the project owns (spec 062); by default a stored project that owns nothing.</summary>
    public static Mock<IUiProjectConnectionClient> Connections(params ProviderConfig[] owned)
    {
        var client = new Mock<IUiProjectConnectionClient>();
        client.Setup(c => c.GetConnectionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProjectConnections(owned.Select(c => new UiProjectConnection(c, [])).ToList(), [], null, [], [], 0));
        return client;
    }
}
