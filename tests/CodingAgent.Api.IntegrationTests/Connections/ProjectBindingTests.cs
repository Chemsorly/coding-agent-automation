using System.Net;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Spec 062 3.2–3.5, 6.1–6.3: what a project admin sets on a repository of their project and as its epic tracker, with and
/// without owning the connections.
/// </summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ProjectBindingTests(ConnectionsApiFactory api)
{
    private static UiRepositoryBinding BindingOf(PipelineJobTemplate t) => new(t.BrainProviderId, t.BrainReadOnly, t.PipelineProviderId, t.RequiredLabels, t.Enabled);

    private static Task<HttpResponseMessage> BindAsync(HttpClient client, string project, string template, UiRepositoryBinding binding) =>
        client.PutAsync($"/projects/{project}/repositories/{template}/binding", binding);

    private static Task<HttpResponseMessage> RemoveAsync(HttpClient client, string project, string template) =>
        client.DeleteAsync($"/api/ui/settings/projects/{project}/repositories/{template}");

    private static Task<HttpResponseMessage> SetEpicsAsync(HttpClient client, string project, string? connection) =>
        client.PutAsync($"/projects/{project}/epic-tracker", new UiEpicTrackerRequest(connection));

    private static async Task ShouldRefuseAsync(HttpResponseMessage response, string expected)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be(expected);
    }

    /// <summary>A repository of the project on connections it owns, or that the global admin added.</summary>
    private async Task<PipelineJobTemplate> RepositoryAsync(string project, bool isOwned, string? brain = null, string? ci = null, bool enabled = true)
    {
        var owner = isOwned ? project : null;
        return await api.TemplateAsync(project, await api.ConnectionAsync(ProviderKind.Repository, owner),
            await api.ConnectionAsync(ProviderKind.Issue, owner), brain, ci, enabled);
    }

    private async Task<string?> EpicsOfAsync(string project) => (await api.Store.GetProjectByIdAsync(project, default))!.EpicIssueProviderId;

    // ── Who ─────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ProjectConnectionRouteTests.Roles), MemberType = typeof(ProjectConnectionRouteTests))]
    [IdorCase("PUT /api/ui/settings/projects/{projectId}/repositories/{templateId}/binding")]
    [IdorCase("DELETE /api/ui/settings/projects/{projectId}/repositories/{templateId}")]
    [IdorCase("PUT /api/ui/settings/projects/{projectId}/epic-tracker")]
    public async Task EveryRoute_IsForTheAdminsOfItsProject(string role, HttpStatusCode expected)
    {
        var project = await api.ProjectAsync();
        var template = await RepositoryAsync(project, isOwned: true);
        var epics = await api.ConnectionAsync(ProviderKind.Issue, project);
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

        (await BindAsync(client, project, template.Id, BindingOf(template) with { StackLabels = ["dotnet"] })).StatusCode.Should().Be(expected);
        (await SetEpicsAsync(client, project, epics.Id)).StatusCode.Should().Be(expected);
        (await RemoveAsync(client, project, template.Id)).StatusCode.Should().Be(expected);

        var changed = expected == HttpStatusCode.OK;
        (await EpicsOfAsync(project)).Should().Be(changed ? epics.Id : null);
        (await api.StoredTemplateAsync(template.Id) is null).Should().Be(changed);
    }

    [Fact]
    [IdorCase("PUT /api/ui/settings/projects/{projectId}/repositories/{templateId}/binding")]
    [IdorCase("DELETE /api/ui/settings/projects/{projectId}/repositories/{templateId}")]
    public async Task ARepositoryOfAnotherProject_DoesNotExist_UnderTheOwnProjectsPath()
    {
        var project = await api.ProjectAsync();
        var other = await api.ProjectAsync();
        var theirs = await RepositoryAsync(other, isOwned: true);

        foreach (var client in new[] { api.ProjectAdmin(project), api.Admin })
        {
            (await BindAsync(client, project, theirs.Id, BindingOf(theirs) with { Enabled = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await RemoveAsync(client, project, theirs.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        (await api.StoredTemplateAsync(theirs.Id)).Should().BeEquivalentTo(theirs);
        var gone = Guid.NewGuid().ToString();
        (await SetEpicsAsync(api.ProjectAdmin(gone), gone, null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ── Binding ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrainCiAndLabels_AreTheProjectAdmins_AndEnabledOnlyOnOwnedConnections(bool isOwned)
    {
        var project = await api.ProjectAsync();
        var template = await RepositoryAsync(project, isOwned);
        await api.Store.SaveTemplateAsync(project, template with { Secrets = new() { ["A"] = "secret" }, SteeringContent = "text" }, default);
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);
        var ci = await api.ConnectionAsync(ProviderKind.Pipeline, project);

        var response = await BindAsync(api.ProjectAdmin(project), project, template.Id, new UiRepositoryBinding(brain.Id, true, ci.Id, [" dotnet ", "DOTNET"], false));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.StoredTemplateAsync(template.Id)).Should().BeEquivalentTo(template with
        {
            BrainProviderId = brain.Id, BrainReadOnly = true, PipelineProviderId = ci.Id, RequiredLabels = ["dotnet"], Enabled = !isOwned,
            Secrets = new() { ["A"] = "secret" }, SteeringContent = "text"
        });
    }

    [Fact]
    public async Task ABrain_IsAnyGlobalOneOrTheProjects_AndCiOnlyTheProjects()
    {
        const string noBrain = "The connection chosen for brain does not exist.";
        const string noCi = "The connection chosen for CI does not exist.";
        var project = await api.ProjectAsync();
        var other = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        var template = await RepositoryAsync(project, isOwned: true);
        var binding = BindingOf(template);
        async Task<string> NewAsync(ProviderKind kind, string? owner, RepositoryRole role = RepositoryRole.Work) => (await api.ConnectionAsync(kind, owner, role)).Id;

        (await BindAsync(admin, project, template.Id, binding with { BrainId = await NewAsync(ProviderKind.Repository, project, RepositoryRole.Brain) }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var id in new[] { await NewAsync(ProviderKind.Repository, other, RepositoryRole.Brain), await NewAsync(ProviderKind.Repository, null), Guid.NewGuid().ToString() })
            await ShouldRefuseAsync(await BindAsync(admin, project, template.Id, binding with { BrainId = id }), noBrain);
        foreach (var id in new[] { await NewAsync(ProviderKind.Pipeline, other), await NewAsync(ProviderKind.Pipeline, null), Guid.NewGuid().ToString() })
            await ShouldRefuseAsync(await BindAsync(admin, project, template.Id, binding with { CiId = id }), noCi);

        api.LinesWith(project).Count(l => l.Contains("\"foreign connection\"")).Should().Be(3, "the brain of another project, their CI, the global CI");
    }

    /// <summary>Jobs and the scope of a brain review compare IDs as text, so a template names a connection as it is stored.</summary>
    [Fact]
    public async Task AnIdInAnotherSpelling_IsStoredAsTheConnectionHasIt()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        var template = await RepositoryAsync(project, isOwned: true);
        var (brain, ci, epics) = (await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain),
            await api.ConnectionAsync(ProviderKind.Pipeline, project), await api.ConnectionAsync(ProviderKind.Issue, project));

        (await BindAsync(admin, project, template.Id, BindingOf(template) with { BrainId = brain.Id.ToUpperInvariant(), CiId = ci.Id.ToUpperInvariant() }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetEpicsAsync(admin, project, epics.Id.ToUpperInvariant())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync($"/projects/{project}/repositories", new UiAddRepositoryRequest
        {
            Name = "Second", BrainId = brain.Id.ToUpperInvariant(), CreateLabels = false,
            Repository = new UiConnectionPart((await api.ConnectionAsync(ProviderKind.Repository, project)).Id, false, null),
            IssueTracker = new UiConnectionPart(null, true, null)
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await api.StoredTemplateAsync(template.Id);
        (stored!.BrainProviderId, stored.PipelineProviderId, await EpicsOfAsync(project)).Should().Be((brain.Id, ci.Id, epics.Id));
        (await api.Store.LoadTemplatesForProjectAsync(project, default)).Should().OnlyContain(t => t.BrainProviderId == brain.Id);
    }

    [Fact]
    public async Task WhatTheGlobalAdminSet_Stays_AndABrokenBrainDoesNotBlockTheRest()
    {
        var project = await api.ProjectAsync();
        var ci = await api.ConnectionAsync(ProviderKind.Pipeline);
        var template = await RepositoryAsync(project, isOwned: true, brain: Guid.NewGuid().ToString(), ci: ci.Id);
        var admin = api.ProjectAdmin(project);

        (await BindAsync(admin, project, template.Id, BindingOf(template) with { StackLabels = ["dotnet"] })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.StoredTemplateAsync(template.Id))!.PipelineProviderId.Should().Be(ci.Id);

        (await BindAsync(admin, project, template.Id, BindingOf(template) with { CiId = null, Enabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldRefuseAsync(await BindAsync(admin, project, template.Id, BindingOf(template) with { Enabled = false }), "The connection chosen for CI does not exist.");
        await ShouldRefuseAsync(await BindAsync(admin, project, template.Id, BindingOf(template) with { CiId = null }), "The connection chosen for brain does not exist.");
    }

    [Fact]
    public async Task SwitchingOn_MeetsTheRulesAcrossProjects_WithoutNamingTheOther()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        var taken = await RepositoryAsync(project, isOwned: true, enabled: false);
        var sameRepo = await api.ConnectionAsync(ProviderKind.Repository, repo: (await api.StoredAsync(taken.RepoProviderId))!.Settings["repo"]);
        await api.TemplateAsync(await api.ProjectAsync("Payments"), sameRepo, name: "Ledger");
        var polled = await RepositoryAsync(project, isOwned: true, enabled: false);
        var sameTracker = await api.ConnectionAsync(ProviderKind.Issue, repo: (await api.StoredAsync(polled.IssueProviderId))!.Settings["repo"]);
        await api.ProjectAsync("Payments", epicTracker: sameTracker.Id);

        await ShouldRefuseAsync(await BindAsync(admin, project, taken.Id, BindingOf(taken) with { Enabled = true }),
            "This repository is already connected in another project. Ask a global admin.");
        await ShouldRefuseAsync(await BindAsync(admin, project, polled.Id, BindingOf(polled) with { Enabled = true }),
            "This tracker is already used in another project.");
        (await BindAsync(admin, project, polled.Id, BindingOf(polled) with { StackLabels = ["dotnet"] })).StatusCode.Should().Be(HttpStatusCode.OK, "it stays off");
    }

    // ── Triage, on the Behaviour card ───────────────────────────────────

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Triage_IsTheProjectAdmins_WhenTheProjectOwnsBothConnections(bool ownsRepository, bool ownsTracker, bool expected)
    {
        var project = await api.ProjectAsync();
        var template = await api.TemplateAsync(project, await api.ConnectionAsync(ProviderKind.Repository, ownsRepository ? project : null),
            await api.ConnectionAsync(ProviderKind.Issue, ownsTracker ? project : null));

        (await api.ProjectAdmin(project).PutAsync($"/projects/{project}/templates", template with { TriageEnabled = true, Enabled = false, BrainReadOnly = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await api.StoredTemplateAsync(template.Id)).Should().BeEquivalentTo(template with { TriageEnabled = expected });
    }

    // ── Remove ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ARepository_IsRemovedOnlyWhenTheProjectOwnsItsConnection_AndItsConnectionsStay()
    {
        var project = await api.ProjectAsync();
        var (own, global) = (await RepositoryAsync(project, isOwned: true), await RepositoryAsync(project, isOwned: false));
        var admin = api.ProjectAdmin(project);

        (await RemoveAsync(admin, project, own.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldRefuseAsync(await RemoveAsync(admin, project, global.Id),
            "Only a global admin can remove this repository, because the project does not own its repository connection.");

        (await api.Store.GetProjectByIdAsync(project, default))!.TemplateIds.Should().Equal(global.Id);
        (await api.StoredAsync(own.RepoProviderId)).Should().NotBeNull();
        (await api.StoredAsync(own.IssueProviderId)).Should().NotBeNull();
    }

    // ── Epic tracker ────────────────────────────────────────────────────

    [Fact]
    public async Task TheEpicTracker_IsOneTheProjectOwns_OrNone()
    {
        const string unknown = "The connection chosen for epic tracker does not exist.";
        var stored = await api.ConnectionAsync(ProviderKind.Issue);
        var project = await api.ProjectAsync(epicTracker: stored.Id);
        var (own, global, notATracker) = (await api.ConnectionAsync(ProviderKind.Issue, project), await api.ConnectionAsync(ProviderKind.Issue),
            await api.ConnectionAsync(ProviderKind.Pipeline, project, name: "Builds"));
        var admin = api.ProjectAdmin(project);

        (await SetEpicsAsync(admin, project, stored.Id)).StatusCode.Should().Be(HttpStatusCode.OK, "what the global admin set may stay");
        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, global.Id), unknown);
        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, (await api.ConnectionAsync(ProviderKind.Issue, await api.ProjectAsync())).Id), unknown);
        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, Guid.NewGuid().ToString()), unknown);
        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, notATracker.Id), "\"Builds\" cannot be used for epic tracker.");
        (await EpicsOfAsync(project)).Should().Be(stored.Id);

        (await SetEpicsAsync(admin, project, own.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EpicsOfAsync(project)).Should().Be(own.Id);
        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, stored.Id), unknown);
        (await SetEpicsAsync(admin, project, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EpicsOfAsync(project)).Should().BeNull();
    }

    [Fact]
    public async Task ATrackerAnotherProjectUses_IsNoEpicTracker()
    {
        var project = await api.ProjectAsync();
        var admin = api.ProjectAdmin(project);
        async Task<string> SameAsync(ProviderConfig theirs) => (await api.ConnectionAsync(ProviderKind.Issue, project, repo: theirs.Settings["repo"])).Id;
        var (theirEpics, theirTracker) = (await api.ConnectionAsync(ProviderKind.Issue), await api.ConnectionAsync(ProviderKind.Issue));
        await api.TemplateAsync(await api.ProjectAsync("Payments", epicTracker: theirEpics.Id), issues: theirTracker);

        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, await SameAsync(theirEpics)), "This tracker is already the epic tracker of another project.");
        var tracker = await SameAsync(theirTracker);
        await ShouldRefuseAsync(await SetEpicsAsync(admin, project, tracker), "This tracker is already used in another project.");
        (await SetEpicsAsync(api.Admin, project, tracker)).StatusCode.Should().Be(HttpStatusCode.OK, "the operator decides that");
    }

    [Fact]
    public async Task TheBehaviourSave_DoesNotNameTheOtherProjectsRepository()
    {
        var project = await api.ProjectAsync();
        var repo = await api.ConnectionAsync(ProviderKind.Repository);
        var same = await api.ConnectionAsync(ProviderKind.Repository, repo: repo.Settings["repo"]);
        await api.TemplateAsync(await api.ProjectAsync("Payments"), repo, name: "Ledger");
        var template = await api.TemplateAsync(project, same);

        await ShouldRefuseAsync(await api.ProjectAdmin(project).PutAsync($"/projects/{project}/templates", template with { SteeringContent = "x" }),
            "This repository is already connected in another project. Ask a global admin.");
    }
}
