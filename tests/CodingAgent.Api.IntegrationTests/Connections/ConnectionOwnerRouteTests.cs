using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Spec 062 1.3: only the global admin changes the owner of a stored connection, and nothing in use changes hands.</summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ConnectionOwnerRouteTests(ConnectionsApiFactory api)
{
    private const string Path = "/provider-configs/owner";

    private Task<HttpResponseMessage> SetAsync(string? project, params ProviderConfig[] connections) =>
        api.Admin.PutAsync(Path, new UiConnectionOwnerRequest(connections.Select(c => c.Id).ToList(), project));

    private async Task<string?> OwnerOfAsync(ProviderConfig connection) => (await api.StoredAsync(connection.Id))!.OwnerProjectId;

    private async Task AddOpenJobAsync(JobDistributionRequest job)
    {
        await using var db = api.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = Guid.NewGuid(), TaskType = job.TaskType, IssueIdentifier = job.IssueIdentifier.Value, IssueProviderConfigId = job.IssueProviderConfigId,
            Status = WorkItemStatus.Pending, Payload = JsonSerializer.Serialize(job, PipelineJsonOptions.Default), TimeoutSeconds = 60,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ARepositoryIsHandedOver_WithItsThreeConnections_AndTakenBack()
    {
        var project = await api.ProjectAsync();
        var (repo, issues, ci) = (await api.ConnectionAsync(ProviderKind.Repository), await api.ConnectionAsync(ProviderKind.Issue), await api.ConnectionAsync(ProviderKind.Pipeline));
        await api.TemplateAsync(project, repo, issues, ci: ci.Id);

        (await SetAsync(project, repo, issues, ci)).StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var connection in new[] { repo, issues, ci })
        {
            (await OwnerOfAsync(connection)).Should().Be(project);
            api.LinesWith(connection.Id).Should().ContainSingle().Which.Should().EndWith($"\"owner changed\" by \"tester\", project \"{project}\"");
        }

        (await SetAsync(null, repo)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await OwnerOfAsync(repo)).Should().BeNull();
        (await OwnerOfAsync(issues)).Should().Be(project);
        api.LinesWith(repo.Id).Last().Should().EndWith("\"owner changed\" by \"tester\", project \"global\"");
    }

    [Fact]
    public async Task ANullAmongTheIds_IsRefused_AndNothingChangesHands()
    {
        var project = await api.ProjectAsync();
        var connection = await api.ConnectionAsync(ProviderKind.Repository);

        foreach (var ids in new string?[][] { [null], [null, "does-not-exist"], [connection.Id, null] })
        {
            var response = await api.Admin.PutAsync(Path, new UiConnectionOwnerRequest(ids!, project));

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().Contain("without its ID");
        }
        (await OwnerOfAsync(connection)).Should().BeNull();
    }

    [Fact]
    public async Task OneConnectionAnotherProjectUses_IsNamed_AndNoneChangesHands()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var repo = await api.ConnectionAsync(ProviderKind.Repository);
        var ci = await api.ConnectionAsync(ProviderKind.Pipeline, name: "Shared CI");
        await api.TemplateAsync(project, repo, ci: ci.Id);
        var foreign = await api.TemplateAsync(other, ci: ci.Id, enabled: false);

        var response = await SetAsync(project, repo, ci);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be($"\"Shared CI\" is also used by template \"{foreign.Name}\" (CI). Only one project can own a connection.");
        (await OwnerOfAsync(repo)).Should().BeNull();
        api.LinesWith(repo.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task AJobOfAnotherProject_OrASharedBrainsReview_KeepsTheOwner()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var repo = await api.ConnectionAsync(ProviderKind.Repository, name: "Code");
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain, name: "Brain");
        await AddOpenJobAsync(OpenWorkTests.Job(other, repo.Id));
        await AddOpenJobAsync(OpenWorkTests.Job(null, brain: brain.Id, issue: "consolidation", type: WorkItemTaskType.Consolidation));

        (await (await SetAsync(project, repo)).TextAsync()).Should().StartWith("\"Code\" is used by 1 queued or running job.");
        (await (await SetAsync(project, brain)).TextAsync()).Should().StartWith("\"Brain\" is used by 1 queued or running job.");
        (await SetAsync(other, repo)).StatusCode.Should().Be(HttpStatusCode.OK, "the job is that project's own");
    }

    [Fact]
    public async Task ABrainStaysTheProjects_WhileAReviewOfItWaits()
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain, name: "Team brain");
        await AddOpenJobAsync(OpenWorkTests.Job(project, brain: brain.Id, issue: "consolidation", type: WorkItemTaskType.Consolidation));

        var response = await SetAsync(null, brain);

        (await response.TextAsync()).Should().StartWith("\"Team brain\" is used by 1 queued or running job.");
        (await OwnerOfAsync(brain)).Should().Be(project);
    }

    [Fact]
    public async Task UnknownProjectsAndConnections_AreRefused()
    {
        var connection = await api.ConnectionAsync(ProviderKind.Repository);
        var (noProject, noConnection) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        (await (await SetAsync(noProject, connection)).TextAsync()).Should().Be($"Project {noProject} does not exist.");
        (await (await api.Admin.PutAsync(Path, new UiConnectionOwnerRequest([connection.Id, noConnection], await api.ProjectAsync()))).TextAsync())
            .Should().Be($"Connection {noConnection} does not exist.");
        (await (await api.Admin.PutAsync(Path, new UiConnectionOwnerRequest([], null))).TextAsync()).Should().Be("No connection is named.");
        (await OwnerOfAsync(connection)).Should().BeNull();
    }

    [Fact]
    public async Task OnlyTheGlobalAdmin_ChangesAnOwner()
    {
        var project = await api.ProjectAsync();
        var connection = await api.ConnectionAsync(ProviderKind.Repository, project);
        var request = new UiConnectionOwnerRequest([connection.Id], null);

        (await api.ProjectAdmin(project).PutAsync(Path, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await api.ClientFor(TestUserTokens.Global(AccessRole.Operator)).PutAsync(Path, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await OwnerOfAsync(connection)).Should().Be(project);
    }
}
