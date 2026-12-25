using System.Net;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Spec 062 DD2 in the saves that existed before: a template and an epic tracker only name connections that exist, fit
/// their field and are global or the project's own.
/// </summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ConnectionUseInSavesTests(ConnectionsApiFactory api)
{
    private static string Templates(string projectId) => $"/projects/{projectId}/templates";

    private static PipelineJobTemplate New(ProviderConfig repo, ProviderConfig issues, string? brain = null, string? ci = null) => new()
    {
        Id = Guid.NewGuid().ToString(), Name = $"New {Guid.NewGuid():N}", RepoProviderId = repo.Id, IssueProviderId = issues.Id,
        BrainProviderId = brain, PipelineProviderId = ci
    };

    // ── Templates ───────────────────────────────────────────────────────

    [Fact]
    public async Task ATemplate_OnGlobalAndOwnConnections_IsSaved()
    {
        var project = await api.ProjectAsync();
        var template = New(
            await api.ConnectionAsync(ProviderKind.Repository, project), await api.ConnectionAsync(ProviderKind.Issue),
            (await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain)).Id, (await api.ConnectionAsync(ProviderKind.Pipeline)).Id);

        (await api.Admin.PutAsync(Templates(project), template)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await api.StoredTemplateAsync(template.Id)).Should().BeEquivalentTo(template);
    }

    [Fact]
    public async Task ATemplate_OnAConnectionThatDoesNotExist_IsRefused()
    {
        var project = await api.ProjectAsync();
        var template = New(await api.ConnectionAsync(ProviderKind.Repository), await api.ConnectionAsync(ProviderKind.Issue), brain: Guid.NewGuid().ToString());

        var response = await api.Admin.PutAsync(Templates(project), template);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be("The connection chosen for brain does not exist.");
        (await api.StoredTemplateAsync(template.Id)).Should().BeNull();
    }

    [Fact]
    public async Task ATemplate_OnAnotherProjectsConnection_IsRefused_AndTheGlobalAdminReadsWhose()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var foreign = await api.ConnectionAsync(ProviderKind.Repository, other, name: "Ledger");
        var template = New(foreign, await api.ConnectionAsync(ProviderKind.Issue));

        var response = await api.Admin.PutAsync(Templates(project), template);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be($"\"Ledger\" belongs to the project \"Payments {other[..8]}\".");
    }

    [Fact]
    public async Task ATemplate_WithABrainAsItsRepository_IsRefused()
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain, name: "Team brain");

        var response = await api.Admin.PutAsync(Templates(project), New(brain, await api.ConnectionAsync(ProviderKind.Issue)));

        (await response.TextAsync()).Should().Be("\"Team brain\" cannot be used for repository.");
    }

    [Fact]
    public async Task AStoredTemplate_OnAMissingConnection_CanBeSwitchedOff_ButNotOn()
    {
        var project = await api.ProjectAsync();
        var template = await api.TemplateAsync(project);
        await api.Store.DeleteProviderConfigAsync(template.RepoProviderId, ProviderKind.Repository, default);

        (await api.Admin.PutAsync(Templates(project), template with { Enabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        var on = await api.Admin.PutAsync(Templates(project), template);

        on.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await on.TextAsync()).Should().Be("The connection chosen for repository does not exist.");
    }

    /// <summary>The existing save keeps the operator's fields, so a project admin's old broken template stays editable.</summary>
    [Fact]
    public async Task AProjectAdmin_StillSavesTheBehaviourOfATemplateOnAForeignConnection()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync());
        var template = await api.TemplateAsync(project, repo: await api.ConnectionAsync(ProviderKind.Repository, other));

        var response = await api.ProjectAdmin(project).PutAsync(Templates(project), template with { ReviewEnabled = false });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.StoredTemplateAsync(template.Id))!.ReviewEnabled.Should().BeFalse();
    }

    // ── Epic tracker ────────────────────────────────────────────────────

    private async Task<HttpResponseMessage> SetEpicTrackerAsync(string projectId, string? tracker) => await api.Admin.PutAsync(
        "/projects", (await api.Store.GetProjectByIdAsync(projectId, default))! with { EpicIssueProviderId = tracker });

    [Fact]
    public async Task AnEpicTracker_MustBeATrackerTheProjectMayUse()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync());
        var foreign = await api.ConnectionAsync(ProviderKind.Issue, other, name: "Payments plan");
        var repository = await api.ConnectionAsync(ProviderKind.Repository, name: "Code");

        (await (await SetEpicTrackerAsync(project, Guid.NewGuid().ToString())).TextAsync()).Should().Be("The connection chosen for epic tracker does not exist.");
        (await (await SetEpicTrackerAsync(project, foreign.Id)).TextAsync()).Should().StartWith("\"Payments plan\" belongs to the project ");
        (await (await SetEpicTrackerAsync(project, repository.Id)).TextAsync()).Should().Be("\"Code\" cannot be used for epic tracker.");
        (await SetEpicTrackerAsync(project, (await api.ConnectionAsync(ProviderKind.Issue, project)).Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetEpicTrackerAsync(project, null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TwoProjects_CannotShareAnEpicTracker_ThroughTwoConnections()
    {
        var repo = $"plan-{Guid.NewGuid():N}";
        await api.ProjectAsync(epicTracker: (await api.ConnectionAsync(ProviderKind.Issue, repo: repo)).Id);
        var project = await api.ProjectAsync();

        var response = await SetEpicTrackerAsync(project, (await api.ConnectionAsync(ProviderKind.Issue, repo: repo.ToUpperInvariant())).Id);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be("This tracker is already the epic tracker of another project.");
    }

    [Fact]
    public async Task AStoredEpicTrackerThatIsMissing_DoesNotBlockTheRestOfTheProject()
    {
        var project = await api.ProjectAsync(epicTracker: Guid.NewGuid().ToString());
        var stored = (await api.Store.GetProjectByIdAsync(project, default))!;

        (await api.Admin.PutAsync("/projects", stored with { Description = "New text" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.ProjectAdmin(project).PutAsync("/projects", stored with { Description = "Newer text" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── Connections saved by the global admin ───────────────────────────

    private static ProviderConfig Draft(string? owner = null, string? id = null, RepositoryRole role = RepositoryRole.Work) => new()
    {
        Id = id ?? Guid.NewGuid().ToString(), Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "Code",
        RepositoryRole = role, OwnerProjectId = owner, Settings = ConnectionsApiFactory.GitHubSettings($"r-{Guid.NewGuid():N}", "typed-key")
    };

    [Fact]
    public async Task ANewConnection_GetsAnOwnerThatExists_AndIsLogged()
    {
        var project = await api.ProjectAsync();
        var (owned, orphan) = (Draft(project), Draft(Guid.NewGuid().ToString()));

        (await api.Admin.PutAsync("/provider-configs", owned)).StatusCode.Should().Be(HttpStatusCode.OK);
        var refused = await api.Admin.PutAsync("/provider-configs", orphan);

        (await api.StoredAsync(owned.Id))!.OwnerProjectId.Should().Be(project);
        api.LinesWith(owned.Id).Should().Equal(
            $"Connection \"{owned.Id}\" (Repository, \"GitHub\") \"added\" by \"tester\", project \"{project}\"");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.TextAsync()).Should().Be($"Project {orphan.OwnerProjectId} does not exist.");
        (await api.StoredAsync(orphan.Id)).Should().BeNull();
        api.LinesWith(orphan.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task ASaveOfAStoredConnection_KeepsItsOwner_AndIsLoggedWithIt()
    {
        var project = await api.ProjectAsync();
        var stored = await api.ConnectionAsync(ProviderKind.Repository, project);

        (await api.Admin.PutAsync("/provider-configs", Draft(owner: null, stored.Id))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await api.StoredAsync(stored.Id))!.OwnerProjectId.Should().Be(project);
        api.LinesWith(stored.Id).Should().ContainSingle().Which.Should().EndWith($"\"changed\" by \"tester\", project \"{project}\"");
    }

    [Fact]
    public async Task ACopy_GetsTheOwnerOfItsSource_WhateverTheBodySays()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync());
        var owned = await api.ConnectionAsync(ProviderKind.Repository, project);
        var global = await api.ConnectionAsync(ProviderKind.Repository);
        ProviderConfig Copy(string? owner) => new()
        {
            Id = Guid.NewGuid().ToString(), Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = "Copy", OwnerProjectId = owner,
            Settings = ConnectionsApiFactory.GitHubSettings($"copy-{Guid.NewGuid():N}", "****")
        };
        var (withoutOwner, withAnother, ofGlobal) = (Copy(null), Copy(other), Copy(other));

        (await api.Admin.PutAsync($"/provider-configs?copyFrom={owned.Id}&copyFromKind=Repository", withoutOwner)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.Admin.PutAsync($"/provider-configs?copyFrom={owned.Id}&copyFromKind=Repository", withAnother)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.Admin.PutAsync($"/provider-configs?copyFrom={global.Id}&copyFromKind=Repository", ofGlobal)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await api.StoredAsync(withoutOwner.Id))!.OwnerProjectId.Should().Be(project);
        (await api.StoredAsync(withAnother.Id))!.OwnerProjectId.Should().Be(project);
        (await api.StoredAsync(ofGlobal.Id))!.OwnerProjectId.Should().BeNull();
    }

    [Fact]
    public async Task ARepositoryInUse_DoesNotBecomeABrain()
    {
        var project = await api.ProjectAsync();
        var used = await api.ConnectionAsync(ProviderKind.Repository);
        var template = await api.TemplateAsync(project, repo: used);
        var unused = await api.ConnectionAsync(ProviderKind.Repository);

        var refused = await api.Admin.PutAsync("/provider-configs", Draft(id: used.Id, role: RepositoryRole.Brain));
        var changed = await api.Admin.PutAsync("/provider-configs", Draft(id: unused.Id, role: RepositoryRole.Brain));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.TextAsync()).Should().Be($"\"{used.DisplayName}\" keeps its role while it is in use: template \"{template.Name}\" (repository).");
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AConnectionKeepsItsKind()
    {
        var stored = await api.ConnectionAsync(ProviderKind.Issue);

        var response = await api.Admin.PutAsync("/provider-configs", Draft(id: stored.Id));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be("A connection keeps its kind.");
    }
}
