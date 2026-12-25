using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Infrastructure.IntegrationTests.Persistence;

/// <summary>Spec 062: the open work is read from the <c>jsonb</c> payloads, which EF InMemory does not have.</summary>
[Trait("Category", "Integration")]
public sealed class OpenWorkPostgresTests(WorkItemPostgresFixture fixture) : IClassFixture<WorkItemPostgresFixture>
{
    private static ProviderConfig Connection(string id) =>
        new() { Id = id, Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitLab, DisplayName = "Code" };

    private static JobDistributionRequest Job(string repo, string issue, WorkItemTaskType type, Guid? project = null) => new()
    {
        IssueIdentifier = new IssueIdentifier(Guid.NewGuid().ToString("N")), RepoProviderConfigId = repo, IssueProviderConfigId = issue,
        InitiatedBy = "test", TaskType = type, TimeoutSeconds = 60, ProjectId = project
    };

    private async Task<OpenWork> WithAsync(WorkItemStatus status, JobDistributionRequest job, string? payload = null)
    {
        await fixture.ResetAsync();
        await using (var db = fixture.CreateDbContext())
        {
            db.WorkItems.Add(new WorkItemEntity
            {
                Id = Guid.NewGuid(), TaskType = job.TaskType, IssueIdentifier = job.IssueIdentifier.Value, IssueProviderConfigId = job.IssueProviderConfigId,
                Status = status, Payload = payload ?? JsonSerializer.Serialize(job, PipelineJsonOptions.Default), TimeoutSeconds = 60,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        return await new OpenWorkReader(fixture.CreateReplica().Factory).ReadAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(WorkItemStatus.Pending, true)]
    [InlineData(WorkItemStatus.Dispatched, true)]
    [InlineData(WorkItemStatus.Running, true)]
    [InlineData(WorkItemStatus.Succeeded, false)]
    [InlineData(WorkItemStatus.Failed, false)]
    [InlineData(WorkItemStatus.Cancelled, false)]
    public async Task OnlyAJobThatHasNotEnded_KeepsAConnection(WorkItemStatus status, bool keeps)
    {
        if (fixture.IsDockerUnavailable) return;
        fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");

        var open = await WithAsync(status, Job("repo", "issues", WorkItemTaskType.Implementation));

        (open.DeleteRefusal(Connection("repo")) is not null).Should().Be(keeps);
        (open.DeleteRefusal(Connection("issues")) is not null).Should().Be(keeps);
        open.DeleteRefusal(Connection("another")).Should().BeNull();
    }

    [Fact]
    public async Task AReview_KeepsItsRepository()
    {
        if (fixture.IsDockerUnavailable) return;

        var open = await WithAsync(WorkItemStatus.Running, Job("repo", "repo", WorkItemTaskType.Review));

        open.DeleteRefusal(Connection("repo")).Should().Contain("used by 1 queued or running job");
    }

    /// <summary>The list of the project's repositories is rebuilt when a triage is claimed; counting it would block every change.</summary>
    [Fact]
    public async Task ATriageWhoseProjectListNamesTheRepository_DoesNotKeepIt()
    {
        if (fixture.IsDockerUnavailable) return;
        var triage = Job("executor", "issues", WorkItemTaskType.Triage) with
        {
            ProjectReviewRepositories = [new RepositoryTarget { TemplateName = "Api", RepoProviderId = "repo", IssueProviderId = "issues-2", Description = "" }]
        };

        var open = await WithAsync(WorkItemStatus.Pending, triage);

        open.DeleteRefusal(Connection("repo")).Should().BeNull();
        open.DeleteRefusal(Connection("executor")).Should().NotBeNull();
    }

    [Fact]
    public async Task APayloadThatCannotBeRead_DoesNotBreakTheOthers()
    {
        if (fixture.IsDockerUnavailable) return;

        var open = await WithAsync(WorkItemStatus.Pending, Job("repo", "issues", WorkItemTaskType.Implementation), payload: "[]");

        open.Jobs.Should().BeEmpty();
    }
}
