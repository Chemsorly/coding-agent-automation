using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.IntegrationTests.Persistence;

/// <summary>
/// Spec 062: the owner project of a connection on a real PostgreSQL, where a save is one transaction and the column has
/// its own type.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConnectionOwnerPostgresTests(WorkItemPostgresFixture fixture) : IClassFixture<WorkItemPostgresFixture>
{
    private PostgresConfigurationStore Store() => new(fixture.CreateReplica().Factory);

    private static ProviderConfig Connection(Guid id, Guid? owner, string name = "Shop", ProviderKind kind = ProviderKind.Repository) => new()
    {
        Id = id.ToString(),
        Kind = kind,
        ProviderType = ProviderTypes.GitHub,
        DisplayName = name,
        OwnerProjectId = owner?.ToString()
    };

    /// <summary>The save of an API replica of the previous release: it writes the row without knowing the column.</summary>
    [Fact]
    public async Task ASaveByCodeThatDoesNotKnowTheOwner_KeepsIt()
    {
        if (fixture.IsDockerUnavailable) return;
        fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");
        var (id, owner) = (Guid.NewGuid(), Guid.NewGuid());
        await Store().SaveProviderConfigAsync(Connection(id, owner), CancellationToken.None);

        await using (var db = fixture.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""UPDATE "ProviderConfigs" SET "DisplayName" = 'Renamed', "Configuration" = jsonb_set("Configuration", ARRAY['displayName'], '"Renamed"') WHERE "Id" = {id}""");
        }

        var stored = await Store().GetProviderConfigByIdAsync(id.ToString(), ProviderKind.Repository, CancellationToken.None);
        stored!.DisplayName.Should().Be("Renamed");
        stored.OwnerProjectId.Should().Be(owner.ToString());
    }

    [Fact]
    public async Task ANewConnectionWithTheIdOfAStoredOneOfAnotherKind_IsRefused()
    {
        if (fixture.IsDockerUnavailable) return;
        var id = Guid.NewGuid();
        await Store().SaveProviderConfigAsync(Connection(id, null, "Global brain"), CancellationToken.None);

        var save = () => Store().SaveProviderConfigAsync(Connection(id, Guid.NewGuid(), "Mine", ProviderKind.Issue), CancellationToken.None);

        await save.Should().ThrowAsync<ArgumentException>();
        var stored = await Store().GetProviderConfigByIdAsync(id.ToString(), ProviderKind.Repository, CancellationToken.None);
        stored!.DisplayName.Should().Be("Global brain");
        stored.OwnerProjectId.Should().BeNull();
    }

    // ── Several rows in one save ────────────────────────────────────────

    private ConnectionStore Connections() => new(fixture.CreateReplica().Factory);

    private async Task<Guid> ProjectAsync()
    {
        var id = Guid.NewGuid();
        await Store().SaveProjectAsync(new PipelineProject { Id = id.ToString(), Name = $"Project {id:N}" }, CancellationToken.None);
        return id;
    }

    private static PipelineJobTemplate Template(ProviderConfig repo, ProviderConfig issues, string? id = null) =>
        new() { Id = id ?? Guid.NewGuid().ToString(), Name = "Api", RepoProviderId = repo.Id, IssueProviderId = issues.Id };

    private async Task<List<Guid>> StoredAsync(params ProviderConfig[] connections)
    {
        var ids = connections.Select(c => Guid.Parse(c.Id)).ToList();
        await using var db = fixture.CreateDbContext();
        return await db.ProviderConfigs.Where(c => ids.Contains(c.Id)).Select(c => c.Id).ToListAsync();
    }

    [Fact]
    public async Task ThreeConnectionsAndATemplate_AreStoredTogether_EachWithItsOwner()
    {
        if (fixture.IsDockerUnavailable) return;
        var project = await ProjectAsync();
        var repo = Connection(Guid.NewGuid(), project);
        var issues = Connection(Guid.NewGuid(), project, kind: ProviderKind.Issue);
        var ci = Connection(Guid.NewGuid(), null, kind: ProviderKind.Pipeline);
        var template = Template(repo, issues) with { PipelineProviderId = ci.Id };

        await Connections().AddAsync([repo, issues, ci], template, project.ToString(), CancellationToken.None);

        (await Store().GetProviderConfigByIdAsync(repo.Id, ProviderKind.Repository, CancellationToken.None))!.OwnerProjectId.Should().Be(project.ToString());
        (await Store().GetProviderConfigByIdAsync(issues.Id, ProviderKind.Issue, CancellationToken.None))!.OwnerProjectId.Should().Be(project.ToString());
        (await Store().GetProviderConfigByIdAsync(ci.Id, ProviderKind.Pipeline, CancellationToken.None))!.OwnerProjectId.Should().BeNull();
        (await Store().LoadTemplatesForProjectAsync(project.ToString(), CancellationToken.None)).Should().ContainSingle().Which.Should().BeEquivalentTo(template);
    }

    [Fact]
    public async Task ATemplateThatCannotBeStored_LeavesNoConnection()
    {
        if (fixture.IsDockerUnavailable) return;
        var project = await ProjectAsync();
        var (repo, issues) = (Connection(Guid.NewGuid(), project), Connection(Guid.NewGuid(), project, kind: ProviderKind.Issue));
        var existing = Template(Connection(Guid.NewGuid(), null), Connection(Guid.NewGuid(), null));
        await Store().SaveTemplateAsync(project.ToString(), existing, CancellationToken.None);

        var sameId = () => Connections().AddAsync([repo, issues], Template(repo, issues, existing.Id), project.ToString(), CancellationToken.None);
        var noProject = () => Connections().AddAsync([repo, issues], Template(repo, issues), Guid.NewGuid().ToString(), CancellationToken.None);

        await sameId.Should().ThrowAsync<DbUpdateException>();
        await noProject.Should().ThrowAsync<ArgumentException>().WithMessage("Project * does not exist.");
        (await StoredAsync(repo, issues)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheOwnerOfSeveralConnections_ChangesTogether_AndNothingElseDoes()
    {
        if (fixture.IsDockerUnavailable) return;
        var project = await ProjectAsync();
        var (repo, issues, other) = (Connection(Guid.NewGuid(), null), Connection(Guid.NewGuid(), null, "Tracker", ProviderKind.Issue), Connection(Guid.NewGuid(), null));
        await Connections().AddAsync([repo, issues, other], null, null, CancellationToken.None);

        await Connections().SetOwnerAsync([repo.Id, issues.Id], project.ToString(), CancellationToken.None);

        var storedIssues = await Store().GetProviderConfigByIdAsync(issues.Id, ProviderKind.Issue, CancellationToken.None);
        storedIssues.Should().BeEquivalentTo(issues.WithOwner(project.ToString()));
        (await Store().GetProviderConfigByIdAsync(repo.Id, ProviderKind.Repository, CancellationToken.None))!.OwnerProjectId.Should().Be(project.ToString());
        (await Store().GetProviderConfigByIdAsync(other.Id, ProviderKind.Repository, CancellationToken.None))!.OwnerProjectId.Should().BeNull();

        await Connections().SetOwnerAsync([issues.Id], null, CancellationToken.None);
        (await Store().GetProviderConfigByIdAsync(issues.Id, ProviderKind.Issue, CancellationToken.None))!.OwnerProjectId.Should().BeNull();
    }

    // ── Moving and deleting ─────────────────────────────────────────────

    [Fact]
    public async Task AMovedTemplate_AndADeletedProject_TakeTheirConnectionsAlong()
    {
        if (fixture.IsDockerUnavailable) return;
        var (source, target) = (await ProjectAsync(), await ProjectAsync());
        var (repo, issues, brain) = (Connection(Guid.NewGuid(), source), Connection(Guid.NewGuid(), null, kind: ProviderKind.Issue), Connection(Guid.NewGuid(), target));
        var template = Template(repo, issues) with { BrainProviderId = brain.Id };
        await Connections().AddAsync([repo, issues, brain], template, source.ToString(), CancellationToken.None);
        async Task<string?> OwnerAsync(ProviderConfig c) => (await Store().GetProviderConfigByIdAsync(c.Id, c.Kind, CancellationToken.None))!.OwnerProjectId;

        await Store().MoveTemplateAsync(source.ToString(), target.ToString(), template.Id, CancellationToken.None);

        (await OwnerAsync(repo)).Should().Be(target.ToString());
        (await OwnerAsync(issues)).Should().BeNull();

        await Store().DeleteProjectAsync(target.ToString(), CancellationToken.None);

        (await OwnerAsync(repo)).Should().Be(WellKnownIds.DefaultProjectId);
        (await OwnerAsync(brain)).Should().Be(WellKnownIds.DefaultProjectId);
        (await Store().LoadTemplatesForProjectAsync(WellKnownIds.DefaultProjectId, CancellationToken.None)).Should().Contain(t => t.Id == template.Id);
    }

    [Fact]
    public async Task TheOwner_IsInTheColumn_AndNotInTheJson()
    {
        if (fixture.IsDockerUnavailable) return;
        var (id, owner) = (Guid.NewGuid(), Guid.NewGuid());
        await Store().SaveProviderConfigAsync(Connection(id, owner), CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        var row = await db.ProviderConfigs.AsNoTracking().SingleAsync(c => c.Id == id);
        row.ProjectId.Should().Be(owner);
        row.Configuration.Should().NotContainEquivalentOf("ownerProjectId");
    }
}
