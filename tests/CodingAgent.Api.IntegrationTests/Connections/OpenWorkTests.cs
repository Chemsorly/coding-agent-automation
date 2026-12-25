using System.Net;
using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline.Models;
using System.Text.Json;
using CodingAgent.Pipeline;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Spec 062 DD3, "Open work": what queued and running jobs forbid.</summary>
[Collection(ConnectionsCollection.Name)]
public sealed class OpenWorkTests(ConnectionsApiFactory api)
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Payments = "0a620000-0000-4000-8000-00000000000b";
    private const string Deleted = "0a620000-0000-4000-8000-00000000000c";

    private static readonly ProviderConfig Repo = new() { Id = "repo", DisplayName = "Code", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub };
    private static readonly ProviderConfig Brain = new() { Id = "brain", DisplayName = "Brain", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub };
    private static readonly PipelineProject[] Projects = [new() { Id = Shop, Name = "Shop" }, new() { Id = Payments, Name = "Payments" }];

    private const string OneJob =
        "is used by 1 queued or running job. Switch the repository off, then cancel it or wait until it has ended.";

    internal static JobDistributionRequest Job(
        string? project, string repo = "repo", string issue = "issues", string? brain = null, string? ci = null,
        WorkItemTaskType type = WorkItemTaskType.Implementation) => new()
    {
        IssueIdentifier = new IssueIdentifier(Guid.NewGuid().ToString("N")), RepoProviderConfigId = repo, IssueProviderConfigId = issue,
        BrainProviderConfigId = brain, PipelineProviderConfigId = ci, ProjectId = project is null ? null : Guid.Parse(project),
        InitiatedBy = "test", TaskType = type, TimeoutSeconds = 60,
        ConsolidationRunType = type == WorkItemTaskType.Consolidation ? ConsolidationRunType.BrainConsolidation : null
    };

    private static JobDistributionRequest BrainReview(string? project) =>
        Job(project, issue: "consolidation", brain: "brain", type: WorkItemTaskType.Consolidation);

    private static OpenWork Open(params JobDistributionRequest[] jobs) => new(jobs
        .Select(j => new OpenJob(j.ProjectId?.ToString(), JobConnections.IsBrainReview(j), JobConnections.Of(j))).ToList());

    // ── The rules ───────────────────────────────────────────────────────

    [Fact]
    public void AJob_NamesItsFourConnections_AndABrainReviewOnlyTheBrain()
    {
        JobConnections.Of(Job(Shop, brain: "brain", ci: "ci")).Should().Equal("repo", "issues", "brain", "ci");
        JobConnections.Of(Job(Shop, issue: "repo", type: WorkItemTaskType.Review)).Should().Equal(["repo"], "a review's tracker field holds the repository");
        JobConnections.Of(BrainReview(Shop)).Should().Equal("brain");
    }

    [Fact]
    public void ADelete_IsRefusedByAnyJob()
    {
        Open(Job(null)).DeleteRefusal(Repo).Should().Be($"\"Code\" {OneJob}");
        Open(Job(Shop), Job(Payments)).DeleteRefusal(Repo).Should().Be(
            "\"Code\" is used by 2 queued or running jobs. Switch the repository off, then cancel them or wait until they have ended.");
        Open(BrainReview(null)).DeleteRefusal(Repo).Should().BeNull("the repository a brain review carries does not count");
        Open(BrainReview(null)).DeleteRefusal(Brain).Should().Be($"\"Brain\" {OneJob}");
        Open().DeleteRefusal(Repo).Should().BeNull();
    }

    [Theory]
    [InlineData(Shop, false)]
    [InlineData(Payments, true)]
    [InlineData(null, true)]
    public void AnOwnerChangeToAProject_IsRefusedByJobsOfOthersAndOfNone(string? jobProject, bool refused)
    {
        (Open(Job(jobProject)).OwnerRefusal(Repo, Shop) is not null).Should().Be(refused);
        (Open(BrainReview(jobProject)).OwnerRefusal(Brain, Shop) is not null).Should().Be(refused);
    }

    [Fact]
    public void AnOwnerChangeToGlobal_IsRefusedOnlyByAProjectsReviewOfThisBrain()
    {
        Open(BrainReview(Shop)).OwnerRefusal(Brain, null).Should().Be($"\"Brain\" {OneJob}");
        Open(BrainReview(null), Job(Shop, brain: "brain")).OwnerRefusal(Brain, null).Should().BeNull();
    }

    [Theory]
    [InlineData(Shop, true)]
    [InlineData(Deleted, true)]
    [InlineData(Payments, false)]
    [InlineData(null, false)]
    public void AMove_IsRefusedByJobsOfTheOldProject_AndOfADeletedOne(string? jobProject, bool refused) =>
        (Open(Job(jobProject)).MoveRefusal([Brain, Repo], Shop, Projects) is not null).Should().Be(refused);

    // ── Deleting through the API ────────────────────────────────────────

    private async Task AddWorkItemAsync(JobDistributionRequest job, WorkItemStatus status)
    {
        await using var db = api.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = Guid.NewGuid(), TaskType = job.TaskType, IssueIdentifier = job.IssueIdentifier.Value, IssueProviderConfigId = job.IssueProviderConfigId,
            Status = status, Payload = JsonSerializer.Serialize(job, PipelineJsonOptions.Default), TimeoutSeconds = 60, CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(WorkItemStatus.Pending)]
    [InlineData(WorkItemStatus.Dispatched)]
    [InlineData(WorkItemStatus.Running)]
    public async Task ADeleteWhileAJobRuns_IsRefused_AndKeepsTheConnection(WorkItemStatus status)
    {
        var connection = await api.ConnectionAsync(ProviderKind.Repository, name: "Code");
        await AddWorkItemAsync(Job(null, repo: connection.Id), status);

        var response = await api.Admin.DeleteAsync($"/api/ui/settings/provider-configs/{connection.Id}?kind=Repository");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.TextAsync()).Should().Be($"\"Code\" {OneJob}");
        (await api.StoredAsync(connection.Id)).Should().NotBeNull();
        api.LinesWith(connection.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task ADeleteAfterTheJobEnded_Succeeds_AndIsLogged()
    {
        var project = await api.ProjectAsync();
        var connection = await api.ConnectionAsync(ProviderKind.Repository, project);
        await AddWorkItemAsync(Job(project, repo: connection.Id), WorkItemStatus.Failed);

        (await api.Admin.DeleteAsync($"/api/ui/settings/provider-configs/{connection.Id}?kind=Repository")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await api.StoredAsync(connection.Id)).Should().BeNull();
        api.LinesWith(connection.Id).Should().Equal(
            $"Connection \"{connection.Id}\" (Repository, \"GitHub\") \"deleted\" by \"tester\", project \"{project}\"");
    }
}
