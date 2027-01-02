using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CodingAgent.Infrastructure.UnitTests.Persistence;

/// <summary>
/// Unit tests for PostgresConfigurationStore using InMemory EF Core provider.
/// Validates: Requirements 3.6 — existing IConfigurationStore test suite passes against new implementation.
/// </summary>
public class PostgresConfigurationStoreTests : IDisposable
{
    private readonly DbContextOptions<PipelineDbContext> _dbOptions;
    private readonly PostgresConfigurationStore _store;

    public PostgresConfigurationStoreTests()
    {
        var dbName = $"ConfigStoreTests-{Guid.NewGuid()}";
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        // Ensure database is created
        using (var ctx = new InMemoryPipelineDbContext(_dbOptions))
        {
            ctx.Database.EnsureCreated();
        }

        var factory = new InMemoryDbContextFactory(_dbOptions);
        _store = new PostgresConfigurationStore(factory);
    }

    public void Dispose()
    {
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        GC.SuppressFinalize(this);
    }

    // ── PipelineConfiguration CRUD ─────────────────────────────────────

    [Fact]
    public async Task LoadPipelineConfig_EmptyDb_ReturnsDefaults()
    {
        var config = await _store.LoadPipelineConfigAsync(CancellationToken.None);

        config.Should().NotBeNull();
        config.MaxRetries.Should().Be(3);
        config.AgentTimeout.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task SaveThenLoad_PipelineConfig_RoundTrips()
    {
        var original = new PipelineConfiguration
        {
            MaxRetries = 7,
            AgentTimeout = TimeSpan.FromMinutes(60),
            WorkspaceBaseDirectory = "/custom/path",
            MaxIssueImages = 21
        };

        await _store.SavePipelineConfigAsync(original, CancellationToken.None);
        // Force cache miss by creating a fresh store
        var freshStore = CreateFreshStore();
        var loaded = await freshStore.LoadPipelineConfigAsync(CancellationToken.None);

        loaded.MaxRetries.Should().Be(7);
        loaded.AgentTimeout.Should().Be(TimeSpan.FromMinutes(60));
        loaded.WorkspaceBaseDirectory.Should().Be("/custom/path");
        loaded.MaxIssueImages.Should().Be(21);
    }

    [Fact]
    public async Task UpdatePipelineConfig_AppliesTransform()
    {
        var initial = new PipelineConfiguration
        {
            MaxRetries = 2,
            AgentTimeout = TimeSpan.FromMinutes(10)
        };
        await _store.SavePipelineConfigAsync(initial, CancellationToken.None);

        await _store.UpdatePipelineConfigAsync(
            c => c with { MaxRetries = 99 }, CancellationToken.None);

        var freshStore = CreateFreshStore();
        var loaded = await freshStore.LoadPipelineConfigAsync(CancellationToken.None);
        loaded.MaxRetries.Should().Be(99);
        loaded.AgentTimeout.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task UpdatePipelineConfig_NoExistingRow_CreatesFromDefault()
    {
        await _store.UpdatePipelineConfigAsync(
            c => c with { MaxRetries = 42 }, CancellationToken.None);

        var freshStore = CreateFreshStore();
        var loaded = await freshStore.LoadPipelineConfigAsync(CancellationToken.None);
        loaded.MaxRetries.Should().Be(42);
        loaded.AgentTimeout.Should().Be(TimeSpan.FromMinutes(30)); // default
    }

    // ── ProviderConfig CRUD ────────────────────────────────────────────

    [Fact]
    public async Task LoadProviderConfigs_EmptyDb_ReturnsEmpty()
    {
        var configs = await _store.LoadProviderConfigsAsync(
            ProviderKind.Issue, CancellationToken.None);
        configs.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveThenLoad_ProviderConfig_RoundTrips()
    {
        var id = Guid.NewGuid().ToString();
        var original = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "My GitHub",
            Settings = new Dictionary<string, string>
            {
                ["apiUrl"] = "https://api.github.com",
                ["owner"] = "testorg"
            }
        };

        await _store.SaveProviderConfigAsync(original, CancellationToken.None);
        var loaded = await _store.LoadProviderConfigsAsync(
            ProviderKind.Issue, CancellationToken.None);

        var match = loaded.Should().ContainSingle().Subject;
        match.Id.Should().Be(id);
        match.Kind.Should().Be(ProviderKind.Issue);
        match.ProviderType.Should().Be("GitHub");
        match.DisplayName.Should().Be("My GitHub");
        match.Settings["apiUrl"].Should().Be("https://api.github.com");
    }

    [Fact]
    public async Task GetProviderConfigById_Exists_ReturnsConfig()
    {
        var id = Guid.NewGuid().ToString();
        var config = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Agent,
            ProviderType = "Kiro",
            DisplayName = "Agent 1"
        };
        await _store.SaveProviderConfigAsync(config, CancellationToken.None);

        var result = await _store.GetProviderConfigByIdAsync(
            id, ProviderKind.Agent, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Id.Should().Be(id);
    }

    [Fact]
    public async Task GetProviderConfigById_NonExistent_ReturnsNull()
    {
        var result = await _store.GetProviderConfigByIdAsync(
            Guid.NewGuid().ToString(), ProviderKind.Issue, CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task DeleteProviderConfig_RemovesFromDb()
    {
        var id = Guid.NewGuid().ToString();
        var config = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "To Delete"
        };
        await _store.SaveProviderConfigAsync(config, CancellationToken.None);
        await _store.DeleteProviderConfigAsync(id, ProviderKind.Repository, CancellationToken.None);

        var loaded = await _store.LoadProviderConfigsAsync(
            ProviderKind.Repository, CancellationToken.None);
        loaded.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteProviderConfig_NonExistent_DoesNotThrow()
    {
        var act = () => _store.DeleteProviderConfigAsync(
            Guid.NewGuid().ToString(), ProviderKind.Agent, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task LoadProviderConfigs_FiltersByKind()
    {
        var issueConfig = new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Issue Provider"
        };
        var agentConfig = new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),
            Kind = ProviderKind.Agent,
            ProviderType = "Kiro",
            DisplayName = "Agent Provider"
        };
        await _store.SaveProviderConfigAsync(issueConfig, CancellationToken.None);
        await _store.SaveProviderConfigAsync(agentConfig, CancellationToken.None);

        var issueConfigs = await _store.LoadProviderConfigsAsync(
            ProviderKind.Issue, CancellationToken.None);
        var agentConfigs = await _store.LoadProviderConfigsAsync(
            ProviderKind.Agent, CancellationToken.None);

        issueConfigs.Should().ContainSingle().Which.DisplayName.Should().Be("Issue Provider");
        agentConfigs.Should().ContainSingle().Which.DisplayName.Should().Be("Agent Provider");
    }

    // ── AgentProfile CRUD ──────────────────────────────────────────────

    [Fact]
    public async Task LoadAgentProfiles_EmptyDb_ReturnsEmpty()
    {
        var profiles = await _store.LoadAgentProfilesAsync(CancellationToken.None);
        profiles.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveThenLoad_AgentProfile_RoundTrips()
    {
        var id = Guid.NewGuid().ToString();
        var profile = new AgentProfile
        {
            Id = id,
            DisplayName = "Test Profile",
        };
        await _store.SaveAgentProfileAsync(profile, CancellationToken.None);

        var loaded = await _store.LoadAgentProfilesAsync(CancellationToken.None);
        var match = loaded.Should().ContainSingle().Subject;
        match.Id.Should().Be(id);
        match.DisplayName.Should().Be("Test Profile");
    }

    [Fact]
    public async Task DeleteAgentProfile_RemovesFromDb()
    {
        var id = Guid.NewGuid().ToString();
        var profile = new AgentProfile
        {
            Id = id,
            DisplayName = "Delete Me",
        };
        await _store.SaveAgentProfileAsync(profile, CancellationToken.None);
        await _store.DeleteAgentProfileAsync(id, CancellationToken.None);

        var loaded = await _store.LoadAgentProfilesAsync(CancellationToken.None);
        loaded.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteAgentProfile_NonExistent_DoesNotThrow()
    {
        var act = () => _store.DeleteAgentProfileAsync(
            Guid.NewGuid().ToString(), CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    // ── QualityGateConfiguration CRUD ──────────────────────────────────

    [Fact]
    public async Task LoadQualityGateConfigs_EmptyDb_ReturnsEmpty()
    {
        var configs = await _store.LoadQualityGateConfigsAsync(CancellationToken.None);
        configs.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveThenLoad_QualityGateConfig_RoundTrips()
    {
        var id = Guid.NewGuid().ToString();
        var config = new QualityGateConfiguration
        {
            Id = id,
            DisplayName = "Build & Test",
            MatchLabels = ["dotnet"],
            CompilationCommand = "dotnet",
            CompilationArguments = ["build"],
            TestCommand = "dotnet",
            TestArguments = ["test"],
            Enabled = true
        };
        await _store.SaveQualityGateConfigAsync(config, CancellationToken.None);

        var loaded = await _store.LoadQualityGateConfigsAsync(CancellationToken.None);
        var match = loaded.Should().ContainSingle().Subject;
        match.Id.Should().Be(id);
        match.DisplayName.Should().Be("Build & Test");
        match.CompilationCommand.Should().Be("dotnet");
    }

    [Fact]
    public async Task DeleteQualityGateConfig_RemovesFromDb()
    {
        var id = Guid.NewGuid().ToString();
        var config = new QualityGateConfiguration
        {
            Id = id,
            DisplayName = "To Delete",
            Enabled = true
        };
        await _store.SaveQualityGateConfigAsync(config, CancellationToken.None);
        await _store.DeleteQualityGateConfigAsync(id, CancellationToken.None);

        var loaded = await _store.LoadQualityGateConfigsAsync(CancellationToken.None);
        loaded.Should().BeEmpty();
    }

    // ── ReviewerConfiguration CRUD ─────────────────────────────────────

    [Fact]
    public async Task LoadReviewerConfigs_EmptyDb_ReturnsEmpty()
    {
        var configs = await _store.LoadReviewerConfigsAsync(CancellationToken.None);
        configs.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveThenLoad_ReviewerConfig_RoundTrips()
    {
        var id = Guid.NewGuid().ToString();
        var config = new ReviewerConfiguration
        {
            Id = id,
            DisplayName = "Security Review",
            MatchLabels = ["security"],
            Agents = [new ReviewAgent { Name = "SecurityBot", Prompt = "Review for vulns" }],
            Enabled = true,
            ExecutionOrder = 1
        };
        await _store.SaveReviewerConfigAsync(config, CancellationToken.None);

        var loaded = await _store.LoadReviewerConfigsAsync(CancellationToken.None);
        var match = loaded.Should().ContainSingle().Subject;
        match.Id.Should().Be(id);
        match.DisplayName.Should().Be("Security Review");
        match.Agents.Should().ContainSingle().Which.Name.Should().Be("SecurityBot");
    }

    [Fact]
    public async Task DeleteReviewerConfig_RemovesFromDb()
    {
        var id = Guid.NewGuid().ToString();
        var config = new ReviewerConfiguration
        {
            Id = id,
            DisplayName = "Delete Me",
            Agents = [new ReviewAgent { Name = "Bot", Prompt = "p" }]
        };
        await _store.SaveReviewerConfigAsync(config, CancellationToken.None);
        await _store.DeleteReviewerConfigAsync(id, CancellationToken.None);

        var loaded = await _store.LoadReviewerConfigsAsync(CancellationToken.None);
        loaded.Should().BeEmpty();
    }

    [Theory]
    [InlineData("AgentProfile", "Invalid profile ID: not-a-guid")]
    [InlineData("QualityGate", "Invalid quality gate config ID: not-a-guid")]
    [InlineData("Reviewer", "Invalid reviewer config ID: not-a-guid")]
    public async Task Save_InvalidId_ThrowsKindSpecificMessage(string kind, string expectedMessage)
    {
        var act = () => SaveNamedConfigurationAsync(kind, "not-a-guid", "Bad");

        (await act.Should().ThrowAsync<ArgumentException>()).WithMessage(expectedMessage);
        (await LoadNamedConfigurationIdsAsync(kind)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("AgentProfile")]
    [InlineData("QualityGate")]
    [InlineData("Reviewer")]
    public async Task Delete_NonGuidId_DoesNotThrowAndLeavesRows(string kind)
    {
        var id = Guid.NewGuid().ToString();
        await SaveNamedConfigurationAsync(kind, id, "Keep Me");

        await DeleteNamedConfigurationAsync(kind, "not-a-guid");

        (await LoadNamedConfigurationIdsAsync(kind)).Should().ContainSingle().Which.Should().Be(id);
    }

    [Theory]
    [InlineData("QualityGate")]
    [InlineData("Reviewer")]
    public async Task Delete_NonExistent_DoesNotThrowAndLeavesOtherRows(string kind)
    {
        var existingId = Guid.NewGuid().ToString();
        await SaveNamedConfigurationAsync(kind, existingId, "Keep Me");

        var act = () => DeleteNamedConfigurationAsync(kind, Guid.NewGuid().ToString());

        await act.Should().NotThrowAsync();
        (await LoadNamedConfigurationIdsAsync(kind)).Should().ContainSingle().Which.Should().Be(existingId);
    }

    [Theory]
    [InlineData("AgentProfile", false)]
    [InlineData("QualityGate", false)]
    [InlineData("Reviewer", true)]
    public async Task Load_UsesRowKeyOnlyForReviewers(string kind, bool usesRowKey)
    {
        var jsonId = Guid.NewGuid().ToString();
        var rowKey = await SeedRowWithDifferentJsonIdAsync(kind, jsonId);

        var loadedId = (await LoadNamedConfigurationIdsAsync(kind)).Should().ContainSingle().Subject;

        loadedId.Should().Be(usesRowKey ? rowKey.ToString() : jsonId);
    }

    [Theory]
    [InlineData("AgentProfile")]
    [InlineData("QualityGate")]
    [InlineData("Reviewer")]
    public async Task Save_WritesNameColumnOnInsertAndUpdate(string kind)
    {
        var id = Guid.NewGuid().ToString();
        await SaveNamedConfigurationAsync(kind, id, "Original");
        (await LoadStoredNameAsync(kind, Guid.Parse(id))).Should().Be("Original");

        await SaveNamedConfigurationAsync(kind, id, "Updated");

        (await LoadStoredNameAsync(kind, Guid.Parse(id))).Should().Be("Updated");
        (await LoadNamedConfigurationIdsAsync(kind)).Should().ContainSingle().Which.Should().Be(id);
    }

    [Fact]
    public async Task SameIdInAllThreeTables_DeleteAndSaveStayIsolatedPerKind()
    {
        var id = Guid.NewGuid().ToString();
        await _store.SaveAgentProfileAsync(
            new AgentProfile { Id = id, DisplayName = "Profile" }, CancellationToken.None);
        await _store.SaveQualityGateConfigAsync(
            new QualityGateConfiguration { Id = id, DisplayName = "Gate" }, CancellationToken.None);
        await _store.SaveReviewerConfigAsync(
            new ReviewerConfiguration { Id = id, DisplayName = "Reviewer", Agents = [] },
            CancellationToken.None);

        await _store.DeleteQualityGateConfigAsync(id, CancellationToken.None);

        (await _store.LoadAgentProfilesAsync(CancellationToken.None))
            .Should().ContainSingle(p => p.Id == id && p.DisplayName == "Profile");
        (await _store.LoadQualityGateConfigsAsync(CancellationToken.None)).Should().BeEmpty();
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None))
            .Should().ContainSingle(r => r.Id == id && r.DisplayName == "Reviewer");

        await _store.SaveAgentProfileAsync(
            new AgentProfile { Id = id, DisplayName = "Profile Updated" }, CancellationToken.None);

        (await _store.LoadAgentProfilesAsync(CancellationToken.None))
            .Should().ContainSingle(p => p.Id == id && p.DisplayName == "Profile Updated");
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None))
            .Should().ContainSingle(r => r.Id == id && r.DisplayName == "Reviewer");
    }

    [Fact]
    public async Task Loaders_SkipRowsWithNullConfiguration()
    {
        var rowKey = Guid.NewGuid();
        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.AgentProfiles.Add(new AgentProfileEntity { Id = rowKey, Name = "Null", Configuration = null });
            db.QualityGateConfigs.Add(new QualityGateConfigEntity { Id = rowKey, Name = "Null", Configuration = null });
            db.ReviewerConfigs.Add(new ReviewerConfigEntity { Id = rowKey, Name = "Null", Configuration = null });
            await db.SaveChangesAsync();
        }

        (await _store.LoadAgentProfilesAsync(CancellationToken.None)).Should().BeEmpty();
        (await _store.LoadQualityGateConfigsAsync(CancellationToken.None)).Should().BeEmpty();
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task ResetDefaults_CanBeEditedAndDeleted()
    {
        await _store.ResetReviewerConfigsToDefaultAsync(CancellationToken.None);
        var defaults = await _store.LoadReviewerConfigsAsync(CancellationToken.None);
        var first = defaults.Single(c => c.Id == PipelineConfigurationDefaults.DefaultReviewerConfigurationId);

        await _store.SaveReviewerConfigAsync(first with { DisplayName = "Edited" }, CancellationToken.None);
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None))
            .Should().ContainSingle(c => c.Id == first.Id).Which.DisplayName.Should().Be("Edited");

        await _store.DeleteReviewerConfigAsync(first.Id, CancellationToken.None);
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None)).Should().NotContain(c => c.Id == first.Id);
    }

    [Fact]
    public async Task ARowSeededWithTheFormerNonGuidId_LoadsUnderItsKey_AndCanBeSavedAndDeleted()
    {
        // Before the defaults had GUID IDs, seeding stored "default-reviewers" in the JSON under a
        // random key, so the loaded ID could neither be saved nor deleted.
        var key = Guid.NewGuid();
        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.ReviewerConfigs.Add(new ReviewerConfigEntity
            {
                Id = key,
                Name = "Default Reviewers",
                Configuration = System.Text.Json.JsonSerializer.Serialize(
                    new ReviewerConfiguration { Id = "default-reviewers", DisplayName = "Default Reviewers", Agents = [] },
                    PipelineJsonOptions.Default),
            });
            await db.SaveChangesAsync();
        }

        var loaded = (await _store.LoadReviewerConfigsAsync(CancellationToken.None)).Should().ContainSingle().Subject;
        loaded.Id.Should().Be(key.ToString());

        await _store.SaveReviewerConfigAsync(loaded with { DisplayName = "Edited" }, CancellationToken.None);
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None)).Should().ContainSingle()
            .Which.DisplayName.Should().Be("Edited", "the save updates the existing row instead of failing or adding one");

        await _store.DeleteReviewerConfigAsync(loaded.Id, CancellationToken.None);
        (await _store.LoadReviewerConfigsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    // ── Project CRUD ───────────────────────────────────────────────────

    [Fact]
    public async Task LoadProjects_EmptyDb_ReturnsEmpty()
    {
        var projects = await _store.LoadProjectsAsync(CancellationToken.None);
        projects.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveThenLoad_Project_RoundTrips()
    {
        var id = Guid.NewGuid().ToString();
        var project = new PipelineProject
        {
            Id = id,
            Name = "MyProject",
            Description = "A test project",
            Enabled = true,
            TemplateIds = ["t1", "t2"]
        };
        await _store.SaveProjectAsync(project, CancellationToken.None);

        var loaded = await _store.LoadProjectsAsync(CancellationToken.None);
        var match = loaded.Should().ContainSingle().Subject;
        match.Id.Should().Be(id);
        match.Name.Should().Be("MyProject");
        match.Description.Should().Be("A test project");
        match.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task SaveThenLoad_ProjectWithNotifications_RoundTrips()
    {
        var id = Guid.NewGuid().ToString();
        var destination = new NotificationDestination
        {
            Id = Guid.NewGuid(),
            Name = "ops",
            Type = NotificationTargets.Discord,
            Url = "https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123",
            Host = "discord.com",
            Events = ["run.failed", "run.pr_ready"],
            Enabled = true
        };
        var template = new NotificationTemplate("Custom: {{issue.title}}", "Body {{issue.id}}");
        var project = new PipelineProject
        {
            Id = id,
            Name = "NotifyProject",
            Enabled = true,
            TemplateIds = [],
            Notifications = new ProjectNotifications
            {
                Destinations = [destination],
                Templates = new Dictionary<string, NotificationTemplate>
                {
                    [NotificationEventKinds.RunFailed] = template
                }
            }
        };

        await _store.SaveProjectAsync(project, CancellationToken.None);
        var loaded = await _store.GetProjectByIdAsync(id, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Notifications.Should().NotBeNull();
        var loadedDestination = loaded.Notifications!.Destinations.Should().ContainSingle().Subject;
        loadedDestination.Should().BeEquivalentTo(destination);
        loadedDestination.Events.Should().Equal(destination.Events);
        loaded.Notifications.Templates.Should().ContainKey(NotificationEventKinds.RunFailed);
        loaded.Notifications.Templates[NotificationEventKinds.RunFailed].Should().Be(template);
    }

    [Fact]
    public async Task GetProjectById_Exists_ReturnsProject()
    {
        var id = Guid.NewGuid().ToString();
        var project = new PipelineProject
        {
            Id = id,
            Name = "FindMe",
            Enabled = true,
            TemplateIds = []
        };
        await _store.SaveProjectAsync(project, CancellationToken.None);

        var result = await _store.GetProjectByIdAsync(id, CancellationToken.None);
        result.Should().NotBeNull();
        result!.Name.Should().Be("FindMe");
    }

    [Fact]
    public async Task GetProjectById_NonExistent_ReturnsNull()
    {
        var result = await _store.GetProjectByIdAsync(
            Guid.NewGuid().ToString(), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task DeleteProject_RemovesFromDb()
    {
        var id = Guid.NewGuid().ToString();
        var project = new PipelineProject
        {
            Id = id,
            Name = "Delete Me",
            Enabled = true,
            TemplateIds = []
        };
        await _store.SaveProjectAsync(project, CancellationToken.None);
        await _store.DeleteProjectAsync(id, CancellationToken.None);

        var loaded = await _store.LoadProjectsAsync(CancellationToken.None);
        loaded.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteProjectAsync_WithTemplatesInTemplateIds_MovesTemplatesToDefault()
    {
        // Arrange: Default project + source project with a template
        var defaultId = WellKnownIds.DefaultProjectId;
        var projectId = Guid.NewGuid().ToString();

        await _store.SaveProjectAsync(new PipelineProject
        {
            Id = defaultId,
            Name = "Default",
            Enabled = true
        }, CancellationToken.None);
        await _store.SaveProjectAsync(new PipelineProject
        {
            Id = projectId,
            Name = "Source",
            Enabled = true
        }, CancellationToken.None);

        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T1",
            IssueProviderId = "ip",
            RepoProviderId = "rp"
        };
        await _store.SaveTemplateAsync(projectId, template, CancellationToken.None);

        // Act: delete the project
        await _store.DeleteProjectAsync(projectId, CancellationToken.None);

        // Assert: project is gone
        var projects = await CreateFreshStore().LoadProjectsAsync(CancellationToken.None);
        projects.Should().NotContain(p => p.Id == projectId);

        // Assert: template FK moved to Default
        var templateGuid = Guid.Parse(template.Id);
        var defaultGuid = Guid.Parse(defaultId);
        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            var templateEntity = await db.PipelineJobTemplates.FindAsync(templateGuid);
            templateEntity.Should().NotBeNull();
            templateEntity!.ProjectId.Should().Be(defaultGuid, "template FK must be moved to Default on project delete");
        }

        // Assert: template appears in Default via store API
        var fromDefault = await CreateFreshStore().LoadTemplatesForProjectAsync(defaultId, CancellationToken.None);
        fromDefault.Should().ContainSingle(t => t.Id == template.Id);
    }

    [Fact]
    public async Task DeleteProjectAsync_TemplateRowsSeededInTheDatabase_MoveToDefault()
    {
        // Arrange: a template row that points at the project, written without the store
        var defaultId = WellKnownIds.DefaultProjectId;
        var projectGuid = Guid.NewGuid();
        var projectId = projectGuid.ToString();
        var defaultGuid = Guid.Parse(defaultId);
        var templateGuid = Guid.NewGuid();

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity { Id = defaultGuid, Name = "Default" });
            db.Projects.Add(new ProjectEntity { Id = projectGuid, Name = "Source" });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = templateGuid,
                ProjectId = projectGuid,
                Name = "Seeded"
            });
            await db.SaveChangesAsync();
        }

        // Act
        await _store.DeleteProjectAsync(projectId, CancellationToken.None);

        // Assert: the template moved to Default and is listed there
        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            var templateEntity = await db.PipelineJobTemplates.FindAsync(templateGuid);
            templateEntity.Should().NotBeNull();
            templateEntity!.ProjectId.Should().Be(defaultGuid, "the template must be reparented to Default");
        }

        var defaultProject = await CreateFreshStore().GetProjectByIdAsync(defaultId, CancellationToken.None);
        defaultProject!.TemplateIds.Should().Equal(templateGuid.ToString());
    }

    [Fact]
    public async Task DeleteProjectAsync_NonExistentId_DoesNotThrow()
    {
        var nonExistentId = Guid.NewGuid().ToString();
        // Should return silently without throwing
        await _store.Invoking(s => s.DeleteProjectAsync(nonExistentId, CancellationToken.None))
            .Should().NotThrowAsync();
    }

    [Fact]
    public async Task DeleteProjectAsync_RemovesTheProjectsNotificationDeliveryRows()
    {
        var defaultGuid = Guid.Parse(WellKnownIds.DefaultProjectId);
        var projectGuid = Guid.NewGuid();
        var otherProjectGuid = Guid.NewGuid();
        var projectRowKey = NotificationDeliveryStatusStore.StorageKeyOf(
            NotificationDeliveryKeys.Project(projectGuid, Guid.NewGuid()));
        var otherProjectRowKey = NotificationDeliveryStatusStore.StorageKeyOf(
            NotificationDeliveryKeys.Project(otherProjectGuid, Guid.NewGuid()));
        var globalRowKey = NotificationDeliveryStatusStore.StorageKeyOf(NotificationDeliveryKeys.Global("ops"));
        var unrelatedRowKey = AgentCapacityLimits.StorageKey;

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity { Id = defaultGuid, Name = "Default" });
            db.Projects.Add(new ProjectEntity { Id = projectGuid, Name = "Source" });
            db.KeyValueStore.Add(new KeyValueEntity { Key = projectRowKey, Value = "{}" });
            db.KeyValueStore.Add(new KeyValueEntity { Key = otherProjectRowKey, Value = "{}" });
            db.KeyValueStore.Add(new KeyValueEntity { Key = globalRowKey, Value = "{}" });
            db.KeyValueStore.Add(new KeyValueEntity { Key = unrelatedRowKey, Value = "{}" });
            await db.SaveChangesAsync();
        }

        await _store.DeleteProjectAsync(projectGuid.ToString("D"), CancellationToken.None);

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            var keys = await db.KeyValueStore.Select(kv => kv.Key).ToListAsync();
            keys.Should().NotContain(projectRowKey);
            keys.Should().BeEquivalentTo([otherProjectRowKey, globalRowKey, unrelatedRowKey]);
        }
    }

    [Fact]
    public async Task DeleteProjectAsync_DefaultProjectId_ThrowsInvalidOperationException()
    {
        await _store.Invoking(s =>
                s.DeleteProjectAsync(WellKnownIds.DefaultProjectId, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    // ── Template CRUD ──────────────────────────────────────────────────

    [Fact]
    public async Task SaveThenLoad_Template_RoundTrips()
    {
        var projectId = Guid.NewGuid().ToString();
        var project = new PipelineProject
        {
            Id = projectId,
            Name = "TemplateProject",
            Enabled = true,
            TemplateIds = []
        };
        await _store.SaveProjectAsync(project, CancellationToken.None);

        var templateId = Guid.NewGuid().ToString();
        var template = new PipelineJobTemplate
        {
            Id = templateId,
            Name = "Build Template",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1"
        };
        await _store.SaveTemplateAsync(projectId, template, CancellationToken.None);

        var loaded = await _store.LoadTemplatesForProjectAsync(
            projectId, CancellationToken.None);
        var match = loaded.Should().ContainSingle().Subject;
        match.Id.Should().Be(templateId);
        match.Name.Should().Be("Build Template");
    }

    [Fact]
    public async Task LoadAllTemplates_ReturnsAllAcrossProjects()
    {
        var p1 = Guid.NewGuid().ToString();
        var p2 = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject
        { Id = p1, Name = "P1", Enabled = true, TemplateIds = [] }, CancellationToken.None);
        await _store.SaveProjectAsync(new PipelineProject
        { Id = p2, Name = "P2", Enabled = true, TemplateIds = [] }, CancellationToken.None);

        var t1 = new PipelineJobTemplate
        { Id = Guid.NewGuid().ToString(), Name = "T1", IssueProviderId = "i1", RepoProviderId = "r1" };
        var t2 = new PipelineJobTemplate
        { Id = Guid.NewGuid().ToString(), Name = "T2", IssueProviderId = "i2", RepoProviderId = "r2" };
        await _store.SaveTemplateAsync(p1, t1, CancellationToken.None);
        await _store.SaveTemplateAsync(p2, t2, CancellationToken.None);

        var all = await _store.LoadAllTemplatesAsync(CancellationToken.None);
        all.Should().HaveCount(2);
    }

    [Fact]
    public async Task DeleteTemplate_RemovesFromProject()
    {
        var projectId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject
        { Id = projectId, Name = "P", Enabled = true, TemplateIds = [] }, CancellationToken.None);

        var templateId = Guid.NewGuid().ToString();
        var template = new PipelineJobTemplate
        { Id = templateId, Name = "T", IssueProviderId = "i", RepoProviderId = "r" };
        await _store.SaveTemplateAsync(projectId, template, CancellationToken.None);
        await _store.DeleteTemplateAsync(projectId, templateId, CancellationToken.None);

        var loaded = await _store.LoadTemplatesForProjectAsync(
            projectId, CancellationToken.None);
        loaded.Should().BeEmpty();
    }

    // ── BrainProviderId deserialization (regression for issue #2633) ──────

    /// <summary>
    /// Regression test for issue #2633: the primary acceptance criterion.
    /// Seeds the InMemory DbContext directly with a raw camelCase JSON entity (bypassing
    /// SaveTemplateAsync), mimicking data that already exists in production JSONB columns.
    /// Before the fix, DeserializeFromEntity used PipelineJsonOptions.Default which lacks
    /// PropertyNameCaseInsensitive, so "brainProviderId" (camelCase) never matched the C#
    /// property BrainProviderId (PascalCase) and always deserialized as null.
    /// </summary>
    [Fact]
    public async Task LoadAllTemplatesAsync_DeserializesBrainProviderIdFromRawCamelCaseJson()
    {
        // Arrange: insert a raw camelCase JSON entity directly into the DB,
        // bypassing SaveTemplateAsync so we prove deserialization of existing DB data
        // (not just a round-trip through our own serializer).
        var brainId = Guid.NewGuid().ToString();
        var templateId = Guid.NewGuid().ToString();
        var projectId = Guid.NewGuid().ToString();

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity
            {
                Id = Guid.Parse(projectId),
                Name = "P",
                Enabled = true,
            });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = Guid.Parse(templateId),
                ProjectId = Guid.Parse(projectId),
                Name = "T",
                // Raw camelCase JSON matching what SerializeToJson (PipelineJsonOptions.Default) writes.
                // The key "brainProviderId" (camelCase) must survive deserialization to BrainProviderId.
                Configuration =
                    $"{{\"id\":\"{templateId}\",\"name\":\"T\",\"issueProviderId\":\"i1\"," +
                    $"\"repoProviderId\":\"r1\",\"brainProviderId\":\"{brainId}\"}}"
            });
            await db.SaveChangesAsync();
        }

        // Act: fresh store (cache TTL=0 → no cache)
        var freshStore = new PostgresConfigurationStore(
            new InMemoryDbContextFactory(_dbOptions));
        var all = await freshStore.LoadAllTemplatesAsync(CancellationToken.None);

        // Assert
        // TODO: Add an intermediate assertion that `loaded` is not null before asserting the field,
        // e.g. `loaded.Should().NotBeNull("deserialization of the minimal JSON seed must not return null")`.
        // If the deserializer silently returns null (e.g. due to a missing required field), ContainSingle()
        // fails with a misleading "expected 1 but found 0" message rather than exposing the deserialization
        // failure directly — making failures harder to diagnose.
        // TODO: Consider adding a near-direct test for DeserializeFromEntity<PipelineJobTemplate> that
        // exercises the method with a minimal JSON string (bypassing the full store stack) to lock in the
        // contract on PipelineJsonOptions.Lenient explicitly. DeserializeFromEntity is private static, so
        // this would require InternalsVisibleTo, a test-seam overload, or a direct JsonSerializer.Deserialize
        // call using PipelineJsonOptions.Lenient as a proxy. This would prevent a regression where the
        // options were reverted on a different overload while store-level tests still pass.
        var loaded = all.Should().ContainSingle().Subject;
        loaded.BrainProviderId.Should().Be(brainId);
    }

    /// <summary>
    /// Regression test for issue #2633: round-trip variant.
    /// Saves a template with BrainProviderId set via SaveTemplateAsync (which serializes to camelCase),
    /// then reloads via a fresh store. Confirms the end-to-end save/load path works after the fix.
    /// </summary>
    [Fact]
    public async Task LoadAllTemplatesAsync_RoundTrip_PreservesBrainProviderId()
    {
        // Arrange
        var projectId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(
            new PipelineProject { Id = projectId, Name = "P", Enabled = true, TemplateIds = [] },
            CancellationToken.None);

        var brainId = Guid.NewGuid().ToString();
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T",
            IssueProviderId = "i1",
            RepoProviderId = "r1",
            BrainProviderId = brainId
        };
        await _store.SaveTemplateAsync(projectId, template, CancellationToken.None);

        // Act: fresh store (cache TTL=0 → no cache)
        var freshStore = new PostgresConfigurationStore(
            new InMemoryDbContextFactory(_dbOptions));
        var all = await freshStore.LoadAllTemplatesAsync(CancellationToken.None);

        // Assert
        all.Should().ContainSingle()
            .Which.BrainProviderId.Should().Be(brainId);
    }

    /// <summary>
    /// Regression test for issue #2633: LoadTemplatesForProjectAsync path.
    /// LoadTemplatesForProjectAsync also calls DeserializeFromEntity so the fix covers it too.
    /// This test seeds a raw camelCase JSON entity and loads via LoadTemplatesForProjectAsync
    /// to prevent regression if the two load paths ever diverge.
    /// </summary>
    [Fact]
    public async Task LoadTemplatesForProjectAsync_DeserializesBrainProviderIdFromRawCamelCaseJson()
    {
        // Arrange: insert raw camelCase JSON directly, bypassing SaveTemplateAsync
        var brainId = Guid.NewGuid().ToString();
        var templateId = Guid.NewGuid().ToString();
        var projectId = Guid.NewGuid().ToString();

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity
            {
                Id = Guid.Parse(projectId),
                Name = "P",
                Enabled = true,
            });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = Guid.Parse(templateId),
                ProjectId = Guid.Parse(projectId),
                Name = "T",
                Configuration =
                    $"{{\"id\":\"{templateId}\",\"name\":\"T\",\"issueProviderId\":\"i1\"," +
                    $"\"repoProviderId\":\"r1\",\"brainProviderId\":\"{brainId}\"}}"
            });
            await db.SaveChangesAsync();
        }

        // Act: fresh store
        var freshStore = new PostgresConfigurationStore(
            new InMemoryDbContextFactory(_dbOptions));
        var templates = await freshStore.LoadTemplatesForProjectAsync(projectId, CancellationToken.None);

        // Assert
        // TODO: Add an intermediate assertion that the deserialized object is non-null before
        // asserting the specific field, to improve failure diagnosability. If the deserializer
        // silently returns null on the minimal JSON seed, ContainSingle().Which.BrainProviderId
        // produces a confusing failure message that obscures the real cause.
        templates.Should().ContainSingle()
            .Which.BrainProviderId.Should().Be(brainId);
    }

    // ── Cache Invalidation ─────────────────────────────────────────────

    [Fact]
    public async Task PipelineConfig_CacheInvalidatedOnSave_ImmediateReadReturnsFresh()
    {
        // Initial load caches default
        var initial = await _store.LoadPipelineConfigAsync(CancellationToken.None);
        initial.MaxRetries.Should().Be(3);

        // Save different config
        await _store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 55 }, CancellationToken.None);

        // Immediate read from same store should return fresh data (cache invalidated)
        var reloaded = await _store.LoadPipelineConfigAsync(CancellationToken.None);
        reloaded.MaxRetries.Should().Be(55);
    }

    [Fact]
    public async Task ProviderConfig_CacheInvalidatedOnSave()
    {
        // Initial load returns empty (caches empty list)
        var empty = await _store.LoadProviderConfigsAsync(
            ProviderKind.Issue, CancellationToken.None);
        empty.Should().BeEmpty();

        // Save a config (invalidates cache for that kind)
        await _store.SaveProviderConfigAsync(new ProviderConfig
        {
            Id = Guid.NewGuid().ToString(),
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "New"
        }, CancellationToken.None);

        // Immediate read reflects the new config
        var reloaded = await _store.LoadProviderConfigsAsync(
            ProviderKind.Issue, CancellationToken.None);
        reloaded.Should().ContainSingle();
    }

    [Fact]
    public async Task AgentProfile_CacheInvalidatedOnSave()
    {
        var empty = await _store.LoadAgentProfilesAsync(CancellationToken.None);
        empty.Should().BeEmpty();

        await _store.SaveAgentProfileAsync(new AgentProfile
        {
            Id = Guid.NewGuid().ToString(),
            DisplayName = "P1",
        }, CancellationToken.None);

        var reloaded = await _store.LoadAgentProfilesAsync(CancellationToken.None);
        reloaded.Should().ContainSingle();
    }

    // ── Non-existent ID lookups ────────────────────────────────────────

    [Fact]
    public async Task GetProviderConfigById_InvalidGuid_ReturnsNull()
    {
        var result = await _store.GetProviderConfigByIdAsync(
            "not-a-guid", ProviderKind.Issue, CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetProjectById_InvalidGuid_ReturnsNull()
    {
        var result = await _store.GetProjectByIdAsync(
            "not-a-guid", CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task LoadTemplatesForProject_NonExistentProject_ReturnsEmpty()
    {
        var result = await _store.LoadTemplatesForProjectAsync(
            Guid.NewGuid().ToString(), CancellationToken.None);
        result.Should().BeEmpty();
    }

    // ── Save updates existing (upsert behavior) ────────────────────────

    [Fact]
    public async Task SaveProviderConfig_ExistingId_Updates()
    {
        var id = Guid.NewGuid().ToString();
        var original = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Original"
        };
        await _store.SaveProviderConfigAsync(original, CancellationToken.None);

        var updated = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Updated"
        };
        await _store.SaveProviderConfigAsync(updated, CancellationToken.None);

        var loaded = await _store.LoadProviderConfigsAsync(
            ProviderKind.Issue, CancellationToken.None);
        loaded.Should().ContainSingle().Which.DisplayName.Should().Be("Updated");
    }

    [Fact]
    public async Task SaveAgentProfile_ExistingId_Updates()
    {
        var id = Guid.NewGuid().ToString();
        await _store.SaveAgentProfileAsync(new AgentProfile
        {
            Id = id,
            DisplayName = "V1",
        }, CancellationToken.None);

        await _store.SaveAgentProfileAsync(new AgentProfile
        {
            Id = id,
            DisplayName = "V2",
        }, CancellationToken.None);

        var loaded = await _store.LoadAgentProfilesAsync(CancellationToken.None);
        var match = loaded.Should().ContainSingle().Subject;
        match.DisplayName.Should().Be("V2");
    }

    // ── DeserializeProject correctness (stale Settings JSON) ────────────

    [Fact]
    public async Task MoveTemplateAsync_ProjectReturnsUpdatedTemplateIds_EvenWithStaleJson()
    {
        // Arrange: save a project with a template so Settings JSON includes templateIds
        var sourceId = Guid.NewGuid().ToString();
        var targetId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject { Id = sourceId, Name = "Source" }, CancellationToken.None);
        await _store.SaveProjectAsync(new PipelineProject { Id = targetId, Name = "Target" }, CancellationToken.None);

        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T1",
            IssueProviderId = "ip1",
            RepoProviderId = "rp1"
        };
        await _store.SaveTemplateAsync(sourceId, template, CancellationToken.None);

        // Act: move template (only the template row changes; the Settings JSON is not rewritten)
        await _store.MoveTemplateAsync(sourceId, targetId, template.Id, CancellationToken.None);

        // Assert: loading projects must reflect the move regardless of JSON state
        var source = await _store.GetProjectByIdAsync(sourceId, CancellationToken.None);
        source!.TemplateIds.Should().NotContain(template.Id);

        var target = await _store.GetProjectByIdAsync(targetId, CancellationToken.None);
        target!.TemplateIds.Should().Contain(template.Id);
    }

    [Fact]
    public async Task GetProjectByIdAsync_ReturnsEntityDatabaseId_NotJsonId()
    {
        // Arrange: create a project whose Settings JSON contains a DIFFERENT id
        // (simulates the production scenario where Default project entity has a real DB Id
        // but Settings JSON contains "00000000-0000-0000-0000-000000000000")
        var entityId = Guid.NewGuid();
        var staleJsonId = Guid.Empty.ToString(); // different from entity Id
        var staleJson = System.Text.Json.JsonSerializer.Serialize(
            new PipelineProject { Id = staleJsonId, Name = "Test" },
            PipelineJsonOptions.Default);

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity
            {
                Id = entityId,
                Name = "Test",
                Enabled = true,
                Settings = staleJson
            });
            await db.SaveChangesAsync();
        }

        // Use a fresh store to avoid cache
        var freshStore = CreateFreshStore();

        // Act: load back from store
        var loaded = await freshStore.GetProjectByIdAsync(entityId.ToString(), CancellationToken.None);

        // Assert: Id must match the entity's database Id, NOT the stale JSON id
        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be(entityId.ToString());
        loaded.Id.Should().NotBe(staleJsonId);
    }

    // ── Backward compat: removed fields in stored JSON are silently ignored ──

    [Fact]
    public async Task GetProjectByIdAsync_StoredJsonWithRemovedFields_LoadsWithoutError()
    {
        // Arrange: construct Settings JSON that still contains fields removed from
        // PipelineProject in issue #3150 (MaxConcurrentDecompositions and MinIssueSlots,
        // among others). This simulates a row that was written before the
        // upgrade and now loads into the trimmed model.
        var projectId = Guid.NewGuid();
        var legacyJson = $$"""
            {
              "id": "{{projectId}}",
              "name": "LegacyProject",
              "enabled": true,
              "maxConcurrentDecompositions": 5,
              "minIssueSlots": 2
            }
            """;

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity
            {
                Id = projectId,
                Name = "LegacyProject",
                Enabled = true,
                Settings = legacyJson
            });
            await db.SaveChangesAsync();
        }

        var freshStore = CreateFreshStore();

        // Act: loading must succeed — STJ silently ignores unknown properties by default.
        var loaded = await freshStore.GetProjectByIdAsync(projectId.ToString(), CancellationToken.None);

        // Assert: project is valid with correct base fields; removed fields are ignored.
        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be(projectId.ToString());
        loaded.Name.Should().Be("LegacyProject");
        loaded.Enabled.Should().BeTrue();
        // TODO: The assertions above only verify three base fields. A regression that silently
        // zero-initialises surviving fields would go undetected. Consider adding a surviving
        // field with a non-default value in the legacy JSON (e.g. "maxRetries": 5) and asserting
        // it round-trips, to guard against broader deserialization regressions in addition to
        // the primary "loads without error" acceptance criterion.
    }

    // ── Membership: the template's own project is the only record ─────────

    [Fact]
    public async Task SaveProjectAsync_IgnoresTemplateIds_MembershipComesFromTheTemplates()
    {
        // Arrange: the template belongs to "Home"; "Other" is saved with a list that claims it
        var homeId = Guid.NewGuid().ToString();
        var otherId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject { Id = homeId, Name = "Home" }, CancellationToken.None);
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T1",
            IssueProviderId = "ip1",
            RepoProviderId = "rp1"
        };
        await _store.SaveTemplateAsync(homeId, template, CancellationToken.None);

        // Act
        await _store.SaveProjectAsync(
            new PipelineProject { Id = otherId, Name = "Other", TemplateIds = [template.Id] }, CancellationToken.None);
        await _store.SaveProjectAsync(
            new PipelineProject { Id = homeId, Name = "Home", TemplateIds = [] }, CancellationToken.None);

        // Assert: saving projects changed nothing about membership
        var store = CreateFreshStore();
        (await store.GetProjectByIdAsync(homeId, CancellationToken.None))!.TemplateIds.Should().Equal(template.Id);
        (await store.GetProjectByIdAsync(otherId, CancellationToken.None))!.TemplateIds.Should().BeEmpty();
        (await store.LoadTemplatesForProjectAsync(homeId, CancellationToken.None)).Should().ContainSingle(t => t.Id == template.Id);
    }

    [Fact]
    public async Task SaveProjectAsync_DoesNotStoreAMembershipListInTheSettings()
    {
        var projectId = Guid.NewGuid().ToString();

        await _store.SaveProjectAsync(
            new PipelineProject { Id = projectId, Name = "P", TemplateIds = ["a", "b"] }, CancellationToken.None);

        await using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entity = await db.Projects.FindAsync(Guid.Parse(projectId));
        var stored = System.Text.Json.JsonSerializer.Deserialize<PipelineProject>(entity!.Settings!, PipelineJsonOptions.Default);
        stored!.TemplateIds.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadProjectsAsync_StaleTemplateIdsInSettingsJson_AreIgnored()
    {
        // Arrange: Settings JSON saved before membership moved to the templates still lists a template
        // that belongs to another project.
        var projectGuid = Guid.NewGuid();
        var otherGuid = Guid.NewGuid();
        var ownTemplate = Guid.NewGuid();
        var foreignTemplate = Guid.NewGuid();
        var staleJson = System.Text.Json.JsonSerializer.Serialize(
            new PipelineProject { Id = projectGuid.ToString(), Name = "P", TemplateIds = [foreignTemplate.ToString()] },
            PipelineJsonOptions.Default);

        await using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.Projects.Add(new ProjectEntity { Id = projectGuid, Name = "P", Enabled = true, Settings = staleJson });
            db.Projects.Add(new ProjectEntity { Id = otherGuid, Name = "Other", Enabled = true });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity { Id = ownTemplate, ProjectId = projectGuid, Name = "Own" });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity { Id = foreignTemplate, ProjectId = otherGuid, Name = "Foreign" });
            await db.SaveChangesAsync();
        }

        // Act
        var projects = await CreateFreshStore().LoadProjectsAsync(CancellationToken.None);

        // Assert
        projects.Single(p => p.Id == projectGuid.ToString()).TemplateIds.Should().Equal(ownTemplate.ToString());
        projects.Single(p => p.Id == otherGuid.ToString()).TemplateIds.Should().Equal(foreignTemplate.ToString());
    }

    [Fact]
    public async Task LoadProjectsAsync_ListsEachProjectsTemplatesByName()
    {
        var projectId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject { Id = projectId, Name = "P" }, CancellationToken.None);
        var names = new[] { "beta", "Alpha", "gamma", "alpha" };
        var ids = new Dictionary<string, string>();
        foreach (var (name, index) in names.Select((n, i) => (n, i)))
        {
            var template = new PipelineJobTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Name = name,
                IssueProviderId = $"ip{index}",
                RepoProviderId = $"rp{index}"
            };
            ids[name] = template.Id;
            await _store.SaveTemplateAsync(projectId, template, CancellationToken.None);
        }

        var store = CreateFreshStore();
        var project = (await store.LoadProjectsAsync(CancellationToken.None)).Single(p => p.Id == projectId);
        var templates = await store.LoadTemplatesForProjectAsync(projectId, CancellationToken.None);

        // Case-insensitive by name; for names equal except for case, "Alpha" sorts before "alpha" (ordinal).
        var expected = new[] { ids["Alpha"], ids["alpha"], ids["beta"], ids["gamma"] };
        project.TemplateIds.Should().Equal(expected);
        templates.Select(t => t.Id).Should().Equal(expected);
    }

    [Fact]
    public async Task MoveTemplateAsync_FromDefaultToXThenToY_ListsItOnlyUnderTheTarget()
    {
        // Regression for #3143: a move must leave the template in exactly one project.
        var defaultId = WellKnownIds.DefaultProjectId;
        var xId = Guid.NewGuid().ToString();
        var yId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject { Id = defaultId, Name = "Default" }, CancellationToken.None);
        await _store.SaveProjectAsync(new PipelineProject { Id = xId, Name = "X" }, CancellationToken.None);
        await _store.SaveProjectAsync(new PipelineProject { Id = yId, Name = "Y" }, CancellationToken.None);
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T1",
            IssueProviderId = "ip1",
            RepoProviderId = "rp1"
        };
        await _store.SaveTemplateAsync(defaultId, template, CancellationToken.None);

        await _store.MoveTemplateAsync(defaultId, xId, template.Id, CancellationToken.None);
        await AssertOnlyListedUnderAsync(xId);

        await _store.MoveTemplateAsync(xId, yId, template.Id, CancellationToken.None);
        await AssertOnlyListedUnderAsync(yId);

        async Task AssertOnlyListedUnderAsync(string targetId)
        {
            var store = CreateFreshStore();
            var listing = (await store.LoadProjectsAsync(CancellationToken.None))
                .Where(p => p.TemplateIds.Contains(template.Id))
                .Select(p => p.Id);
            listing.Should().Equal(targetId);
            (await store.LoadTemplatesForProjectAsync(targetId, CancellationToken.None)).Should().ContainSingle(t => t.Id == template.Id);

            await using var db = new InMemoryPipelineDbContext(_dbOptions);
            (await db.PipelineJobTemplates.FindAsync(Guid.Parse(template.Id)))!.ProjectId.Should().Be(Guid.Parse(targetId));
        }
    }

    [Fact]
    public async Task MoveTemplateAsync_ToAMissingProject_LeavesTheTemplateWhereItIs()
    {
        var sourceId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject { Id = sourceId, Name = "Source" }, CancellationToken.None);
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T1",
            IssueProviderId = "ip1",
            RepoProviderId = "rp1"
        };
        await _store.SaveTemplateAsync(sourceId, template, CancellationToken.None);

        await _store.MoveTemplateAsync(sourceId, Guid.NewGuid().ToString(), template.Id, CancellationToken.None);

        (await CreateFreshStore().GetProjectByIdAsync(sourceId, CancellationToken.None))!
            .TemplateIds.Should().Equal(template.Id);
    }

    [Fact]
    public async Task SaveTemplateAsync_ToAnotherProject_MovesIt()
    {
        var firstId = Guid.NewGuid().ToString();
        var secondId = Guid.NewGuid().ToString();
        await _store.SaveProjectAsync(new PipelineProject { Id = firstId, Name = "First" }, CancellationToken.None);
        await _store.SaveProjectAsync(new PipelineProject { Id = secondId, Name = "Second" }, CancellationToken.None);
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T1",
            IssueProviderId = "ip1",
            RepoProviderId = "rp1"
        };

        await _store.SaveTemplateAsync(firstId, template, CancellationToken.None);
        await _store.SaveTemplateAsync(secondId, template, CancellationToken.None);

        var projects = await CreateFreshStore().LoadProjectsAsync(CancellationToken.None);
        projects.Single(p => p.Id == firstId).TemplateIds.Should().BeEmpty();
        projects.Single(p => p.Id == secondId).TemplateIds.Should().Equal(template.Id);
    }

    [Fact]
    public async Task GetProjectByIdAsync_WithDefaultProjectId_ThrowsArgumentException()
    {
        // default(ProjectId).Value is null — the guard added to fail fast instead of silently returning null
        var act = () => _store.GetProjectByIdAsync(default, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*ProjectId must not be default*");
    }

    [Fact]
    public async Task DeleteProjectAsync_WithDefaultProjectId_ThrowsArgumentException()
    {
        // default(ProjectId).Value is null — the guard added to fail fast instead of silently no-oping
        var act = () => _store.DeleteProjectAsync(default, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*ProjectId must not be default*");
    }

    // ── Helper: InMemoryDbContextFactory ────────────────────────────────

    private Task SaveNamedConfigurationAsync(string kind, string id, string displayName) => kind switch
    {
        "AgentProfile" => _store.SaveAgentProfileAsync(
            new AgentProfile { Id = id, DisplayName = displayName }, CancellationToken.None),
        "QualityGate" => _store.SaveQualityGateConfigAsync(
            new QualityGateConfiguration { Id = id, DisplayName = displayName }, CancellationToken.None),
        "Reviewer" => _store.SaveReviewerConfigAsync(
            new ReviewerConfiguration { Id = id, DisplayName = displayName, Agents = [] },
            CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private Task DeleteNamedConfigurationAsync(string kind, string id) => kind switch
    {
        "AgentProfile" => _store.DeleteAgentProfileAsync(id, CancellationToken.None),
        "QualityGate" => _store.DeleteQualityGateConfigAsync(id, CancellationToken.None),
        "Reviewer" => _store.DeleteReviewerConfigAsync(id, CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private async Task<IReadOnlyList<string>> LoadNamedConfigurationIdsAsync(string kind)
    {
        switch (kind)
        {
            case "AgentProfile":
                return (await _store.LoadAgentProfilesAsync(CancellationToken.None))
                    .Select(p => p.Id).ToList();
            case "QualityGate":
                return (await _store.LoadQualityGateConfigsAsync(CancellationToken.None))
                    .Select(c => c.Id).ToList();
            case "Reviewer":
                return (await _store.LoadReviewerConfigsAsync(CancellationToken.None))
                    .Select(c => c.Id).ToList();
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private async Task<string?> LoadStoredNameAsync(string kind, Guid id)
    {
        await using var db = new InMemoryPipelineDbContext(_dbOptions);
        return kind switch
        {
            "AgentProfile" => (await db.AgentProfiles.FindAsync(id))?.Name,
            "QualityGate" => (await db.QualityGateConfigs.FindAsync(id))?.Name,
            "Reviewer" => (await db.ReviewerConfigs.FindAsync(id))?.Name,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private async Task<Guid> SeedRowWithDifferentJsonIdAsync(string kind, string jsonId)
    {
        var rowKey = Guid.NewGuid();
        await using var db = new InMemoryPipelineDbContext(_dbOptions);
        switch (kind)
        {
            case "AgentProfile":
                db.AgentProfiles.Add(new AgentProfileEntity
                {
                    Id = rowKey,
                    Name = "Seeded",
                    Configuration = ToJson(new AgentProfile { Id = jsonId, DisplayName = "Seeded" })
                });
                break;
            case "QualityGate":
                db.QualityGateConfigs.Add(new QualityGateConfigEntity
                {
                    Id = rowKey,
                    Name = "Seeded",
                    Configuration = ToJson(new QualityGateConfiguration { Id = jsonId, DisplayName = "Seeded" })
                });
                break;
            case "Reviewer":
                db.ReviewerConfigs.Add(new ReviewerConfigEntity
                {
                    Id = rowKey,
                    Name = "Seeded",
                    Configuration = ToJson(new ReviewerConfiguration { Id = jsonId, DisplayName = "Seeded", Agents = [] })
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
        await db.SaveChangesAsync();
        return rowKey;
    }

    private static string ToJson<T>(T value) =>
        System.Text.Json.JsonSerializer.Serialize(value, PipelineJsonOptions.Default);

    private PostgresConfigurationStore CreateFreshStore()
    {
        var factory = new InMemoryDbContextFactory(_dbOptions);
        return new PostgresConfigurationStore(factory);
    }

    /// <summary>
    /// Custom PipelineDbContext subclass that configures value converters for JsonDocument
    /// (not natively supported by InMemory provider) and removes Postgres-specific configs.
    /// </summary>
    private sealed class InMemoryPipelineDbContext : PipelineDbContext
    {
        public InMemoryPipelineDbContext(DbContextOptions<PipelineDbContext> options)
            : base(options) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Remove RowVersion concurrency token config for InMemory
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var rowVersionProp = entityType.FindProperty("RowVersion");
                if (rowVersionProp != null)
                {
                    rowVersionProp.IsConcurrencyToken = false;
                    rowVersionProp.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }

            // Remove filter-based unique indexes (not supported by InMemory)
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var indexesToRemove = entityType.GetIndexes()
                    .Where(i => i.GetFilter() != null)
                    .ToList();
                foreach (var index in indexesToRemove)
                {
                    entityType.RemoveIndex(index);
                }
            }
        }
    }

    /// <summary>
    /// IDbContextFactory implementation backed by InMemory provider for unit testing.
    /// Returns InMemoryPipelineDbContext which has JsonDocument value converters.
    /// </summary>
    private sealed class InMemoryDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;

        public InMemoryDbContextFactory(DbContextOptions<PipelineDbContext> options)
            => _options = options;

        public PipelineDbContext CreateDbContext()
            => new InMemoryPipelineDbContext(_options);

        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }
}
