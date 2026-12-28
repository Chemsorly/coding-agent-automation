using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Interfaces;

/// <summary>
/// Tests for IIssueProvider default interface method implementations: what a provider answers that cannot read the
/// parts of an epic. <c>CallBase</c> makes the mock run the default implementation.
/// </summary>
public class IIssueProviderDefaultMethodTests
{
    [Fact]
    public async Task ListEpicPartsAsync_Default_ReturnsNoParts()
    {
        var mock = new Mock<IIssueProvider> { CallBase = true };

        var parts = await mock.Object.ListEpicPartsAsync("7", CancellationToken.None);

        parts.Should().BeEmpty();
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_Default_ReturnsNull()
    {
        var mock = new Mock<IIssueProvider> { CallBase = true };

        var scope = await mock.Object.GetParentEpicScopeAsync("7", CancellationToken.None);

        scope.Should().BeNull();
    }
}
