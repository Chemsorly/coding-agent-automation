using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>Tests for <see cref="ConnectionProviderTypes"/>: the keys are those the connection forms have always stored.</summary>
public class ConnectionProviderTypesTests
{
    [Theory]
    [InlineData("GitHub", "apiUrl,clientId,installationId,privateKeyBase64,owner,repo")]
    [InlineData("GitLab", "apiUrl,accessToken,projectId")]
    public void SharedSettings_AreWhatTheRelatedConnectionsOfARepositoryShare(string type, string keys) =>
        ConnectionProviderTypes.Find(type)!.SharedSettings.Should().Equal(keys.Split(','));

    [Theory]
    [InlineData("GitHub")]
    [InlineData("GitLab")]
    public void Settings_AreTheSharedOnesAndTheBaseBranch(string type)
    {
        var entry = ConnectionProviderTypes.Find(type)!;

        entry.Settings.Should().Equal([.. entry.SharedSettings, ProviderSettingKeys.BaseBranch]);
    }

    [Fact]
    public void EveryType_SupportsRepositoryTrackerAndCi() =>
        ConnectionProviderTypes.All.Should().OnlyContain(t =>
            t.Kinds.Contains(ProviderKind.Repository) && t.Kinds.Contains(ProviderKind.Issue) && t.Kinds.Contains(ProviderKind.Pipeline));

    [Theory]
    [InlineData("github")]
    [InlineData("KiroCli")]
    [InlineData("")]
    [InlineData(null)]
    public void Find_AnotherSpellingOrAnotherProvider_IsNull(string? type) => ConnectionProviderTypes.Find(type).Should().BeNull();
}
