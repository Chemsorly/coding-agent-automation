using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Connections;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Spec 062 DD4: a project admin manages the connections their project owns, and reaches no others.</summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ProjectConnectionRouteTests(ConnectionsApiFactory api)
{
    private const string Mask = "****";
    private const string NewKey = "entered-key";

    private static string Path(string project, string rest = "") => $"/projects/{project}/connections{rest}";

    private static ProviderConfig Draft(
        string repo, ProviderKind kind = ProviderKind.Repository, RepositoryRole role = RepositoryRole.Work, string key = NewKey,
        string name = "Shop code", string? apiUrl = null, string? branch = null)
    {
        var settings = ConnectionsApiFactory.GitHubSettings(repo, key);
        if (apiUrl is not null)
            settings[ProviderSettingKeys.ApiUrl] = apiUrl;
        if (branch is not null)
            settings[ProviderSettingKeys.BaseBranch] = branch;
        return new() { Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = name, RepositoryRole = role, Settings = settings };
    }

    /// <summary>The form of a stored connection as the page got it, with changes: every credential is the mask.</summary>
    private static ProviderConfig Masked(ProviderConfig stored, string? name = null, params (string Key, string Value)[] changes)
    {
        var settings = new Dictionary<string, string>(stored.Settings) { [ProviderSettingKeys.PrivateKeyBase64] = Mask };
        foreach (var (key, value) in changes)
            settings[key] = value;
        return new()
        {
            Id = stored.Id, Kind = stored.Kind, ProviderType = stored.ProviderType, RepositoryRole = stored.RepositoryRole,
            DisplayName = name ?? stored.DisplayName, Settings = settings
        };
    }

    private static string RepoOf(ProviderConfig connection) => connection.Settings[ProviderSettingKeys.Repo];

    private static string NewRepo() => $"repo-{Guid.NewGuid():N}";

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(PipelineJsonOptions.Default))!;
    }

    private async Task<UiProjectConnections> PageAsync(string project, HttpClient? client = null) =>
        await ReadAsync<UiProjectConnections>(await (client ?? api.ProjectAdmin(project)).GetAsync($"/api/ui/settings{Path(project)}"));

    private static async Task ShouldRefuseAsync(HttpResponseMessage response, string expected)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be(expected);
    }

    /// <summary>Every route of the connections of a project, called on <paramref name="connection"/> with valid input.</summary>
    private static async Task<Dictionary<string, HttpStatusCode>> CallAllAsync(HttpClient client, string project, ProviderConfig connection) => new()
    {
        ["list"] = (await client.GetAsync($"/api/ui/settings{Path(project)}")).StatusCode,
        ["add"] = (await client.PostAsync(Path(project), Draft(NewRepo()))).StatusCode,
        ["change"] = (await client.PutAsync(Path(project, $"/{connection.Id}"), Masked(connection, "Renamed"))).StatusCode,
        ["check"] = (await client.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(connection.Id, Masked(connection)))).StatusCode,
        ["repositories"] = (await client.PostAsync(Path(project, "/repositories"), Draft("any"))).StatusCode,
        ["agent-labels"] = (await client.PostAsync(Path(project, $"/{connection.Id}/agent-labels"), new { })).StatusCode,
        ["delete"] = (await client.DeleteAsync($"/api/ui/settings{Path(project, $"/{connection.Id}")}")).StatusCode,
    };

    private void TrackersTakeLabels()
    {
        var tracker = new Mock<IIssueProvider>();
        tracker.Setup(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        api.Providers.Setup(p => p.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(tracker.Object);
    }

    // ── Who ─────────────────────────────────────────────────────────────

    public static TheoryData<string, HttpStatusCode> Roles => new()
    {
        { "global admin", HttpStatusCode.OK },
        { "project admin", HttpStatusCode.OK },
        { "admin of another project", HttpStatusCode.NotFound },
        { "project operator", HttpStatusCode.Forbidden },
        { "project reader", HttpStatusCode.Forbidden },
        { "global operator", HttpStatusCode.Forbidden },
        { "global reader", HttpStatusCode.Forbidden },
    };

    [Theory]
    [MemberData(nameof(Roles))]
    [IdorCase("GET /api/ui/settings/projects/{projectId}/connections")]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/connections")]
    [IdorCase("PUT /api/ui/settings/projects/{projectId}/connections/{connectionId}")]
    [IdorCase("DELETE /api/ui/settings/projects/{projectId}/connections/{connectionId}")]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/connections/check")]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/connections/repositories")]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/connections/{connectionId}/agent-labels")]
    public async Task EveryRoute_IsForTheAdminsOfItsProject(string role, HttpStatusCode expected)
    {
        TrackersTakeLabels();
        var project = await api.ProjectAsync();
        var tracker = await api.ConnectionAsync(ProviderKind.Issue, project);
        var client = role switch
        {
            "global admin" => api.Admin,
            "project admin" => api.ProjectAdmin(project),
            "admin of another project" => api.ProjectAdmin(await api.ProjectAsync()),
            "project operator" => api.ClientFor(TestUserTokens.Scoped(project, AccessRole.Operator)),
            "project reader" => api.ClientFor(TestUserTokens.Scoped(project, AccessRole.ReadOnly)),
            "global operator" => api.ClientFor(TestUserTokens.Global(AccessRole.Operator)),
            _ => api.ClientFor(TestUserTokens.Global(AccessRole.ReadOnly)),
        };

        var answers = await CallAllAsync(client, project, tracker);

        answers.Should().OnlyContain(a => a.Value == expected, string.Join(", ", answers));
        (await api.StoredAsync(tracker.Id) is null).Should().Be(expected == HttpStatusCode.OK, "the last call deletes it");
    }

    [Theory]
    [InlineData("another project")]
    [InlineData("global")]
    [InlineData("unknown")]
    public async Task AConnectionTheProjectDoesNotOwn_DoesNotExist(string whose)
    {
        TrackersTakeLabels();
        var project = await api.ProjectAsync();
        var foreign = whose == "unknown"
            ? Masked(await api.ConnectionAsync(ProviderKind.Issue, project)).WithOwner(project)
            : await api.ConnectionAsync(ProviderKind.Issue, whose == "global" ? null : await api.ProjectAsync());
        if (whose == "unknown")
            await api.Store.DeleteProviderConfigAsync(foreign.Id, foreign.Kind, default);

        foreach (var client in new[] { api.ProjectAdmin(project), api.Admin })
        {
            var answers = await CallAllAsync(client, project, foreign);
            answers.Where(a => a.Key is "change" or "check" or "agent-labels" or "delete")
                .Should().OnlyContain(a => a.Value == HttpStatusCode.NotFound, string.Join(", ", answers));
        }

        api.LinesWith(project).Count(l => l == $"Connection request refused: \"foreign connection\" by \"tester\", project \"{project}\"")
            .Should().Be(whose == "unknown" ? 0 : 8);
        if (whose != "unknown")
            (await api.StoredAsync(foreign.Id))!.DisplayName.Should().Be(foreign.DisplayName);
    }

    [Fact]
    public async Task ADeletedProject_HasNoRoutes_AlsoForARoleThatOutlivedIt()
    {
        var project = Guid.NewGuid().ToString();

        var answers = await CallAllAsync(api.ProjectAdmin(project), project, await api.ConnectionAsync(ProviderKind.Issue));

        answers.Should().OnlyContain(a => a.Value == HttpStatusCode.NotFound, string.Join(", ", answers));
    }

    // ── List ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheList_ShowsTheProjectsConnections_AndOfOthersOnlyTheNamesOfGlobalBrains()
    {
        var project = await api.ProjectAsync();
        var other = await api.ProjectAsync("Payments");
        var repo = await api.ConnectionAsync(ProviderKind.Repository, project, name: "A code");
        var spare = await api.ConnectionAsync(ProviderKind.Pipeline, project, name: "B unused");
        var globalBrain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain, name: "Knowledge");
        var foreign = await api.ConnectionAsync(ProviderKind.Repository, other, RepositoryRole.Brain, name: "Payments brain");
        var globalRepo = await api.ConnectionAsync(ProviderKind.Repository, name: "Global code");
        var epics = await api.ConnectionAsync(ProviderKind.Issue, name: "Roadmap");
        var template = await api.TemplateAsync(project, repo, brain: globalBrain.Id);
        await api.Store.SaveProjectAsync((await api.Store.GetProjectByIdAsync(project, default))! with { EpicIssueProviderId = epics.Id }, default);
        var gate = new QualityGateConfiguration { Id = Guid.NewGuid().ToString(), DisplayName = "Gate name", MatchLabels = ["zz-gate", "zz-shared"], TestCommand = "hidden-command" };
        var off = new QualityGateConfiguration { Id = Guid.NewGuid().ToString(), DisplayName = "Gate that is off", MatchLabels = ["zz-off"], Enabled = false };
        var reviewer = new ReviewerConfiguration { Id = Guid.NewGuid().ToString(), DisplayName = "Reviewer name", MatchLabels = ["ZZ-shared", "zz-review"], Agents = [new ReviewAgent { Name = "Agent", Prompt = "hidden-prompt" }] };
        await api.Store.SaveQualityGateConfigAsync(gate, default);
        await api.Store.SaveQualityGateConfigAsync(off, default);
        await api.Store.SaveReviewerConfigAsync(reviewer, default);
        await api.Store.UpdatePipelineConfigAsync(c => c with { AutoBrainConsolidationAfterRuns = 7 }, default);

        var response = await api.ProjectAdmin(project).GetAsync($"/api/ui/settings{Path(project)}");
        // The other tests of the collection share the store.
        await api.Store.DeleteQualityGateConfigAsync(gate.Id, default);
        await api.Store.DeleteQualityGateConfigAsync(off.Id, default);
        await api.Store.DeleteReviewerConfigAsync(reviewer.Id, default);
        await api.Store.UpdatePipelineConfigAsync(c => c with { AutoBrainConsolidationAfterRuns = 0 }, default);
        var page = await ReadAsync<UiProjectConnections>(response);

        page.Connections.Select(c => (c.Connection.Id, Uses: string.Join(";", c.Uses))).Should().Equal(
            (repo.Id, $"template \"{template.Name}\" (repository)"), (spare.Id, ""));
        page.Connections[0].Connection.Settings[ProviderSettingKeys.PrivateKeyBase64].Should().Be(Mask);
        page.Connections[0].Connection.OwnerProjectId.Should().Be(project);
        page.GlobalBrains.Should().Contain(new UiConnectionName(globalBrain.Id, "Knowledge")).And.NotContain(b => b.Id == globalRepo.Id);
        page.EpicTrackerName.Should().Be("Roadmap");
        page.AllowedServers.Should().Equal("https://api.github.com", "https://gitlab.com", "https://git.example.com");
        page.StackLabels.Where(l => l.StartsWith("zz-", StringComparison.OrdinalIgnoreCase)).Should().Equal("zz-gate", "zz-review", "zz-shared");
        page.QualityGates.Should().ContainEquivalentOf(new UiLabelTarget(gate.DisplayName, gate.MatchLabels)).And.NotContain(g => g.Name == off.DisplayName);
        page.Reviewers.Should().ContainEquivalentOf(new UiLabelTarget(reviewer.DisplayName, reviewer.MatchLabels));
        page.BrainReviewAfterRuns.Should().Be(7);
        var text = await response.Content.ReadAsStringAsync();
        foreach (var hidden in new[] { foreign.Id, "Payments", "Global code", "stored-key", "hidden-command", "hidden-prompt", RepoOf(globalBrain) })
            text.Should().NotContain(hidden);
    }

    [Fact]
    public async Task ABrainsRow_SaysFromWhichRepositoryItsReviewStarts_OrWhyItCannot()
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain);
        async Task<(string? Template, string? Why)> ReviewAsync()
        {
            var row = (await PageAsync(project)).Connections.Single(c => c.Connection.Id == brain.Id);
            return (row.ReviewTemplateId, row.ReviewUnavailable);
        }

        (await ReviewAsync()).Should().Be((null, "No repository uses this brain."));

        await api.TemplateAsync(project, brain: brain.Id, enabled: false, name: "A off");
        (await ReviewAsync()).Should().Be((null, "Every repository that uses this brain is switched off."));

        var readOnly = await api.TemplateAsync(project, brain: brain.Id, name: "B read-only");
        await api.Store.SaveTemplateAsync(project, readOnly with { BrainReadOnly = true }, default);
        (await ReviewAsync()).Should().Be((null, "This brain is read-only for every repository that uses it."));

        var writes = await api.TemplateAsync(project, brain: brain.Id, name: "C writes");
        (await ReviewAsync()).Should().Be((writes.Id, null));
    }

    // ── Add ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAddedConnection_BelongsToTheProjectOfThePath_UnderAnIdOfTheServer()
    {
        var project = await api.ProjectAsync();
        var victim = await api.ConnectionAsync(ProviderKind.Repository);
        var draft = Draft(NewRepo(), apiUrl: " https://API.github.com:443/ ").WithOwner(await api.ProjectAsync());
        var withId = new ProviderConfig
        {
            Id = victim.Id, Kind = draft.Kind, ProviderType = draft.ProviderType, DisplayName = " Shop code ", Settings = draft.Settings,
            OwnerProjectId = draft.OwnerProjectId
        };

        var saved = await ReadAsync<UiSavedConnection>(await api.ProjectAdmin(project).PostAsync(Path(project), withId));

        saved.Message.Should().Be(FakeConnectionChecker.Passed);
        saved.Id.Should().NotBe(victim.Id);
        var stored = (await api.StoredAsync(saved.Id))!;
        (stored.OwnerProjectId, stored.DisplayName).Should().Be((project, "Shop code"));
        stored.Settings[ProviderSettingKeys.ApiUrl].Should().Be("https://api.github.com");
        stored.Settings[ProviderSettingKeys.PrivateKeyBase64].Should().Be(NewKey);
        stored.Settings[ProviderSettingKeys.BaseBranch].Should().Be("main");
        (await api.StoredAsync(victim.Id))!.DisplayName.Should().Be(victim.DisplayName);
        api.Checker.AskedFor(RepoOf(draft)).Should().ContainSingle().Which.MustProveAccess.Should().BeTrue();
        api.LinesWith(saved.Id).Should().ContainSingle()
            .Which.Should().Be($"Connection \"{saved.Id}\" (Repository, \"GitHub\") \"added\" by \"tester\", project \"{project}\"");
    }

    [Fact]
    public async Task AFailedCheck_StoresNothing()
    {
        var project = await api.ProjectAsync();
        var draft = Draft(NewRepo());
        api.Checker.Refuse(RepoOf(draft), "The GitHub App is not installed on acme/x.");

        await ShouldRefuseAsync(await api.ProjectAdmin(project).PostAsync(Path(project), draft), "The GitHub App is not installed on acme/x.");

        (await PageAsync(project)).Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task InputOutsideTheLimits_IsRefusedBeforeAnyRequest()
    {
        var project = await api.ProjectAsync();
        var draft = Draft(NewRepo(), name: new string('n', 129));

        (await api.ProjectAdmin(project).PostAsync(Path(project), draft)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.ProjectAdmin(project).PostAsync(Path(project), Draft(RepoOf(draft), key: Mask))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        api.Checker.AskedFor(RepoOf(draft)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://internal.example.com", "The server 'internal.example.com' is not allowed. Ask a global admin to add it to the allowed servers.")]
    [InlineData("https://user:pw@api.github.com", "The API URL must be an https address without a user name, a path or a query, for example https://gitlab.example.com.")]
    public async Task AServerThatIsNotAllowed_IsNeverAsked(string server, string expected)
    {
        var project = await api.ProjectAsync();
        var draft = Draft(NewRepo(), apiUrl: server);
        var admin = api.ProjectAdmin(project);

        await ShouldRefuseAsync(await admin.PostAsync(Path(project), draft), expected);
        await ShouldRefuseAsync(await admin.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(null, draft)), expected);
        await ShouldRefuseAsync(await admin.PostAsync(Path(project, "/repositories"), draft), expected);

        api.Checker.AskedFor(RepoOf(draft)).Should().BeEmpty();
        api.LinesWith(project).Should().HaveCount(3)
            .And.OnlyContain(l => l == $"Connection request refused: \"server not allowed\" by \"tester\", project \"{project}\"");
    }

    [Fact]
    public async Task TheOperator_IsNotLimitedToTheList_AndNeedNotProveAccess()
    {
        var project = await api.ProjectAsync();
        var draft = Draft(NewRepo(), apiUrl: "http://internal.example.com/api/v3");

        var saved = await ReadAsync<UiSavedConnection>(await api.Admin.PostAsync(Path(project), draft));

        (await api.StoredAsync(saved.Id))!.OwnerProjectId.Should().Be(project);
        api.Checker.AskedFor(RepoOf(draft)).Should().ContainSingle().Which.MustProveAccess.Should().BeFalse();
    }

    [Fact]
    public async Task ASecondConnectionToTheSameRepository_IsRefused_AlsoWhenATemplateNamesAGlobalOne()
    {
        var project = await api.ProjectAsync();
        var own = await api.ConnectionAsync(ProviderKind.Repository, project, name: "Own code");
        var shared = await api.ConnectionAsync(ProviderKind.Issue, name: "Shared tracker");
        await api.TemplateAsync(project, own, shared);
        var admin = api.ProjectAdmin(project);

        await ShouldRefuseAsync(await admin.PostAsync(Path(project), Draft(RepoOf(own).ToUpperInvariant())),
            "The project already has a connection to this repository: \"Own code\".");
        await ShouldRefuseAsync(await admin.PostAsync(Path(project), Draft(RepoOf(shared), ProviderKind.Issue)),
            "The project already has a connection to this repository: \"Shared tracker\".");
        (await admin.PostAsync(Path(project), Draft(RepoOf(own), role: RepositoryRole.Brain))).StatusCode
            .Should().Be(HttpStatusCode.OK, "a brain is another role");
        (await api.ProjectAdmin(await api.ProjectAsync()).PostAsync(Path(project), Draft(RepoOf(own)))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AProjectDeletedDuringTheCheck_GetsNoConnection()
    {
        var project = await api.ProjectAsync();
        var draft = Draft(NewRepo());
        api.Checker.During(RepoOf(draft), () => api.Store.DeleteProjectAsync(project, default));

        (await api.ProjectAdmin(project).PostAsync(Path(project), draft)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await api.Store.LoadProviderConfigsAsync(ProviderKind.Repository, default)).Should().NotContain(c => c.Settings.ContainsValue(RepoOf(draft)));
    }

    // ── Change ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ARename_KeepsTheKey_AndAsksNobody()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project);
        var draft = Masked(stored, "New name", (ProviderSettingKeys.ApiUrl, "https://API.github.com:443/"),
            (ProviderSettingKeys.InstallationId, "0456"), (ProviderSettingKeys.BaseBranch, "develop"));

        (await api.ProjectAdmin(project).PutAsync(Path(project, $"/{stored.Id}"), draft)).StatusCode.Should().Be(HttpStatusCode.OK);

        var changed = (await api.StoredAsync(stored.Id))!;
        (changed.DisplayName, changed.OwnerProjectId, changed.Settings[ProviderSettingKeys.BaseBranch]).Should().Be(("New name", project, "develop"));
        changed.Settings[ProviderSettingKeys.PrivateKeyBase64].Should().Be("stored-key");
        api.Checker.AskedFor(RepoOf(stored)).Should().BeEmpty();
        api.LinesWith(stored.Id).Should().ContainSingle().Which.Should().Contain("\"changed\"");
    }

    [Theory]
    [InlineData(ProviderSettingKeys.Repo, "other")]
    [InlineData(ProviderSettingKeys.Owner, "other")]
    [InlineData(ProviderSettingKeys.InstallationId, "457")]
    [InlineData(ProviderSettingKeys.ClientId, "Iv1.other")]
    [InlineData(ProviderSettingKeys.ApiUrl, "https://git.example.com")]
    public async Task AStoredKey_WorksOnlyForItsRepository(string key, string value)
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project);
        var draft = Masked(stored, null, (key, value));
        var admin = api.ProjectAdmin(project);

        await ShouldRefuseAsync(await admin.PutAsync(Path(project, $"/{stored.Id}"), draft), ProjectConnectionService.CredentialsAgain);
        await ShouldRefuseAsync(await admin.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(stored.Id, draft)),
            ProjectConnectionService.CredentialsAgain);

        (await api.StoredAsync(stored.Id))!.Settings.Should().BeEquivalentTo(stored.Settings);
        if (key != ProviderSettingKeys.ApiUrl)
            (await api.Admin.PutAsync(Path(project, $"/{stored.Id}"), draft)).StatusCode.Should().Be(HttpStatusCode.OK, "the operator's rule is the server");
    }

    /// <summary>Values are trimmed before they are stored, so a mask with spaces around it is the mask too.</summary>
    [Theory]
    [InlineData(" ****")]
    [InlineData("****\t")]
    [InlineData("\n****\r\n")]
    [InlineData("\u00a0****")]
    public async Task AMaskWithSpacesAroundIt_IsStillTheMask(string mask)
    {
        var project = await api.ProjectAsync();
        var gitHub = await api.ConnectionAsync(ProviderKind.Repository, project);
        var gitLab = new ProviderConfig
        {
            Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitLab, DisplayName = "GitLab", OwnerProjectId = project, Id = Guid.NewGuid().ToString(),
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.AccessToken] = "stored-token", [ProviderSettingKeys.ProjectId] = "41" }
        };
        await api.Store.SaveProviderConfigAsync(gitLab, default);
        var admin = api.ProjectAdmin(project);

        foreach (var (stored, secret, target) in new[] { (gitHub, ProviderSettingKeys.PrivateKeyBase64, ProviderSettingKeys.Repo), (gitLab, ProviderSettingKeys.AccessToken, ProviderSettingKeys.ProjectId) })
        {
            var draft = new ProviderConfig
            {
                Kind = stored.Kind, ProviderType = stored.ProviderType, DisplayName = stored.DisplayName,
                Settings = new Dictionary<string, string>(stored.Settings) { [secret] = mask, [target] = "42" }
            };
            await ShouldRefuseAsync(await admin.PutAsync(Path(project, $"/{stored.Id}"), draft), ProjectConnectionService.CredentialsAgain);
            await ShouldRefuseAsync(await admin.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(stored.Id, draft)), ProjectConnectionService.CredentialsAgain);
            (await admin.PostAsync(Path(project), draft)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await api.StoredAsync(stored.Id))!.Settings.Should().BeEquivalentTo(stored.Settings);
        }
        await ShouldRefuseAsync(await admin.PostAsync(Path(project, "/repositories"), Draft("any", key: mask)),
            "Enter the credentials again. A stored credential does not list repositories.");
        api.Checker.AskedFor("42").Should().BeEmpty();
    }

    [Fact]
    public async Task ABrainsBaseBranch_NeedsTheKey_BecauseRunsPushToIt()
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain);
        var draft = Masked(brain, null, (ProviderSettingKeys.BaseBranch, "release"));

        await ShouldRefuseAsync(await api.ProjectAdmin(project).PutAsync(Path(project, $"/{brain.Id}"), draft), ProjectConnectionService.CredentialsAgain);

        draft.Settings[ProviderSettingKeys.PrivateKeyBase64] = NewKey;
        (await api.ProjectAdmin(project).PutAsync(Path(project, $"/{brain.Id}"), draft)).StatusCode.Should().Be(HttpStatusCode.OK);
        api.Checker.AskedFor(RepoOf(brain)).Should().ContainSingle();
    }

    [Fact]
    public async Task AHandedOverConnectionOnAnUnlistedServer_CanBeRenamedAndChecked_ButNotPointedElsewhere()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Issue, project);
        var onInternal = Masked(stored, null, (ProviderSettingKeys.ApiUrl, "https://internal.example.com/api/v3"), (ProviderSettingKeys.PrivateKeyBase64, "k"))
            .WithOwner(project);
        await api.Store.SaveProviderConfigAsync(onInternal, default);
        var admin = api.ProjectAdmin(project);

        (await admin.PutAsync(Path(project, $"/{stored.Id}"), Masked(onInternal, "Renamed"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(stored.Id, Masked(onInternal)))).StatusCode.Should().Be(HttpStatusCode.OK);
        var withNewKey = Masked(onInternal, null, (ProviderSettingKeys.PrivateKeyBase64, NewKey));
        (await (await admin.PutAsync(Path(project, $"/{stored.Id}"), withNewKey)).TextAsync()).Should().StartWith("The server 'internal.example.com' is not allowed.");
    }

    [Fact]
    public async Task TheKind_NeverChanges_AndTheRoleOnlyWhileUnused()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project);
        var admin = api.ProjectAdmin(project);
        ProviderConfig As(ProviderKind kind, RepositoryRole role) => Draft(RepoOf(stored), kind, role, name: stored.DisplayName);

        await ShouldRefuseAsync(await admin.PutAsync(Path(project, $"/{stored.Id}"), As(ProviderKind.Issue, RepositoryRole.Work)), "A connection keeps its kind.");
        (await admin.PutAsync(Path(project, $"/{stored.Id}"), As(ProviderKind.Repository, RepositoryRole.Brain))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PutAsync(Path(project, $"/{stored.Id}"), As(ProviderKind.Repository, RepositoryRole.Work))).StatusCode.Should().Be(HttpStatusCode.OK);

        var template = await api.TemplateAsync(project, stored);
        await ShouldRefuseAsync(await admin.PutAsync(Path(project, $"/{stored.Id}"), As(ProviderKind.Repository, RepositoryRole.Brain)),
            $"\"{stored.DisplayName}\" keeps its role while it is in use: template \"{template.Name}\" (repository).");
    }

    [Theory]
    [InlineData(ProviderKind.Repository, "This repository is already connected in another project. Ask a global admin.")]
    [InlineData(ProviderKind.Issue, "This issue tracker is already connected in another project. Ask a global admin.")]
    public async Task AConnectionInUse_CannotBePointedAtWhatAnotherProjectHas(ProviderKind kind, string expected)
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(kind, project);
        var theirs = await api.ConnectionAsync(kind);
        await (kind == ProviderKind.Repository ? api.TemplateAsync(project, repo: stored) : api.TemplateAsync(project, issues: stored));
        var their = await (kind == ProviderKind.Repository
            ? api.TemplateAsync(await api.ProjectAsync("Payments"), repo: theirs) : api.TemplateAsync(await api.ProjectAsync("Payments"), issues: theirs));
        var draft = Draft(RepoOf(theirs), kind, name: stored.DisplayName);

        await ShouldRefuseAsync(await api.ProjectAdmin(project).PutAsync(Path(project, $"/{stored.Id}"), draft), expected);
        (await (await api.Admin.PutAsync(Path(project, $"/{stored.Id}"), draft)).TextAsync()).Should().Contain(their.Name, "a global admin reads every project");

        RepoOf((await api.StoredAsync(stored.Id))!).Should().Be(RepoOf(stored));
    }

    [Fact]
    public async Task ATracker_CannotBePointedAtAnotherProjectsEpics_NorTheEpicTrackerAtTheirTracker()
    {
        var theirEpics = await api.ConnectionAsync(ProviderKind.Issue);
        var theirTracker = await api.ConnectionAsync(ProviderKind.Issue);
        await api.TemplateAsync(await api.ProjectAsync("Payments", epicTracker: theirEpics.Id), issues: theirTracker);
        var project = await api.ProjectAsync();
        var (tracker, epics) = (await api.ConnectionAsync(ProviderKind.Issue, project), await api.ConnectionAsync(ProviderKind.Issue, project));
        await api.TemplateAsync(project, issues: tracker);
        await api.Store.SaveProjectAsync((await api.Store.GetProjectByIdAsync(project, default))! with { EpicIssueProviderId = epics.Id }, default);
        var admin = api.ProjectAdmin(project);
        Task<HttpResponseMessage> PointAsync(ProviderConfig stored, ProviderConfig target) =>
            admin.PutAsync(Path(project, $"/{stored.Id}"), Draft(RepoOf(target), ProviderKind.Issue, name: stored.DisplayName));

        await ShouldRefuseAsync(await PointAsync(tracker, theirEpics), "This tracker is already used in another project.");
        await ShouldRefuseAsync(await PointAsync(epics, theirTracker), "This tracker is already used in another project.");
        await ShouldRefuseAsync(await PointAsync(epics, theirEpics), "This tracker is already the epic tracker of another project.");
    }

    [Fact]
    public async Task WhatHappensDuringTheCheck_Counts()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        async Task<HttpResponseMessage> ChangeAsync(Func<ProviderConfig, Task> meanwhile)
        {
            var stored = await api.ConnectionAsync(ProviderKind.Repository, project);
            var draft = Draft(NewRepo(), name: "Mine");
            api.Checker.During(RepoOf(draft), () => meanwhile(stored));
            var response = await admin.PutAsync(Path(project, $"/{stored.Id}"), draft);
            (await api.StoredAsync(stored.Id))!.DisplayName.Should().NotBe("Mine");
            return response;
        }

        (await ChangeAsync(async c => (await api.Admin.PutAsync("/provider-configs/owner", new UiConnectionOwnerRequest([c.Id], null)))
            .EnsureSuccessStatusCode())).StatusCode.Should().Be(HttpStatusCode.NotFound, "the operator took it back");
        (await ChangeAsync(c => api.Store.SaveProviderConfigAsync(Masked(c, null, (ProviderSettingKeys.PrivateKeyBase64, "newer-key")), default)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "another save changed the key");
    }

    [Fact]
    public async Task AUseInAnotherProject_BlocksChangeAndDelete_WithoutNamingIt()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain);
        var other = await api.TemplateAsync(await api.ProjectAsync("Payments"), brain: stored.Id, name: "Ledger");
        var expected = $"\"{stored.DisplayName}\" is also used in another project. Ask a global admin.";
        var admin = api.ProjectAdmin(project);

        await ShouldRefuseAsync(await admin.PutAsync(Path(project, $"/{stored.Id}"), Masked(stored, "Renamed")), expected);
        await ShouldRefuseAsync(await admin.DeleteAsync($"/api/ui/settings{Path(project, $"/{stored.Id}")}"), expected);
        (await PageAsync(project)).Connections.Single().Uses.Should().Equal("another project");
        (await (await api.Admin.DeleteAsync($"/api/ui/settings{Path(project, $"/{stored.Id}")}")).TextAsync()).Should().Contain(other.Name);
    }

    // ── Delete, check, repositories, labels ─────────────────────────────

    [Fact]
    public async Task ADelete_IsRefusedWhileARepositoryOrAJobUsesTheConnection()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project);
        var template = await api.TemplateAsync(project, stored);
        Task<HttpResponseMessage> DeleteAsync() => api.ProjectAdmin(project).DeleteAsync($"/api/ui/settings{Path(project, $"/{stored.Id}")}");

        (await (await DeleteAsync()).TextAsync()).Should().Contain($"template \"{template.Name}\" (repository)");

        await api.Store.DeleteTemplateAsync(project, new TemplateId(template.Id), default);
        var job = OpenWorkTests.Job(project, repo: stored.Id);
        await using (var db = api.CreateDbContext())
        {
            db.WorkItems.Add(new WorkItemEntity
            {
                Id = Guid.NewGuid(), TaskType = job.TaskType, IssueIdentifier = job.IssueIdentifier.Value, IssueProviderConfigId = job.IssueProviderConfigId,
                Status = WorkItemStatus.Running, Payload = JsonSerializer.Serialize(job, PipelineJsonOptions.Default), TimeoutSeconds = 60,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        (await (await DeleteAsync()).TextAsync()).Should().Contain("is used by 1 queued or running job");
    }

    [Fact]
    public async Task ACheck_UsesTheStoredKeyForItsRepository_AndReportsWhatFailed()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Pipeline, project);
        var admin = api.ProjectAdmin(project);

        (await ReadAsync<UiProviderCheck>(await admin.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(stored.Id, Masked(stored)))))
            .Should().Be(new UiProviderCheck(true, FakeConnectionChecker.Passed));
        api.Checker.AskedFor(RepoOf(stored)).Single().Connection.Settings[ProviderSettingKeys.PrivateKeyBase64].Should().Be("stored-key");

        api.Checker.Refuse(RepoOf(stored), "The GitHub App has no read access to actions.");
        (await ReadAsync<UiProviderCheck>(await admin.PostAsync(Path(project, "/check"), new UiConnectionCheckRequest(null, Draft(RepoOf(stored))))))
            .Should().Be(new UiProviderCheck(false, "The GitHub App has no read access to actions."));
        (await admin.PostAsync(Path(project, "/check"), new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ListingRepositories_NeedsAnEnteredKey_AlsoFromTheOperator()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project);

        foreach (var client in new[] { api.ProjectAdmin(project), api.Admin })
            await ShouldRefuseAsync(await client.PostAsync(Path(project, "/repositories"), Masked(stored)),
                "Enter the credentials again. A stored credential does not list repositories.");
        api.GitHub.Keys.Should().NotContain("stored-key");

        var draft = Draft("unused");
        draft.Settings.Remove(ProviderSettingKeys.Owner);
        draft.Settings.Remove(ProviderSettingKeys.Repo);
        (await ReadAsync<List<UiRepository>>(await api.ProjectAdmin(project).PostAsync(Path(project, "/repositories"), draft)))
            .Select(r => r.FullName).Should().Equal("acme/web", "acme/api");
        var gitLab = new ProviderConfig { Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitLab, DisplayName = "x" };
        await ShouldRefuseAsync(await api.ProjectAdmin(project).PostAsync(Path(project, "/repositories"), gitLab), "Only a GitHub App can list its repositories.");
    }

    [Fact]
    public async Task AgentLabels_AreOnlyForTrackers()
    {
        TrackersTakeLabels();
        var project = await api.ProjectAsync();
        var repo = await api.ConnectionAsync(ProviderKind.Repository, project);

        (await api.ProjectAdmin(project).PostAsync(Path(project, $"/{repo.Id}/agent-labels"), new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
