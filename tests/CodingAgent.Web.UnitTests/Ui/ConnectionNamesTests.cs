using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Ui;

/// <summary>The connection names match the Settings → Connections nodes.</summary>
public class ConnectionNamesTests
{
    [Theory]
    [InlineData(ProviderKind.Issue, "issue tracker", "Issue tracker")]
    [InlineData(ProviderKind.Repository, "repository", "Repository")]
    [InlineData(ProviderKind.Pipeline, "CI connection", "CI connection")]
    public void EachConnectionKind_HasItsTreeName(ProviderKind kind, string inSentence, string atStart)
    {
        ConnectionNames.Of(kind).Should().Be(inSentence);
        ConnectionNames.Capitalized(kind).Should().Be(atStart);
    }
}
