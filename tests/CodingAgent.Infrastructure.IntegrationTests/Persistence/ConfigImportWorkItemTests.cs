using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace CodingAgent.Infrastructure.IntegrationTests.Persistence;

/// <summary>
/// A configuration import keeps the project of the work items. The foreign key is ON DELETE SET NULL, which EF InMemory
/// ignores, so the import handler runs against PostgreSQL here.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConfigImportWorkItemTests : IClassFixture<WorkItemPostgresFixture>
{
    private readonly WorkItemPostgresFixture _fixture;

    public ConfigImportWorkItemTests(WorkItemPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private static WorkItemEntity Item(string issue, WorkItemStatus status, Guid projectId) => new()
    {
        Id = Guid.NewGuid(),
        TaskType = WorkItemTaskType.Implementation,
        IssueIdentifier = issue,
        IssueProviderConfigId = "ip",
        Status = status,
        Payload = "{}",
        AgentSelector = "",
        TimeoutSeconds = 3600,
        CreatedAt = DateTimeOffset.UtcNow,
        ProjectId = projectId,
    };

    [Fact]
    public async Task ImportConfig_KeepsTheProjectOfWorkItems_UnlessTheBundleLacksIt()
    {
        if (_fixture.IsDockerUnavailable) return;
        _fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");
        var keptId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        var addedId = Guid.NewGuid();
        var running = Item("running", WorkItemStatus.Running, keptId);
        var pending = Item("pending", WorkItemStatus.Pending, keptId);
        var ofMissing = Item("of-missing", WorkItemStatus.Pending, missingId);
        await using (var db = _fixture.CreateDbContext())
        {
            db.Projects.AddRange(
                new ProjectEntity { Id = keptId, Name = "Shop", Enabled = true, Description = "Old text" },
                new ProjectEntity { Id = missingId, Name = "Warehouse", Enabled = true });
            db.WorkItems.AddRange(running, pending, ofMissing);
            await db.SaveChangesAsync();
        }
        // The kept project takes the name of the one that is deleted in the same save.
        var bundle = new ConfigBundle
        {
            Projects =
            [
                new ProjectDto { Id = keptId, Name = "Warehouse", Enabled = false },
                new ProjectDto { Id = addedId, Name = "Billing", Enabled = true },
            ],
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(bundle);
        var file = new FormFile(new MemoryStream(json), 0, json.Length, "file", "config.json");
        var (factory, lockProvider) = _fixture.CreateReplica();

        var result = await ConfigEndpoints.ImportConfigAsync(
            file, factory, Mock.Of<IConfigurationStore>(), lockProvider, JobTemplateStore.CreateEmpty(), CancellationToken.None);

        result.Should().BeOfType<Ok<ImportExportResult>>();
        await using var read = _fixture.CreateDbContext();
        var projectOf = await read.WorkItems.AsNoTracking().ToDictionaryAsync(w => w.Id, w => w.ProjectId);
        projectOf[running.Id].Should().Be(keptId, "a running work item keeps its project");
        projectOf[pending.Id].Should().Be(keptId, "a queued work item keeps its project");
        projectOf[ofMissing.Id].Should().BeNull("its project is not in the bundle and was deleted");
        var projects = await read.Projects.AsNoTracking().ToDictionaryAsync(p => p.Id);
        projects.Keys.Should().BeEquivalentTo(new[] { keptId, addedId });
        projects[keptId].Name.Should().Be("Warehouse");
        projects[keptId].Enabled.Should().BeFalse();
        projects[keptId].Description.Should().BeNull("the bundle has no description");
    }
}
