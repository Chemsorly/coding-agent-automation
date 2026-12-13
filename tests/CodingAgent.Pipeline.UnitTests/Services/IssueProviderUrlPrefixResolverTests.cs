using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="IssueProviderUrlPrefixResolver"/>, which derives the web issue-URL
/// prefix used to route cross-tracker URL dependencies to the tracker that owns them.
///
/// Key behaviors under test:
/// — default github.com API URL yields "https://github.com/{owner}/{repo}/issues/"
/// — default gitlab.com API URL (unset or explicit) with a namespace-path project id yields
///   "https://gitlab.com/{path}/-/issues/"
/// — non-default API URLs (GitHub Enterprise, self-hosted GitLab) yield no prefix
/// — numeric GitLab project ids yield no prefix
/// — settings are read defensively (settings-less configs yield no prefix, never throw)
/// </summary>
public sealed class IssueProviderUrlPrefixResolverTests
{
    private static ProviderConfig GitHubConfig(
        string? apiUrl = ProviderSettingKeys.DefaultApiUrl,
        string? owner = "acme",
        string? repo = "api",
        string providerType = ProviderTypes.GitHub) => new()
        {
            Id = "github-config",
            DisplayName = "GitHub config",
            Kind = ProviderKind.Issue,
            ProviderType = providerType,
            Settings = BuildSettings(
                (ProviderSettingKeys.ApiUrl, apiUrl),
                (ProviderSettingKeys.Owner, owner),
                (ProviderSettingKeys.Repo, repo)),
        };

    private static ProviderConfig GitLabConfig(
        string? apiUrl = null,
        string? projectId = "group/sub/project",
        string providerType = ProviderTypes.GitLab) => new()
        {
            Id = "gitlab-config",
            DisplayName = "GitLab config",
            Kind = ProviderKind.Issue,
            ProviderType = providerType,
            Settings = BuildSettings(
                (ProviderSettingKeys.ApiUrl, apiUrl),
                (ProviderSettingKeys.ProjectId, projectId)),
        };

    private static Dictionary<string, string> BuildSettings(
        params (string Key, string? Value)[] entries)
    {
        var settings = new Dictionary<string, string>();
        foreach (var (key, value) in entries)
        {
            if (value is not null)
                settings[key] = value;
        }
        return settings;
    }

    [Fact]
    public void Resolve_DefaultGitHubConfig_ReturnsGitHubIssuePrefix()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitHubConfig());

        prefix.Should().Be("https://github.com/acme/api/issues/");
    }

    [Fact]
    public void Resolve_DefaultGitLabNamespacePathConfig_ReturnsGitLabIssuePrefix()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitLabConfig());

        prefix.Should().Be("https://gitlab.com/group/sub/project/-/issues/");
    }

    [Fact]
    public void Resolve_ExplicitDefaultGitLabApiUrl_ReturnsGitLabIssuePrefix()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(
            GitLabConfig(apiUrl: ProviderSettingKeys.DefaultGitLabApiUrl));

        prefix.Should().Be("https://gitlab.com/group/sub/project/-/issues/");
    }

    [Fact]
    public void Resolve_GitHubConfigWithNonDefaultApiUrl_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(
            GitHubConfig(apiUrl: "https://github.example.com/api/v3"));

        prefix.Should().BeNull(
            because: "a github.com URL must never be routed to a GitHub Enterprise provider");
    }

    [Fact]
    public void Resolve_GitLabConfigWithNumericProjectId_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitLabConfig(projectId: "12345"));

        prefix.Should().BeNull(
            because: "a numeric project id cannot be turned into the namespace path a URL uses");
    }

    [Theory]
    [InlineData("https://api.github.com/")]
    [InlineData("HTTPS://API.GITHUB.COM")]
    public void Resolve_GitHubApiUrlVariants_NormalisesToTheDefaultPrefix(string apiUrl)
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitHubConfig(apiUrl: apiUrl));

        prefix.Should().Be("https://github.com/acme/api/issues/");
    }

    [Fact]
    public void Resolve_ProviderTypeComparison_IsCaseInsensitive()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitHubConfig(providerType: "github"));

        prefix.Should().Be("https://github.com/acme/api/issues/");
    }

    [Fact]
    public void Resolve_GitHubConfigWithTrailingSlashInOwnerOrRepo_TrimsTheSeparators()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(
            GitHubConfig(owner: "acme/", repo: "/api"));

        prefix.Should().Be("https://github.com/acme/api/issues/");
    }

    [Fact]
    public void Resolve_GitLabConfigWithNonDefaultApiUrl_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(
            GitLabConfig(apiUrl: "https://gitlab.example.com"));

        prefix.Should().BeNull(
            because: "a gitlab.com URL must never be routed to a self-hosted GitLab provider");
    }

    [Fact]
    public void Resolve_GitHubConfigWithoutOwner_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitHubConfig(owner: null));

        prefix.Should().BeNull();
    }

    [Fact]
    public void Resolve_GitHubConfigWithoutRepo_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitHubConfig(repo: null));

        prefix.Should().BeNull();
    }

    [Fact]
    public void Resolve_GitHubConfigWithBlankOwner_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitHubConfig(owner: "   "));

        prefix.Should().BeNull();
    }

    [Fact]
    public void Resolve_GitLabConfigWithBlankProjectId_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitLabConfig(projectId: "///"));

        prefix.Should().BeNull();
    }

    [Fact]
    public void Resolve_GitLabConfigWithoutProjectId_ReturnsNull()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitLabConfig(projectId: null));

        prefix.Should().BeNull();
    }

    [Fact]
    public void Resolve_GitLabConfigWithTrailingSlashInProjectId_TrimsTheSeparators()
    {
        var prefix = IssueProviderUrlPrefixResolver.Resolve(GitLabConfig(projectId: "/group/sub/project/"));

        prefix.Should().Be("https://gitlab.com/group/sub/project/-/issues/");
    }

    [Fact]
    public void Resolve_SettingsLessConfig_ReturnsNullWithoutThrowing()
    {
        // E2E and snapshot provider configs carry no settings. Reconciliation must not throw.
        var config = new ProviderConfig
        {
            Id = "settings-less",
            DisplayName = "Settings-less",
            Kind = ProviderKind.Issue,
            ProviderType = ProviderTypes.GitHub,
        };

        var prefix = IssueProviderUrlPrefixResolver.Resolve(config);

        prefix.Should().BeNull();
    }

    [Fact]
    public void Resolve_NonGitHostProviderType_ReturnsNull()
    {
        var config = new ProviderConfig
        {
            Id = "other",
            DisplayName = "Other",
            Kind = ProviderKind.Issue,
            ProviderType = "SomethingElse",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = ProviderSettingKeys.DefaultApiUrl,
            },
        };

        IssueProviderUrlPrefixResolver.Resolve(config).Should().BeNull();
    }
}
