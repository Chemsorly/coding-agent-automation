using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>Tests for <see cref="ConnectionTarget"/>: connections to the same repository or tracker share one key.</summary>
public class ConnectionTargetTests
{
    private static ProviderConfig GitHub(
        string? owner = "acme", string? repo = "api", string? apiUrl = null, string id = "c1", string name = "Api", string key = "key") =>
        Connection(ProviderTypes.GitHub, id, name, (ProviderSettingKeys.Owner, owner), (ProviderSettingKeys.Repo, repo),
            (ProviderSettingKeys.ApiUrl, apiUrl), (ProviderSettingKeys.PrivateKeyBase64, key));

    private static ProviderConfig GitLab(string? projectId = "42", string? apiUrl = null) =>
        Connection(ProviderTypes.GitLab, "c1", "Api", (ProviderSettingKeys.ProjectId, projectId), (ProviderSettingKeys.ApiUrl, apiUrl));

    private static ProviderConfig Connection(string type, string id, string name, params (string Key, string? Value)[] settings) => new()
    {
        Id = id, DisplayName = name, Kind = ProviderKind.Repository, ProviderType = type,
        Settings = settings.Where(s => s.Value is not null).ToDictionary(s => s.Key, s => s.Value!)
    };

    [Fact]
    public void KeyOf_SameRepository_IsEqual_WhateverIdNameAndCredentials()
    {
        var key = ConnectionTarget.KeyOf(GitHub(apiUrl: "https://api.github.com"));

        key.Should().NotBeNull();
        ConnectionTarget.KeyOf(GitHub(apiUrl: "https://api.github.com", id: "c2", name: "Other", key: "other")).Should().Be(key);
        ConnectionTarget.KeyOf(GitHub(owner: " ACME ", repo: "Api", apiUrl: "https://api.github.com")).Should().Be(key);
        ConnectionTarget.KeyOf(GitHub(apiUrl: "https://api.github.com/")).Should().Be(key);
    }

    [Fact]
    public void KeyOf_SlashesAroundTheNames_AndTheCaseOfTheProviderType_DoNotMatter()
    {
        ConnectionTarget.KeyOf(GitHub(owner: "/acme/", repo: "api/")).Should().Be(ConnectionTarget.KeyOf(GitHub()));
        ConnectionTarget.KeyOf(GitLab(projectId: "/42/")).Should().Be(ConnectionTarget.KeyOf(GitLab()));
        ConnectionTarget.KeyOf(Connection("github", "c2", "Api", (ProviderSettingKeys.Owner, "acme"), (ProviderSettingKeys.Repo, "api")))
            .Should().Be(ConnectionTarget.KeyOf(GitHub()));
        ConnectionTarget.KeyOf(Connection("gitlab", "c2", "Api", (ProviderSettingKeys.ProjectId, "42"))).Should().Be(ConnectionTarget.KeyOf(GitLab()));
    }

    [Fact]
    public void KeyOf_MissingApiUrl_MeansTheDefaultServer()
    {
        ConnectionTarget.KeyOf(GitHub()).Should().Be(ConnectionTarget.KeyOf(GitHub(apiUrl: ProviderSettingKeys.DefaultApiUrl)));
        ConnectionTarget.KeyOf(GitLab()).Should().Be(ConnectionTarget.KeyOf(GitLab(apiUrl: ProviderSettingKeys.DefaultGitLabApiUrl)));
    }

    [Fact]
    public void KeyOf_OtherServerOwnerOrRepository_Differs()
    {
        var key = ConnectionTarget.KeyOf(GitHub());

        ConnectionTarget.KeyOf(GitHub(apiUrl: "https://github.example.com/api/v3")).Should().NotBe(key);
        ConnectionTarget.KeyOf(GitHub(owner: "globex")).Should().NotBe(key);
        ConnectionTarget.KeyOf(GitHub(repo: "web")).Should().NotBe(key);
    }

    [Fact]
    public void KeyOf_GitLab_UsesServerAndProjectId()
    {
        var key = ConnectionTarget.KeyOf(GitLab(apiUrl: "https://gitlab.example.com"));

        ConnectionTarget.KeyOf(GitLab(apiUrl: "https://gitlab.com")).Should().NotBe(key);
        ConnectionTarget.KeyOf(GitLab(projectId: "43", apiUrl: "https://gitlab.example.com")).Should().NotBe(key);
        ConnectionTarget.KeyOf(GitLab(apiUrl: "https://gitlab.example.com/")).Should().Be(key);
        ConnectionTarget.KeyOf(GitLab(apiUrl: "https://gitlab.example.com/api/v4")).Should().Be(key);
    }

    [Theory]
    [InlineData("https://gitlab.example.com:443")]
    [InlineData("https://GITLAB.example.com")]
    [InlineData("https://gitlab.example.com./")]
    [InlineData("http://gitlab.example.com/api/v4/")]
    public void KeyOf_GitLab_AnotherSpellingOfTheServer_IsEqual(string apiUrl) =>
        ConnectionTarget.KeyOf(GitLab(apiUrl: apiUrl)).Should().Be(ConnectionTarget.KeyOf(GitLab(apiUrl: "https://gitlab.example.com")));

    [Fact]
    public void KeyOf_GitHubEnterprise_WithAndWithoutTheApiPath_IsEqual() =>
        ConnectionTarget.KeyOf(GitHub(apiUrl: "https://github.example.com/api/v3"))
            .Should().Be(ConnectionTarget.KeyOf(GitHub(apiUrl: "https://github.example.com")));

    [Fact]
    public void KeyOf_GitLab_UnderAPathOfItsOwn_IsAnotherServer() =>
        ConnectionTarget.KeyOf(GitLab(apiUrl: "https://example.com/gitlab")).Should().NotBe(ConnectionTarget.KeyOf(GitLab(apiUrl: "https://example.com")));

    [Fact]
    public void KeyOf_AnAddressThatCannotBeRead_IsComparedAsText()
    {
        var key = ConnectionTarget.KeyOf(GitLab(apiUrl: "not a url"));

        key.Should().Be(ConnectionTarget.KeyOf(GitLab(apiUrl: "Not a URL"))).And.NotBe(ConnectionTarget.KeyOf(GitLab()));
    }

    [Fact]
    public void KeyOf_GitLab_ProjectIdWithLeadingZeros_IsTheSameProject() =>
        ConnectionTarget.KeyOf(GitLab(projectId: "042")).Should().Be(ConnectionTarget.KeyOf(GitLab(projectId: "42")));

    [Fact]
    public void KeyOf_WithoutATarget_IsNull()
    {
        ConnectionTarget.KeyOf(GitHub(owner: null)).Should().BeNull();
        ConnectionTarget.KeyOf(GitHub(repo: " ")).Should().BeNull();
        ConnectionTarget.KeyOf(GitLab(projectId: null)).Should().BeNull();
        ConnectionTarget.KeyOf(Connection("Unknown", "c1", "Api", (ProviderSettingKeys.Owner, "acme"), (ProviderSettingKeys.Repo, "api"))).Should().BeNull();
    }
}
