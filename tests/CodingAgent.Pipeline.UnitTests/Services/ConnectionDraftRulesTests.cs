using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="ConnectionDraftRules"/>: the input limits, and what may change without the credentials.</summary>
public class ConnectionDraftRulesTests
{
    private const string AnyMask = "****";

    private static Dictionary<string, string> GitHubSettings(params (string Key, string? Value)[] changes) => With(new()
    {
        [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
        [ProviderSettingKeys.ClientId] = "Iv1.abc",
        [ProviderSettingKeys.InstallationId] = "12",
        [ProviderSettingKeys.PrivateKeyBase64] = "a2V5",
        [ProviderSettingKeys.Owner] = "acme",
        [ProviderSettingKeys.Repo] = "api",
    }, changes);

    private static Dictionary<string, string> GitLabSettings(params (string Key, string? Value)[] changes) => With(new()
    {
        [ProviderSettingKeys.ApiUrl] = "https://gitlab.com",
        [ProviderSettingKeys.AccessToken] = "token",
        [ProviderSettingKeys.ProjectId] = "12",
    }, changes);

    private static Dictionary<string, string> With(Dictionary<string, string> settings, (string Key, string? Value)[] changes)
    {
        foreach (var (key, value) in changes)
            settings[key] = value!;
        return settings;
    }

    private static ProviderConfig Draft(
        Dictionary<string, string>? settings = null, string type = ProviderTypes.GitHub, ProviderKind kind = ProviderKind.Repository,
        string name = "Api", RepositoryRole role = RepositoryRole.Work) => new()
        {
            Kind = kind,
            ProviderType = type,
            DisplayName = name,
            RepositoryRole = role,
            Settings = settings ?? (type == ProviderTypes.GitLab ? GitLabSettings() : GitHubSettings()),
        };

    [Theory]
    [InlineData(ProviderTypes.GitHub, ProviderKind.Repository, RepositoryRole.Work)]
    [InlineData(ProviderTypes.GitHub, ProviderKind.Repository, RepositoryRole.Brain)]
    [InlineData(ProviderTypes.GitHub, ProviderKind.Issue, RepositoryRole.Work)]
    [InlineData(ProviderTypes.GitLab, ProviderKind.Pipeline, RepositoryRole.Work)]
    public void ACompleteDraft_Passes(string type, ProviderKind kind, RepositoryRole role) =>
        ConnectionDraftRules.Validate(Draft(type: type, kind: kind, role: role)).Should().BeNull();

    [Theory]
    [InlineData("KiroCli", ProviderKind.Repository, "This provider type is not supported.")]
    [InlineData("github", ProviderKind.Repository, "This provider type is not supported.")]
    [InlineData("GitHub", ProviderKind.Agent, "There is no GitHub connection of this kind.")]
    [InlineData("GitHub", (ProviderKind)99, "There is no GitHub connection of this kind.")]
    public void AnUnknownTypeOrKind_IsRefused(string type, ProviderKind kind, string expected) =>
        ConnectionDraftRules.Validate(Draft(GitHubSettings(), type, kind)).Should().Be(expected);

    [Fact]
    public void ARole_IsOnlyForRepositories()
    {
        ConnectionDraftRules.Validate(Draft(kind: ProviderKind.Issue, role: RepositoryRole.Brain))
            .Should().Be("Only a repository can be a brain.");
        ConnectionDraftRules.Validate(Draft(role: (RepositoryRole)7)).Should().Be("There is no GitHub connection of this kind.");
    }

    [Fact]
    public void TheName_HasUpTo128CharactersAndNoControlCharacters()
    {
        const string limit = "Display Name can have at most 128 characters and no control characters.";

        ConnectionDraftRules.Validate(Draft(name: new string('n', 128))).Should().BeNull();
        ConnectionDraftRules.Validate(Draft(name: new string('n', 129))).Should().Be(limit);
        ConnectionDraftRules.Validate(Draft(name: "a\nb")).Should().Be(limit);
        ConnectionDraftRules.Validate(Draft(name: "  ")).Should().Be("Display Name is required.");
        ConnectionDraftRules.Validate(Draft(name: null!)).Should().Be("Display Name is required.");
    }

    [Fact]
    public void NullSettings_AreRefused()
    {
        var draft = new ProviderConfig { Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = "Api", Settings = null! };

        ConnectionDraftRules.Validate(draft).Should().Be("The connection has no settings.");
    }

    [Theory]
    [InlineData(ProviderSettingKeys.ApiUrl, null, "API URL is required.")]
    [InlineData(ProviderSettingKeys.Owner, null, "Owner is required.")]
    [InlineData(ProviderSettingKeys.ClientId, "", "Client ID is required.")]
    [InlineData(ProviderSettingKeys.PrivateKeyBase64, " ", "Private Key is required.")]
    [InlineData(ProviderSettingKeys.Token, "x", "GitHub connections have no setting \"token\".")]
    [InlineData(ProviderSettingKeys.ProjectId, "1", "GitHub connections have no setting \"projectId\".")]
    [InlineData(ProviderSettingKeys.ClientId, "a\tb", "Client ID contains characters that are not allowed.")]
    [InlineData(ProviderSettingKeys.Owner, "acme/other", "Owner can only have letters, digits, '-', '_' and '.'.")]
    [InlineData(ProviderSettingKeys.Owner, "ácme", "Owner can only have letters, digits, '-', '_' and '.'.")]
    [InlineData(ProviderSettingKeys.Repo, "..", "Repository can only have letters, digits, '-', '_' and '.'.")]
    [InlineData(ProviderSettingKeys.Repo, ".", "Repository can only have letters, digits, '-', '_' and '.'.")]
    [InlineData(ProviderSettingKeys.Repo, "api?x=1", "Repository can only have letters, digits, '-', '_' and '.'.")]
    [InlineData(ProviderSettingKeys.InstallationId, "12a", "Installation ID must be a number.")]
    [InlineData(ProviderSettingKeys.InstallationId, "-12", "Installation ID must be a number.")]
    [InlineData(ProviderSettingKeys.InstallationId, "99999999999999999999", "Installation ID must be a number.")]
    [InlineData(ProviderSettingKeys.BaseBranch, "a b", "Base Branch cannot contain spaces or start with '-'.")]
    [InlineData(ProviderSettingKeys.BaseBranch, "--force", "Base Branch cannot contain spaces or start with '-'.")]
    public void AGitHubSettingOutsideItsForm_IsRefused(string key, string? value, string expected) =>
        ConnectionDraftRules.Validate(Draft(GitHubSettings((key, value)))).Should().Be(expected);

    [Theory]
    [InlineData(ProviderSettingKeys.AccessToken, "", "Access Token is required.")]
    [InlineData(ProviderSettingKeys.ProjectId, "acme/api", "Project ID must be a number.")]
    [InlineData(ProviderSettingKeys.ProjectId, "", "Project ID is required.")]
    [InlineData(ProviderSettingKeys.Owner, "acme", "GitLab connections have no setting \"owner\".")]
    public void AGitLabSettingOutsideItsForm_IsRefused(string key, string value, string expected) =>
        ConnectionDraftRules.Validate(Draft(GitLabSettings((key, value)), ProviderTypes.GitLab)).Should().Be(expected);

    [Theory]
    [InlineData(ProviderSettingKeys.ApiUrl, 2048, "API URL can have at most 2048 characters.")]
    [InlineData(ProviderSettingKeys.PrivateKeyBase64, 16384, "Private Key can have at most 16384 characters.")]
    [InlineData(ProviderSettingKeys.ClientId, 255, "Client ID can have at most 255 characters.")]
    [InlineData(ProviderSettingKeys.BaseBranch, 255, "Base Branch can have at most 255 characters.")]
    public void EachSetting_HasALongestLength(string key, int max, string expected)
    {
        ConnectionDraftRules.Validate(Draft(GitHubSettings((key, new string('a', max))))).Should().BeNull();
        ConnectionDraftRules.Validate(Draft(GitHubSettings((key, new string('a', max + 1))))).Should().Be(expected);
    }

    [Fact]
    public void RepositorySettingsOnAConnection_AreRefusedForEveryKind()
    {
        const string expected = "Agent labels, secrets, setup steps, steering and the commit blacklist are set on the repository.";
        ProviderConfig With(IReadOnlyList<string>? labels = null, Dictionary<string, string>? secrets = null, string? steering = null) => new()
        {
            Kind = ProviderKind.Issue,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "Api",
            Settings = GitHubSettings(),
            RequiredLabels = labels,
            Secrets = secrets,
            SteeringContent = steering,
        };

        ConnectionDraftRules.Validate(With(labels: ["dotnet"])).Should().Be(expected);
        ConnectionDraftRules.Validate(With(secrets: new() { ["A"] = "b" })).Should().Be(expected);
        ConnectionDraftRules.Validate(With(steering: "text")).Should().Be(expected);
        ConnectionDraftRules.Validate(With(labels: [], secrets: [])).Should().BeNull();
    }

    [Fact]
    public void ADraftThatOnlyListsRepositories_NeedsNoNameAndNoRepository()
    {
        var settings = GitHubSettings();
        settings.Remove(ProviderSettingKeys.Owner);
        settings.Remove(ProviderSettingKeys.Repo);
        var draft = Draft(settings, name: "");

        ConnectionDraftRules.Validate(draft, namesRepository: false).Should().BeNull();
        ConnectionDraftRules.Validate(draft).Should().NotBeNull();

        settings[ProviderSettingKeys.InstallationId] = "x";
        ConnectionDraftRules.Validate(draft, namesRepository: false).Should().Be("Installation ID must be a number.");
    }

    /// <summary>A JSON body can hold a null for any setting, and storing trims all of them, also those a list does not need.</summary>
    [Theory]
    [InlineData(ProviderSettingKeys.Owner, "Owner is required.")]
    [InlineData(ProviderSettingKeys.Repo, "Repository is required.")]
    [InlineData(ProviderSettingKeys.BaseBranch, "Base Branch is required.")]
    public void ANullSetting_IsRefused_AlsoWhenTheDraftOnlyListsRepositories(string key, string expected)
    {
        var settings = GitHubSettings();
        settings[key] = null!;

        ConnectionDraftRules.Validate(Draft(settings), namesRepository: false).Should().Be(expected);
        ConnectionDraftRules.Validate(Draft(settings)).Should().Be(expected);
    }

    [Fact]
    public void ToStore_WritesOneSpelling()
    {
        var stored = ConnectionDraftRules.ToStore(Draft(
            GitLabSettings((ProviderSettingKeys.ApiUrl, " https://GitLab.com:443/api/v4/ "), (ProviderSettingKeys.ProjectId, " 012 "),
                (ProviderSettingKeys.AccessToken, " token ")),
            ProviderTypes.GitLab, name: " Api "));

        stored.DisplayName.Should().Be("Api");
        stored.Settings.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = "https://gitlab.com",
            [ProviderSettingKeys.AccessToken] = "token",
            [ProviderSettingKeys.ProjectId] = "12",
            [ProviderSettingKeys.BaseBranch] = "main",
        });
    }

    [Fact]
    public void ToStore_ATracker_GetsNoBaseBranch() =>
        ConnectionDraftRules.ToStore(Draft(kind: ProviderKind.Issue)).Settings.Should().NotContainKey(ProviderSettingKeys.BaseBranch);

    [Fact]
    public void ToStore_KeepsWhoItIs()
    {
        var draft = Draft(role: RepositoryRole.Brain).WithOwner("p1");

        var stored = ConnectionDraftRules.ToStore(draft);

        (stored.Id, stored.Kind, stored.ProviderType, stored.RepositoryRole, stored.OwnerProjectId)
            .Should().Be((draft.Id, draft.Kind, draft.ProviderType, RepositoryRole.Brain, "p1"));
    }

    [Fact]
    public void AnotherSpellingOfTheSameValues_ChangesNothing()
    {
        var stored = Draft(GitLabSettings((ProviderSettingKeys.ApiUrl, "https://gitlab.com/api/v4/"), (ProviderSettingKeys.ProjectId, "012")),
            ProviderTypes.GitLab);
        var draft = Draft(GitLabSettings((ProviderSettingKeys.ApiUrl, "https://GitLab.com:443")), ProviderTypes.GitLab, name: "Another name");

        ConnectionDraftRules.ChangesOnlyFreeFields(draft, stored).Should().BeTrue();
    }

    [Theory]
    [InlineData(ProviderSettingKeys.Owner, "other")]
    [InlineData(ProviderSettingKeys.Repo, "other")]
    [InlineData(ProviderSettingKeys.InstallationId, "13")]
    [InlineData(ProviderSettingKeys.ClientId, "Iv1.other")]
    [InlineData(ProviderSettingKeys.PrivateKeyBase64, "b3RoZXI=")]
    [InlineData(ProviderSettingKeys.ApiUrl, "https://github.example.com/api/v3")]
    public void AnotherRepositoryServerOrCredential_IsAChange(string key, string value) =>
        ConnectionDraftRules.ChangesOnlyFreeFields(Draft(GitHubSettings((key, value))), Draft()).Should().BeFalse();

    [Theory]
    [InlineData(ProviderKind.Repository, RepositoryRole.Work, true)]
    [InlineData(ProviderKind.Repository, RepositoryRole.Brain, false)]
    public void TheBaseBranch_IsFreeForARepositoryButNotForABrain(ProviderKind kind, RepositoryRole role, bool expected) =>
        ConnectionDraftRules.ChangesOnlyFreeFields(
                Draft(GitHubSettings((ProviderSettingKeys.BaseBranch, "develop")), kind: kind, role: role), Draft(kind: kind, role: role))
            .Should().Be(expected);

    [Fact]
    public void AnotherKindRoleOrProvider_IsAChange()
    {
        ConnectionDraftRules.ChangesOnlyFreeFields(Draft(kind: ProviderKind.Issue), Draft()).Should().BeFalse();
        ConnectionDraftRules.ChangesOnlyFreeFields(Draft(role: RepositoryRole.Brain), Draft()).Should().BeFalse();
        ConnectionDraftRules.ChangesOnlyFreeFields(Draft(type: ProviderTypes.GitLab), Draft()).Should().BeFalse();
    }

    [Fact]
    public void AMaskLeftInTheDraft_IsAChange() =>
        ConnectionDraftRules.ChangesOnlyFreeFields(Draft(GitHubSettings((ProviderSettingKeys.PrivateKeyBase64, AnyMask))), Draft())
            .Should().BeFalse("the caller restores the mask first");
}
