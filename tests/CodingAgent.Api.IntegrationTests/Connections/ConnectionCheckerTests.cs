using AwesomeAssertions;
using CodingAgent.Api.Connections;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Tests for <see cref="ConnectionChecker"/>: a project admin must control the repository, not only be able to read it; the
/// operator is told what is missing but is not refused.
/// </summary>
public class ConnectionCheckerTests
{
    private static readonly GitHubRepositoryAccess Full = new(12, "acme/api", "write", "write", "write", "read");

    private readonly GitHubFake _gitHub = new() { Access = Full };
    private readonly GitLabFake _gitLab = new();

    private sealed class GitHubFake : GitHubValidationService
    {
        public (bool, string) Works { get; set; } = (true, "✅ acme/api — permissions: read");
        public GitHubRepositoryAccess? Access { get; set; }
        public Func<Task>? Before { get; set; }
        public int Lookups { get; private set; }

        public override Task<(bool Success, string Message)> ValidateAppCredentialsAsync(
            string apiUrl, string clientId, long installationId, string privateKeyBase64, CancellationToken ct,
            string? owner = null, string? repo = null) => Task.FromResult(Works);

        public override async Task<GitHubRepositoryAccess?> FindRepositoryAccessAsync(
            string apiUrl, string clientId, long installationId, string privateKeyBase64, string owner, string repo, CancellationToken ct)
        {
            Lookups++;
            if (Before is not null)
                await Before();
            return Access;
        }
    }

    private sealed class GitLabFake : GitLabValidationService
    {
        public int? Level { get; set; } = 40;
        public bool? CanPush { get; set; } = true;
        public IReadOnlyList<string>? Scopes { get; set; } = ["api"];
        public string? AskedBranch { get; private set; }
        public string? AskedServer { get; private set; }

        public override Task<GitLabValidationResult> ValidateAsync(string apiUrl, string accessToken, string projectId, CancellationToken ct)
        {
            AskedServer = apiUrl;
            return Task.FromResult(accessToken == "bad"
                ? new GitLabValidationResult(false, null, null, "Invalid access token.")
                : new GitLabValidationResult(true, "acme/api", "Role", null, Level));
        }

        public override Task<bool?> CanPushAsync(string apiUrl, string accessToken, string projectId, string branch, CancellationToken ct)
        {
            AskedBranch = branch;
            return Task.FromResult(CanPush);
        }

        public override Task<IReadOnlyList<string>?> ScopesAsync(string apiUrl, string accessToken, CancellationToken ct) => Task.FromResult(Scopes);
    }

    private Task<UiProviderCheck> CheckAsync(ProviderConfig connection, bool mustProveAccess = true, TimeSpan? limit = null) =>
        new ConnectionChecker(_gitHub, _gitLab, limit).CheckAsync(connection, mustProveAccess, CancellationToken.None);

    private static ProviderConfig GitHub(
        ProviderKind kind = ProviderKind.Repository, RepositoryRole role = RepositoryRole.Work, string? owner = "acme") => new()
        {
            Kind = kind,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "Api",
            RepositoryRole = role,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.InstallationId] = "12",
                [ProviderSettingKeys.PrivateKeyBase64] = "key",
                [ProviderSettingKeys.Owner] = owner ?? "",
                [ProviderSettingKeys.Repo] = "api",
            },
        };

    private static ProviderConfig GitLab(
        ProviderKind kind = ProviderKind.Repository, RepositoryRole role = RepositoryRole.Work, string token = "token", string? branch = null)
    {
        var settings = new Dictionary<string, string> { [ProviderSettingKeys.AccessToken] = token, [ProviderSettingKeys.ProjectId] = "42" };
        if (branch is not null)
            settings[ProviderSettingKeys.BaseBranch] = branch;
        return new() { Kind = kind, ProviderType = ProviderTypes.GitLab, DisplayName = "Api", RepositoryRole = role, Settings = settings };
    }

    [Theory]
    [InlineData(ProviderKind.Repository, RepositoryRole.Work)]
    [InlineData(ProviderKind.Repository, RepositoryRole.Brain)]
    [InlineData(ProviderKind.Issue, RepositoryRole.Work)]
    [InlineData(ProviderKind.Pipeline, RepositoryRole.Work)]
    public async Task GitHub_WithTheRights_Passes(ProviderKind kind, RepositoryRole role) =>
        (await CheckAsync(GitHub(kind, role))).Should().Be(new UiProviderCheck(true, "✅ acme/api — permissions: read"));

    [Fact]
    public async Task GitHub_APublicRepositoryWithoutTheApp_IsRefused()
    {
        _gitHub.Access = null;

        (await CheckAsync(GitHub())).Should().Be(new UiProviderCheck(false, "The GitHub App is not installed on acme/api."));
    }

    [Fact]
    public async Task GitHub_AnotherInstallationThanTheEnteredOne_IsRefused()
    {
        _gitHub.Access = Full with { InstallationId = 13 };

        (await CheckAsync(GitHub())).Should().Be(new UiProviderCheck(false, "The GitHub App is not installed on acme/api."));
    }

    [Fact]
    public async Task GitHub_TheOldNameOfARenamedRepository_IsRefused()
    {
        _gitHub.Access = Full with { FullName = "acme/shop" };

        (await CheckAsync(GitHub())).Message.Should().Be("The repository acme/api is now called acme/shop. Enter the new name.");
        _gitHub.Access = Full with { FullName = "Acme/API" };
        (await CheckAsync(GitHub())).Success.Should().BeTrue("GitHub ignores case");
    }

    [Theory]
    [InlineData(ProviderKind.Repository, RepositoryRole.Work, "The GitHub App has no write access to contents, no write access to pull requests, no read access to actions.")]
    [InlineData(ProviderKind.Repository, RepositoryRole.Brain, "The GitHub App has no write access to contents, no write access to pull requests, no read access to actions.")]
    [InlineData(ProviderKind.Issue, RepositoryRole.Work, "The GitHub App has no write access to issues.")]
    [InlineData(ProviderKind.Pipeline, RepositoryRole.Work, "The GitHub App has no read access to actions.")]
    public async Task GitHub_AReadOnlyInstallation_IsRefusedWithWhatIsMissing(ProviderKind kind, RepositoryRole role, string expected)
    {
        _gitHub.Access = new(12, "acme/api", Contents: "read", PullRequests: null, Issues: "read", Actions: null);

        (await CheckAsync(GitHub(kind, role))).Should().Be(new UiProviderCheck(false, expected));
    }

    [Fact]
    public async Task GitHub_CredentialsThatDoNotWork_AreRefusedWithTheirReason()
    {
        _gitHub.Works = (false, "Invalid private key: could not decode from base64");

        (await CheckAsync(GitHub())).Should().Be(new UiProviderCheck(false, "Invalid private key: could not decode from base64"));
        _gitHub.Lookups.Should().Be(0);
    }

    [Fact]
    public async Task GitHub_WithoutARepository_ChecksOnlyTheCredentials()
    {
        (await CheckAsync(GitHub(owner: null))).Success.Should().BeTrue();

        _gitHub.Lookups.Should().Be(0);
    }

    [Theory]
    [InlineData(ProviderKind.Repository, 30, true)]
    [InlineData(ProviderKind.Repository, 20, false)]
    [InlineData(ProviderKind.Issue, 20, true)]
    [InlineData(ProviderKind.Issue, 10, false)]
    [InlineData(ProviderKind.Pipeline, 20, true)]
    [InlineData(ProviderKind.Pipeline, null, false)]
    public async Task GitLab_NeedsARolePerKind(ProviderKind kind, int? level, bool passes)
    {
        _gitLab.Level = level;

        var check = await CheckAsync(GitLab(kind));

        check.Success.Should().Be(passes);
        if (!passes)
            check.Message.Should().Be($"The token needs at least the role {(kind == ProviderKind.Repository ? "Developer" : "Reporter")} in acme/api.");
    }

    [Theory]
    [InlineData(null, "main")]
    [InlineData("knowledge", "knowledge")]
    public async Task GitLab_ABrain_MustBeAbleToPushToItsBaseBranch(string? branch, string asked)
    {
        (await CheckAsync(GitLab(role: RepositoryRole.Brain, branch: branch))).Success.Should().BeTrue();
        _gitLab.AskedBranch.Should().Be(asked);

        _gitLab.CanPush = false;
        (await CheckAsync(GitLab(role: RepositoryRole.Brain, branch: branch)))
            .Should().Be(new UiProviderCheck(false, $"The token cannot push to the branch {asked} of this project."));

        _gitLab.CanPush = null;
        (await CheckAsync(GitLab(role: RepositoryRole.Brain, branch: branch)))
            .Should().Be(new UiProviderCheck(false, $"The branch {asked} does not exist in this project."));
    }

    [Theory]
    [InlineData(ProviderKind.Repository, "api", null)]
    [InlineData(ProviderKind.Repository, "read_api,write_repository", "The token needs the scope api.")]
    [InlineData(ProviderKind.Issue, "read_api", "The token needs the scope api.")]
    [InlineData(ProviderKind.Pipeline, "read_api", null)]
    [InlineData(ProviderKind.Pipeline, "api", null)]
    [InlineData(ProviderKind.Pipeline, "read_repository", "The token needs the scope read_api.")]
    [InlineData(ProviderKind.Repository, null, null)] // an older GitLab does not tell
    public async Task GitLab_NeedsAScopePerKind(ProviderKind kind, string? scopes, string? missing)
    {
        _gitLab.Scopes = scopes?.Split(',');

        var check = await CheckAsync(GitLab(kind));

        check.Success.Should().Be(missing is null);
        if (missing is not null)
            check.Message.Should().Be(missing);
    }

    [Fact]
    public async Task GitLab_AWorkRepository_IsNotAskedForItsBranch()
    {
        _gitLab.CanPush = false;

        (await CheckAsync(GitLab())).Success.Should().BeTrue("a run pushes its own branch there");
    }

    [Fact]
    public async Task GitLab_ABadToken_IsRefused_AndAMissingAddressIsThePublicServer()
    {
        (await CheckAsync(GitLab(token: "bad"))).Should().Be(new UiProviderCheck(false, "Invalid access token."));
        _gitLab.AskedServer.Should().Be("https://gitlab.com");
    }

    [Fact]
    public async Task TheOperator_IsToldWhatIsMissing_ButNotRefused()
    {
        _gitHub.Access = null;
        _gitLab.Level = null;

        (await CheckAsync(GitHub(), mustProveAccess: false)).Should().Be(
            new UiProviderCheck(true, "✅ acme/api — permissions: read. Note: The GitHub App is not installed on acme/api."));
        (await CheckAsync(GitLab(), mustProveAccess: false)).Should().Be(
            new UiProviderCheck(true, "Connected to acme/api (access: Role). Note: The token needs at least the role Developer in acme/api."));
        (await CheckAsync(GitLab(token: "bad"), mustProveAccess: false)).Success.Should().BeFalse();
    }

    [Fact]
    public async Task ALookupThatFails_ProvesNothing()
    {
        _gitHub.Before = () => throw new HttpRequestException("connection reset");

        (await CheckAsync(GitHub())).Should().Be(
            new UiProviderCheck(false, "The access rights could not be read: connection reset"));
        (await CheckAsync(GitHub(), mustProveAccess: false)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task AServerThatDoesNotAnswer_EndsTheCheck()
    {
        _gitHub.Before = () => Task.Delay(Timeout.Infinite);

        (await CheckAsync(GitHub(), limit: TimeSpan.FromMilliseconds(50)))
            .Should().Be(new UiProviderCheck(false, "The server did not answer in time."));
    }

    [Fact]
    public async Task ACancelledRequest_IsNotATimeout()
    {
        _gitHub.Before = () => Task.Delay(Timeout.Infinite);
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var act = () => new ConnectionChecker(_gitHub, _gitLab).CheckAsync(GitHub(), mustProveAccess: true, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
