using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Spec 062 7.1–7.3: a repository's connections move with it, and a deleted project's go to the Default project.</summary>
[Collection(ConnectionsCollection.Name)]
public sealed class TemplateMoveTests(ConnectionsApiFactory api)
{
    private async Task<HttpResponseMessage> MoveAsync(string templateId, string target, string? source = null) =>
        await api.Admin.PostAsync("/templates/move", new { SourceProjectId = source ?? Guid.NewGuid().ToString(), TargetProjectId = target, TemplateId = templateId });

    private async Task<string?> OwnerOfAsync(ProviderConfig connection) => (await api.StoredAsync(connection.Id))!.OwnerProjectId;

    private async Task<bool> IsInAsync(string projectId, string templateId) =>
        (await api.Store.GetProjectByIdAsync(projectId, default))!.TemplateIds.Contains(templateId);

    [Fact]
    public async Task OwnConnections_MoveWithTheRepository_AndGlobalOnesStay()
    {
        var (source, target) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var repo = await api.ConnectionAsync(ProviderKind.Repository, source);
        var issues = await api.ConnectionAsync(ProviderKind.Issue, source);
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);
        var template = await api.TemplateAsync(source, repo, issues, brain.Id);

        (await MoveAsync(template.Id, target)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await IsInAsync(target, template.Id)).Should().BeTrue();
        (await OwnerOfAsync(repo)).Should().Be(target);
        (await OwnerOfAsync(issues)).Should().Be(target);
        (await OwnerOfAsync(brain)).Should().BeNull();
        api.LinesWith(repo.Id).Should().Equal(
            $"Connection \"{repo.Id}\" (Repository, \"GitHub\") \"moved\" by \"tester\", project \"{target}\"");
        api.LinesWith(brain.Id).Should().BeEmpty();
    }

    public static TheoryData<string, string> Shared => new()
    {
        { "brain", "template \"{0}\" (brain). Choose another brain for this repository first." },
        { "ci", "template \"{0}\" (CI). Choose another CI for this repository first." },
        { "repository", "template \"{0}\" (repository). Remove the other template first." },
        { "tracker", "template \"{0}\" (issue tracker). Remove the other template first." },
    };

    [Theory, MemberData(nameof(Shared))]
    public async Task AConnectionAnotherTemplateUses_KeepsTheRepositoryWhereItIs(string field, string ending)
    {
        var (source, target) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var shared = field switch
        {
            "brain" => await api.ConnectionAsync(ProviderKind.Repository, source, RepositoryRole.Brain, name: "Shared one"),
            "ci" => await api.ConnectionAsync(ProviderKind.Pipeline, source, name: "Shared one"),
            "repository" => await api.ConnectionAsync(ProviderKind.Repository, source, name: "Shared one"),
            _ => await api.ConnectionAsync(ProviderKind.Issue, source, name: "Shared one"),
        };
        Task<PipelineJobTemplate> OnSharedAsync(bool enabled) => api.TemplateAsync(source,
            field == "repository" ? shared : null, field == "tracker" ? shared : null,
            field == "brain" ? shared.Id : null, field == "ci" ? shared.Id : null, enabled);
        var (moving, other) = (await OnSharedAsync(true), await OnSharedAsync(false));

        var response = await MoveAsync(moving.Id, target);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be(
            "The connection \"Shared one\" moves with this repository, but is also used by " + string.Format(ending, other.Name));
        (await IsInAsync(source, moving.Id)).Should().BeTrue();
        (await OwnerOfAsync(shared)).Should().Be(source);
    }

    [Fact]
    public async Task TheEpicTrackerOfTheOldProject_KeepsTheRepositoryWhereItIs()
    {
        var target = await api.ProjectAsync("Payments");
        var source = await api.ProjectAsync();
        var tracker = await api.ConnectionAsync(ProviderKind.Issue, source, name: "Plan");
        var project = (await api.Store.GetProjectByIdAsync(source, default))!;
        await api.Store.SaveProjectAsync(project with { EpicIssueProviderId = tracker.Id }, default);
        var template = await api.TemplateAsync(source, issues: tracker);

        var response = await MoveAsync(template.Id, target);

        (await response.TextAsync()).Should().Be(
            $"The connection \"Plan\" moves with this repository, but is also used by project \"{project.Name}\" (epic tracker). Change the epic tracker of the project first.");
    }

    private async Task AddOpenJobAsync(string? project, PipelineJobTemplate template)
    {
        var job = OpenWorkTests.Job(project, template.RepoProviderId, template.IssueProviderId);
        await using var db = api.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = Guid.NewGuid(), TaskType = job.TaskType, IssueIdentifier = job.IssueIdentifier.Value, IssueProviderConfigId = job.IssueProviderConfigId,
            Status = WorkItemStatus.Pending, Payload = JsonSerializer.Serialize(job, PipelineJsonOptions.Default), TimeoutSeconds = 60,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("source", true)]
    [InlineData("deleted", true)]
    [InlineData("target", false)]
    [InlineData("third", false)]
    public async Task OpenJobs_OfTheOldOrOfADeletedProject_KeepTheRepositoryWhereItIs(string jobProject, bool refused)
    {
        var (source, target, third) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"), await api.ProjectAsync("Third"));
        var template = await api.TemplateAsync(source, repo: await api.ConnectionAsync(ProviderKind.Repository, source, name: "Code"));
        await AddOpenJobAsync(jobProject switch
        {
            "source" => source, "target" => target, "third" => third, _ => Guid.NewGuid().ToString()
        }, template);

        var response = await MoveAsync(template.Id, target);

        response.StatusCode.Should().Be(refused ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        if (refused)
            (await response.TextAsync()).Should().StartWith("\"Code\" is used by 1 queued or running job.");
        (await IsInAsync(source, template.Id)).Should().Be(refused);
    }

    /// <summary>The rule compares the state after the move, in which the moving connections belong to the target.</summary>
    [Fact]
    public async Task TheRulesHoldInTheTargetProject()
    {
        var (source, target) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var repo = $"twice-{Guid.NewGuid():N}";
        var existing = await api.TemplateAsync(target, repo: await api.ConnectionAsync(ProviderKind.Repository, target, repo: repo));
        var moving = await api.TemplateAsync(source, repo: await api.ConnectionAsync(ProviderKind.Repository, source, repo: repo));
        var broken = await api.TemplateAsync(source, brain: Guid.NewGuid().ToString());

        var twice = await MoveAsync(moving.Id, target);
        var missing = await MoveAsync(broken.Id, target);

        (await twice.TextAsync()).Should().Be(
            $"The repository is already used by the enabled template \"{existing.Name}\". A repository belongs to one enabled template.");
        (await missing.TextAsync()).Should().Be("The connection chosen for brain does not exist.");
    }

    [Fact]
    public async Task ADeletedProject_LeavesItsConnectionsToTheDefaultProject()
    {
        var project = await api.ProjectAsync();
        var (used, unused, other) = (await api.ConnectionAsync(ProviderKind.Repository, project), await api.ConnectionAsync(ProviderKind.Pipeline, project),
            await api.ConnectionAsync(ProviderKind.Repository));
        await api.TemplateAsync(project, repo: used);

        (await api.Admin.DeleteAsync($"/api/ui/settings/projects/{project}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await OwnerOfAsync(used)).Should().Be(WellKnownIds.DefaultProjectId);
        (await OwnerOfAsync(unused)).Should().Be(WellKnownIds.DefaultProjectId);
        (await OwnerOfAsync(other)).Should().BeNull();
        api.LinesWith(used.Id).Should().ContainSingle().Which.Should().EndWith($"\"moved\" by \"tester\", project \"{WellKnownIds.DefaultProjectId}\"");
    }
}
