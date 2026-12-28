using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Spec 062 DD6: a repository is added with its connections, all or nothing, from what the user may use.</summary>
[Collection(ConnectionsCollection.Name)]
public sealed class AddRepositoryTests(ConnectionsApiFactory api)
{
    private static readonly UiConnectionPart Same = new(null, SameAsRepository: true, null);

    private static UiConnectionPart Existing(string id) => new(id, SameAsRepository: false, null);

    private static UiConnectionPart New(string repo, ProviderKind kind = ProviderKind.Repository, string key = "entered-key") => new(null, false, new ProviderConfig
    {
        Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = "", Settings = ConnectionsApiFactory.GitHubSettings(repo, key)
    });

    private static UiConnectionPart NewGitLab(string projectId, ProviderKind kind) => new(null, false, new ProviderConfig
    {
        Kind = kind, ProviderType = ProviderTypes.GitLab, DisplayName = "",
        Settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = "https://gitlab.com/api/v4/", [ProviderSettingKeys.AccessToken] = "glpat", [ProviderSettingKeys.ProjectId] = projectId
        }
    });

    private static UiAddRepositoryRequest Request(
        UiConnectionPart repository, UiConnectionPart? tracker = null, UiConnectionPart? ci = null, string? brain = null, string? name = null) => new()
    {
        Name = name ?? $"Api {Guid.NewGuid():N}", Repository = repository, IssueTracker = tracker ?? Same, Ci = ci, BrainId = brain, CreateLabels = false
    };

    private static string NewRepo() => $"repo-{Guid.NewGuid():N}";

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string project, UiAddRepositoryRequest request) =>
        client.PostAsync($"/projects/{project}/repositories", request);

    private async Task<(PipelineJobTemplate Template, string? Note)> AddAsync(HttpClient client, string project, UiAddRepositoryRequest request)
    {
        var response = await PostAsync(client, project, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var added = (await response.Content.ReadFromJsonAsync<UiAddedRepository>(PipelineJsonOptions.Default))!;
        return ((await api.StoredTemplateAsync(added.TemplateId))!, added.Note);
    }

    private static async Task ShouldRefuseAsync(HttpResponseMessage response, UiRepositoryPart? part, string message)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<UiRepositoryRefusal>(PipelineJsonOptions.Default)).Should().Be(new UiRepositoryRefusal(part, message));
    }

    private async Task<IReadOnlyList<ProviderConfig>> ConnectionsToAsync(string repo)
    {
        var all = new List<ProviderConfig>();
        foreach (var kind in new[] { ProviderKind.Repository, ProviderKind.Issue, ProviderKind.Pipeline })
            all.AddRange((await api.Store.LoadProviderConfigsAsync(kind, default)).Where(c => c.Settings.GetValueOrDefault(ProviderSettingKeys.Repo) == repo));
        return all;
    }

    // ── Who ─────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ProjectConnectionRouteTests.Roles), MemberType = typeof(ProjectConnectionRouteTests))]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/repositories")]
    public async Task ItIsForTheAdminsOfTheProject(string role, HttpStatusCode expected)
    {
        var project = await api.ProjectAsync();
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

        (await PostAsync(client, project, Request(New(NewRepo())))).StatusCode.Should().Be(expected);

        (await api.Store.LoadTemplatesForProjectAsync(project, default)).Should().HaveCount(expected == HttpStatusCode.OK ? 1 : 0);
    }

    [Fact]
    public async Task ADeletedProject_GetsNoRepository_AlsoWhenItGoesDuringTheCheck()
    {
        var gone = Guid.NewGuid().ToString();
        (await PostAsync(api.ProjectAdmin(gone), gone, Request(New(NewRepo())))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var project = await api.ProjectAsync();
        var repo = NewRepo();
        api.Checker.During(repo, () => api.Store.DeleteProjectAsync(project, default));
        (await PostAsync(api.ProjectAdmin(project), project, Request(New(repo)))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ConnectionsToAsync(repo)).Should().BeEmpty();
    }

    // ── What is stored ──────────────────────────────────────────────────

    [Fact]
    public async Task OneRepository_GivesItsTrackerAndCi_AndTheProjectOwnsAllThree()
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);
        var repo = NewRepo();
        var request = Request(New(repo), Same, Same, brain.Id, " Shop api ") with
        {
            BrainReadOnly = true, StackLabels = [" dotnet ", "dotnet"], DecompositionEnabled = true, TriageEnabled = true, HousekeepingEnabled = true,
            ReviewEnabled = false, ManagedByProject = false
        };

        var (template, note) = await AddAsync(api.ProjectAdmin(project), project, request);

        note.Should().BeNull();
        template.Should().BeEquivalentTo(new
        {
            Name = "Shop api", Enabled = true, BrainProviderId = brain.Id, BrainReadOnly = true, RequiredLabels = new[] { "dotnet" }, ImplementationEnabled = true,
            ReviewEnabled = false, DecompositionEnabled = true, TriageEnabled = true, HousekeepingEnabled = true, HousekeepingBranchCleanupEnabled = false
        });
        template.AgentRoutes.Should().BeNullOrEmpty("the global routing applies");
        var stored = new[] { template.RepoProviderId, template.IssueProviderId, template.PipelineProviderId! };
        var connections = await Task.WhenAll(stored.Select(async id => (await api.StoredAsync(id))!));
        connections.Select(c => (c.DisplayName, c.Kind, c.OwnerProjectId)).Should().Equal(
            ("Shop api", ProviderKind.Repository, project), ("Shop api – issues", ProviderKind.Issue, project), ("Shop api – CI", ProviderKind.Pipeline, project));
        connections.Should().OnlyContain(c => c.Settings[ProviderSettingKeys.PrivateKeyBase64] == "entered-key" && c.Settings[ProviderSettingKeys.Repo] == repo);
        connections[0].Settings[ProviderSettingKeys.BaseBranch].Should().Be("main");
        api.Checker.AskedFor(repo).Should().HaveCount(3).And.OnlyContain(a => a.MustProveAccess);
        foreach (var id in stored)
            api.LinesWith(id).Should().ContainSingle().Which.Should().EndWith($"\"added\" by \"tester\", project \"{project}\"");
        (await api.Store.LoadTemplatesForProjectAsync(project, default)).Should().ContainSingle();
    }

    [Fact]
    public async Task EachPartCanHaveItsOwnProvider_AndCiCanBeNone()
    {
        var project = await api.ProjectAsync();
        var repo = NewRepo();
        var number = Random.Shared.Next(1_000_000, int.MaxValue).ToString();

        var (template, _) = await AddAsync(api.ProjectAdmin(project), project, Request(New(repo), NewGitLab($"0{number}", ProviderKind.Issue)));

        var tracker = (await api.StoredAsync(template.IssueProviderId))!;
        (tracker.ProviderType, tracker.Settings[ProviderSettingKeys.ApiUrl], tracker.Settings[ProviderSettingKeys.ProjectId])
            .Should().Be((ProviderTypes.GitLab, "https://gitlab.com", number));
        template.PipelineProviderId.Should().BeNull();
    }

    [Fact]
    public async Task ExistingConnectionsOfTheProject_AreUsed_WithoutACheck()
    {
        var project = await api.ProjectAsync();
        var (repo, issues, ci) = (await api.ConnectionAsync(ProviderKind.Repository, project), await api.ConnectionAsync(ProviderKind.Issue, project),
            await api.ConnectionAsync(ProviderKind.Pipeline, project));

        var (template, _) = await AddAsync(api.ProjectAdmin(project), project, Request(Existing(repo.Id), Existing(issues.Id), Existing(ci.Id)));

        (template.RepoProviderId, template.IssueProviderId, template.PipelineProviderId).Should().Be((repo.Id, issues.Id, ci.Id));
        api.Checker.AskedFor(repo.Settings[ProviderSettingKeys.Repo]).Should().BeEmpty();
        api.LinesWith(repo.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task ARemovedRepository_IsAddedAgain_WithTheConnectionsItHad()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        var repo = NewRepo();
        var (first, _) = await AddAsync(admin, project, Request(New(repo), Same, Same));
        await api.Store.DeleteTemplateAsync(project, new TemplateId(first.Id), default);

        var (second, _) = await AddAsync(admin, project, Request(Existing(first.RepoProviderId), Same, Same));

        (second.RepoProviderId, second.IssueProviderId, second.PipelineProviderId)
            .Should().Be((first.RepoProviderId, first.IssueProviderId, first.PipelineProviderId));
        (await ConnectionsToAsync(repo)).Should().HaveCount(3);
        api.Checker.AskedFor(repo).Should().HaveCount(5, "an old key of the tracker and CI is checked again");
    }

    [Fact]
    public async Task ACopy_KeepsTheOwnerOfItsRepositoryConnection()
    {
        var project = await api.ProjectAsync();
        var (global, owned) = (await api.ConnectionAsync(ProviderKind.Repository), await api.ConnectionAsync(ProviderKind.Repository, project));
        async Task<string?> TrackerOwnerAsync(HttpClient client, UiAddRepositoryRequest request) =>
            (await api.StoredAsync((await AddAsync(client, project, request)).Template.IssueProviderId))!.OwnerProjectId;

        (await TrackerOwnerAsync(api.Admin, Request(Existing(global.Id)) with { ManagedByProject = true })).Should().BeNull("a copy of a global key stays global");
        (await TrackerOwnerAsync(api.Admin, Request(Existing(owned.Id)))).Should().Be(project);
        var number = Random.Shared.Next(1_000_000, int.MaxValue).ToString();
        var another = await api.ConnectionAsync(ProviderKind.Repository, project);
        (await TrackerOwnerAsync(api.Admin, Request(Existing(another.Id), NewGitLab(number, ProviderKind.Issue)))).Should().Be(project, "its repository decides");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ForTheOperator_TheFormSaysWhoManagesNewConnections(bool managedByProject, bool isOwned)
    {
        var project = await api.ProjectAsync();

        var (template, _) = await AddAsync(api.Admin, project, Request(New(NewRepo())) with { ManagedByProject = managedByProject });

        (await api.StoredAsync(template.RepoProviderId))!.OwnerProjectId.Should().Be(isOwned ? project : null);
        (await api.StoredAsync(template.IssueProviderId))!.OwnerProjectId.Should().Be(isOwned ? project : null);
    }

    [Fact]
    public async Task InTheDefaultProject_NewConnectionsAreGlobal()
    {
        if (await api.Store.GetProjectByIdAsync(WellKnownIds.DefaultProjectId, default) is null)
            await api.Store.SaveProjectAsync(new PipelineProject { Id = WellKnownIds.DefaultProjectId, Name = "Default" }, default);

        var (template, _) = await AddAsync(api.Admin, WellKnownIds.DefaultProjectId, Request(New(NewRepo())) with { ManagedByProject = true });

        (await api.StoredAsync(template.RepoProviderId))!.OwnerProjectId.Should().BeNull();
    }

    // ── What is not reachable ───────────────────────────────────────────

    [Theory]
    [InlineData(UiRepositoryPart.Repository)]
    [InlineData(UiRepositoryPart.IssueTracker)]
    [InlineData(UiRepositoryPart.Ci)]
    [IdorCase("POST /api/ui/settings/projects/{projectId}/repositories")]
    public async Task AConnectionOfAnotherOwner_DoesNotExistInAnyPart(UiRepositoryPart part)
    {
        var project = await api.ProjectAsync();
        var kind = part switch { UiRepositoryPart.IssueTracker => ProviderKind.Issue, UiRepositoryPart.Ci => ProviderKind.Pipeline, _ => ProviderKind.Repository };
        var global = await api.ConnectionAsync(kind);
        var theirs = await api.ConnectionAsync(kind, await api.ProjectAsync("Payments"));
        UiAddRepositoryRequest With(string id) => part switch
        {
            UiRepositoryPart.Repository => Request(Existing(id)),
            UiRepositoryPart.IssueTracker => Request(New(NewRepo()), Existing(id)),
            _ => Request(New(NewRepo()), Same, Existing(id)),
        };

        foreach (var id in new[] { global.Id, theirs.Id, Guid.NewGuid().ToString() })
            (await PostAsync(api.ProjectAdmin(project), project, With(id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        api.LinesWith(project).Should().HaveCount(2).And.OnlyContain(l => l.Contains("\"foreign connection\""));
        (await PostAsync(api.Admin, project, With(theirs.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound, "a connection has one owner, also for the operator");
        (await PostAsync(api.Admin, project, With(global.Id))).StatusCode.Should().Be(HttpStatusCode.OK, "the operator may use global connections");
    }

    [Fact]
    public async Task ABrainIsGlobalOrTheProjects_AnythingElseDoesNotExist()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        var own = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain);
        var theirs = await api.ConnectionAsync(ProviderKind.Repository, await api.ProjectAsync(), RepositoryRole.Brain);
        var noBrain = await api.ConnectionAsync(ProviderKind.Repository);

        foreach (var id in new[] { theirs.Id, noBrain.Id, Guid.NewGuid().ToString() })
            (await PostAsync(admin, project, Request(New(NewRepo()), brain: id))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AddAsync(admin, project, Request(New(NewRepo()), brain: own.Id))).Template.BrainProviderId.Should().Be(own.Id);
    }

    [Fact]
    public async Task ARepositoryOrTrackerAnotherProjectHas_IsRefusedWithoutItsName()
    {
        var (repo, tracker, epics) = (await api.ConnectionAsync(ProviderKind.Repository), await api.ConnectionAsync(ProviderKind.Issue), await api.ConnectionAsync(ProviderKind.Issue));
        await api.TemplateAsync(await api.ProjectAsync("Payments", epicTracker: epics.Id), repo, tracker, name: "Ledger");
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        static string RepoOf(ProviderConfig c) => c.Settings[ProviderSettingKeys.Repo];

        await ShouldRefuseAsync(await PostAsync(admin, project, Request(New(RepoOf(repo)))), null,
            "This repository is already connected in another project. Ask a global admin.");
        await ShouldRefuseAsync(await PostAsync(admin, project, Request(New(NewRepo()), New(RepoOf(tracker), ProviderKind.Issue))), null,
            "This issue tracker is already connected in another project. Ask a global admin.");
        await ShouldRefuseAsync(await PostAsync(admin, project, Request(New(NewRepo()), New(RepoOf(epics), ProviderKind.Issue))), UiRepositoryPart.IssueTracker,
            "This tracker is already used in another project.");
        (await api.Store.LoadProviderConfigsAsync(ProviderKind.Repository, default)).Should().NotContain(c => c.OwnerProjectId == project);
    }

    // ── All or nothing ──────────────────────────────────────────────────

    [Fact]
    public async Task OneFailedPart_IsNamed_AndNothingIsStored()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        var (repo, issues) = (NewRepo(), NewRepo());
        api.Checker.Refuse(issues, "The GitHub App has no write access to issues.");

        await ShouldRefuseAsync(await PostAsync(admin, project, Request(New(repo), New(issues, ProviderKind.Issue))), UiRepositoryPart.IssueTracker,
            "The GitHub App has no write access to issues.");

        (await ConnectionsToAsync(repo)).Should().BeEmpty();
        (await api.Store.LoadTemplatesForProjectAsync(project, default)).Should().BeEmpty();
    }

    [Fact]
    public async Task InputThatCannotBe_IsRefusedAtItsPart()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        async Task RefusesAsync(UiAddRepositoryRequest request, UiRepositoryPart? part, string message) =>
            await ShouldRefuseAsync(await PostAsync(admin, project, request), part, message);

        await RefusesAsync(Request(New(NewRepo()), name: " "), null, "Name is required.");
        await RefusesAsync(Request(New(NewRepo()), name: new string('n', 101)), null, "Name can have at most 100 characters and no control characters.");
        await RefusesAsync(Request(New(NewRepo())) with { StackLabels = [new string('x', 51)] }, null, "A stack label can have at most 50 characters and no control characters.");
        await RefusesAsync(Request(Same), UiRepositoryPart.Repository, "Choose a connection.");
        await RefusesAsync(Request(New(NewRepo()), new UiConnectionPart("id", SameAsRepository: true, null)), UiRepositoryPart.IssueTracker, "Choose a connection.");
        await RefusesAsync(Request(New(NewRepo()), New(NewRepo())), UiRepositoryPart.IssueTracker, "This connection does not fit here.");
        await RefusesAsync(Request(New("..")), UiRepositoryPart.Repository, "Repository can only have letters, digits, '-', '_' and '.'.");
        await RefusesAsync(Request(New(NewRepo(), key: "****")), UiRepositoryPart.Repository,
            "The provider setting 'privateKeyBase64' is masked but no value is stored for it; enter the value.");
        var own = await api.ConnectionAsync(ProviderKind.Issue, project, name: "Tracker");
        await RefusesAsync(Request(Existing(own.Id)), UiRepositoryPart.Repository, "\"Tracker\" cannot be used for repository.");
        var internalRepo = New(NewRepo());
        internalRepo.Draft!.Settings[ProviderSettingKeys.ApiUrl] = "https://internal.example.com";
        await RefusesAsync(Request(internalRepo), UiRepositoryPart.Repository, "The server 'internal.example.com' is not allowed. Ask a global admin to add it to the allowed servers.");
    }

    [Fact]
    public async Task ASecondConnectionToTheSameRepository_IsRefusedAtItsPart()
    {
        var project = await api.ProjectAsync();
        var own = await api.ConnectionAsync(ProviderKind.Repository, project, name: "Unused");

        await ShouldRefuseAsync(await PostAsync(api.ProjectAdmin(project), project, Request(New(own.Settings[ProviderSettingKeys.Repo]))),
            UiRepositoryPart.Repository, "The project already has a connection to this repository: \"Unused\".");
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("key")]
    public async Task AConnectionThatChangesDuringTheCheck_IsNotUsed(string what)
    {
        var project = await api.ProjectAsync();
        var repo = await api.ConnectionAsync(ProviderKind.Repository, project);
        var name = repo.Settings[ProviderSettingKeys.Repo];
        api.Checker.During(name, async () =>
        {
            if (what == "owner")
                (await api.Admin.PutAsync("/provider-configs/owner", new UiConnectionOwnerRequest([repo.Id], null))).EnsureSuccessStatusCode();
            else
                await api.Store.SaveProviderConfigAsync(new ProviderConfig
                {
                    Id = repo.Id, Kind = repo.Kind, ProviderType = repo.ProviderType, DisplayName = repo.DisplayName, Settings = ConnectionsApiFactory.GitHubSettings(name, "newer-key")
                }, default);
        });

        (await PostAsync(api.ProjectAdmin(project), project, Request(Existing(repo.Id)))).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await ConnectionsToAsync(name)).Should().ContainSingle("no tracker was copied");
        (await api.Store.LoadTemplatesForProjectAsync(project, default)).Should().BeEmpty();
    }

    // ── Labels ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("works", null)]
    [InlineData("some fail", "The repository was added, but its agent labels were not created: the tracker did not accept all of them.")]
    [InlineData("throws", "The repository was added, but its agent labels were not created: no access")]
    public async Task AFailureToCreateLabels_IsANote(string outcome, string? note)
    {
        var tracker = new Mock<IIssueProvider>();
        var ensure = tracker.Setup(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()));
        if (outcome == "throws")
            ensure.ThrowsAsync(new InvalidOperationException("no access"));
        else
            ensure.ReturnsAsync(outcome == "works");
        api.Providers.Setup(p => p.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(tracker.Object);
        var project = await api.ProjectAsync();

        var (template, said) = await AddAsync(api.ProjectAdmin(project), project, Request(New(NewRepo())) with { CreateLabels = true });

        said.Should().Be(note);
        template.Should().NotBeNull();
        tracker.Verify(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
