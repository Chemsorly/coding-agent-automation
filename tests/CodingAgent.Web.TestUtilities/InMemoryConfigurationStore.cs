using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.TestUtilities;

/// <summary>
/// In-memory implementation of <c>IConfigurationStore</c> for use as a test double, shared by the
/// unit, integration and E2E test projects.
/// Pre-seeded with default pipeline config and provider configs via <see cref="SeedDefaults"/>.
/// </summary>
public sealed class InMemoryConfigurationStore : IConfigurationStore, IAgentProfileStore, IConnectionStore
{
    private PipelineConfiguration _pipelineConfig = new()
    {
        WorkspaceBaseDirectory = Path.Combine(Path.GetTempPath(), "e2e-workspaces"),
        MaxRetries = 3,
        AgentTimeout = TimeSpan.FromMinutes(2),
        CodeReview = new CodeReviewConfiguration { }
    };

    private readonly List<ProviderConfig> _providerConfigs = new();
    private readonly List<AgentProfile> _agentProfiles = new();
    private readonly List<QualityGateConfiguration> _qualityGateConfigs = new();
    private readonly List<ReviewerConfiguration> _reviewerConfigs = new();
    private readonly List<PipelineProject> _projects = new();
    private readonly List<PipelineJobTemplate> _templates = new();
    private readonly Dictionary<string, string> _templateProjects = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Func<IEnumerable<ProviderConfig>> _extraProviderConfigs;

    public InMemoryConfigurationStore() : this(() => [])
    {
    }

    /// <summary>
    /// Seeds the defaults plus the provider configs <paramref name="extraProviderConfigs"/> returns.
    /// It is called again on every <see cref="Reset"/>, so each reseed gets fresh instances.
    /// </summary>
    public InMemoryConfigurationStore(Func<IEnumerable<ProviderConfig>> extraProviderConfigs)
    {
        _extraProviderConfigs = extraProviderConfigs;
        SeedDefaults();
    }

    public void Reset()
    {
        _pipelineConfig = new PipelineConfiguration
        {
            WorkspaceBaseDirectory = Path.Combine(Path.GetTempPath(), "e2e-workspaces"),
            MaxRetries = 3,
            AgentTimeout = TimeSpan.FromMinutes(2),
            CodeReview = new CodeReviewConfiguration { }
        };
        _providerConfigs.Clear();
        _agentProfiles.Clear();
        _qualityGateConfigs.Clear();
        _reviewerConfigs.Clear();
        _projects.Clear();
        _templates.Clear();
        _templateProjects.Clear();
        SeedDefaults();
    }

    public void SeedDefaults()
    {
        // Only seed if not already seeded (prevent duplicates)
        if (_providerConfigs.Count > 0) return;

        _providerConfigs.AddRange(new[]
        {
            new ProviderConfig { Id = "issue-e2e", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "E2E Issue Provider" },
            new ProviderConfig { Id = "repo-e2e", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "E2E Repo Provider" },
            new ProviderConfig { Id = "agent-e2e", Kind = ProviderKind.Agent, ProviderType = "KiroCli", DisplayName = "E2E Agent Provider",
                Settings = new Dictionary<string, string> { [ProviderSettingKeys.Model] = "test-model" } }
        });
        _providerConfigs.AddRange(_extraProviderConfigs());

        _qualityGateConfigs.Add(new QualityGateConfiguration
        {
            Id = "qg-e2e",
            DisplayName = "E2E Quality Gate",
            CompilationCommand = "echo",
            CompilationArguments = ["ok"],
            TestCommand = "echo",
            TestArguments = ["ok"],
            Enabled = true
        });

        _projects.Add(new PipelineProject
        {
            Id = WellKnownIds.DefaultProjectId,
            Name = "Default",
            Enabled = true,
            TemplateIds = new List<string>()
        });

        // Stable project for the E2E scoped-operator binding. The Default project (all-zeros GUID)
        // takes no project bindings, so this non-default project is used instead.
        _projects.Add(new PipelineProject
        {
            Id = "e2e00000-0000-0000-0000-000000000001",
            Name = "E2E Team",
            Enabled = true,
            TemplateIds = new List<string>()
        });
    }

    // Pipeline config
    public Task<PipelineConfiguration> LoadPipelineConfigAsync(CancellationToken ct) =>
        Task.FromResult(_pipelineConfig);

    public Task SavePipelineConfigAsync(PipelineConfiguration config, CancellationToken ct)
    {
        _pipelineConfig = config;
        return Task.CompletedTask;
    }

    public async Task UpdatePipelineConfigAsync(Func<PipelineConfiguration, PipelineConfiguration> transform, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { _pipelineConfig = transform(_pipelineConfig); }
        finally { _lock.Release(); }
    }

    // Provider configs
    public Task<IReadOnlyList<ProviderConfig>> LoadProviderConfigsAsync(ProviderKind kind, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderConfig>>(_providerConfigs.Where(c => c.Kind == kind).ToList());

    public Task<ProviderConfig?> GetProviderConfigByIdAsync(string id, ProviderKind kind, CancellationToken ct) =>
        Task.FromResult(_providerConfigs.FirstOrDefault(c => c.Id == id && c.Kind == kind));

    public Task SaveProviderConfigAsync(ProviderConfig config, CancellationToken ct)
    {
        // As in the database store: a save of a stored connection keeps its kind and its owner.
        var stored = _providerConfigs.FirstOrDefault(c => c.Id == config.Id);
        if (stored is not null && stored.Kind != config.Kind)
            throw new ArgumentException("A connection keeps its kind.");
        _providerConfigs.RemoveAll(c => c.Id == config.Id);
        _providerConfigs.Add(stored is null ? config : config.WithOwner(stored.OwnerProjectId));
        return Task.CompletedTask;
    }

    public Task DeleteProviderConfigAsync(string id, ProviderKind kind, CancellationToken ct)
    {
        _providerConfigs.RemoveAll(c => c.Id == id && c.Kind == kind);
        return Task.CompletedTask;
    }

    public Task AddAsync(
        IReadOnlyList<ProviderConfig> connections, PipelineJobTemplate? template, string? templateProjectId, CancellationToken ct)
    {
        // All or nothing, as in the database store.
        if (connections.Any(c => _providerConfigs.Exists(stored => stored.Id == c.Id)))
            throw new InvalidOperationException("A connection with this ID exists.");
        if (template is not null && !_projects.Exists(p => p.Id == templateProjectId))
            throw new ArgumentException($"Project {templateProjectId} does not exist.");
        _providerConfigs.AddRange(connections);
        return template is null ? Task.CompletedTask : SaveTemplateAsync(templateProjectId!, template, ct);
    }

    public Task SetOwnerAsync(IReadOnlyCollection<string> connectionIds, string? projectId, CancellationToken ct)
    {
        for (var i = 0; i < _providerConfigs.Count; i++)
        {
            if (connectionIds.Contains(_providerConfigs[i].Id))
                _providerConfigs[i] = _providerConfigs[i].WithOwner(projectId);
        }
        return Task.CompletedTask;
    }

    // Agent profiles
    public Task<IReadOnlyList<AgentProfile>> LoadAgentProfilesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AgentProfile>>(_agentProfiles.ToList());

    public Task SaveAgentProfileAsync(AgentProfile profile, CancellationToken ct)
    {
        _agentProfiles.RemoveAll(p => p.Id == profile.Id);
        _agentProfiles.Add(profile);
        return Task.CompletedTask;
    }

    public Task DeleteAgentProfileAsync(string id, CancellationToken ct)
    {
        _agentProfiles.RemoveAll(p => p.Id == id);
        return Task.CompletedTask;
    }

    // Quality gate configs
    public Task<IReadOnlyList<QualityGateConfiguration>> LoadQualityGateConfigsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<QualityGateConfiguration>>(_qualityGateConfigs.ToList());

    public Task SaveQualityGateConfigAsync(QualityGateConfiguration config, CancellationToken ct)
    {
        _qualityGateConfigs.RemoveAll(c => c.Id == config.Id);
        _qualityGateConfigs.Add(config);
        return Task.CompletedTask;
    }

    public Task DeleteQualityGateConfigAsync(string id, CancellationToken ct)
    {
        _qualityGateConfigs.RemoveAll(c => c.Id == id);
        return Task.CompletedTask;
    }

    // Reviewer configs
    public Task<IReadOnlyList<ReviewerConfiguration>> LoadReviewerConfigsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ReviewerConfiguration>>(_reviewerConfigs.ToList());

    public Task SaveReviewerConfigAsync(ReviewerConfiguration config, CancellationToken ct)
    {
        _reviewerConfigs.RemoveAll(c => c.Id == config.Id);
        _reviewerConfigs.Add(config);
        return Task.CompletedTask;
    }

    public Task DeleteReviewerConfigAsync(string id, CancellationToken ct)
    {
        _reviewerConfigs.RemoveAll(c => c.Id == id);
        return Task.CompletedTask;
    }

    public Task ResetReviewerConfigsToDefaultAsync(CancellationToken ct)
    {
        _reviewerConfigs.Clear();
        _reviewerConfigs.AddRange(PipelineConfigurationDefaults.DefaultReviewerConfigurations);
        return Task.CompletedTask;
    }

    // Projects. As in the database store, a template's own project is the only membership record:
    // PipelineProject.TemplateIds is derived on load, in TemplateOrder, and ignored on save.
    public Task<IReadOnlyList<PipelineProject>> LoadProjectsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PipelineProject>>(_projects.Select(WithMembers).ToList());

    public Task<PipelineProject?> GetProjectByIdAsync(ProjectId id, CancellationToken ct) =>
        Task.FromResult(_projects.Where(p => p.Id == id.Value).Select(WithMembers).FirstOrDefault());

    public Task SaveProjectAsync(PipelineProject project, CancellationToken ct)
    {
        _projects.RemoveAll(p => p.Id == project.Id);
        _projects.Add(project with { TemplateIds = [] });
        return Task.CompletedTask;
    }

    public Task DeleteProjectAsync(ProjectId id, CancellationToken ct)
    {
        _projects.RemoveAll(p => p.Id == id.Value);

        // The deleted project's templates move to the Default project.
        foreach (var templateId in _templateProjects.Where(kv => kv.Value == id.Value).Select(kv => kv.Key).ToList())
            _templateProjects[templateId] = WellKnownIds.DefaultProjectId;
        MoveConnections(id.Value, WellKnownIds.DefaultProjectId, _ => true);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PipelineJobTemplate>> LoadTemplatesForProjectAsync(ProjectId projectId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PipelineJobTemplate>>(MembersOf(projectId.Value).ToList());

    public Task<IReadOnlyList<PipelineJobTemplate>> LoadAllTemplatesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PipelineJobTemplate>>(_templates.ToList());

    public Task SaveTemplateAsync(ProjectId projectId, PipelineJobTemplate template, CancellationToken ct)
    {
        _templates.RemoveAll(t => t.Id == template.Id);
        _templates.Add(template);
        _templateProjects[template.Id] = projectId.Value;
        return Task.CompletedTask;
    }

    public Task DeleteTemplateAsync(ProjectId projectId, TemplateId templateId, CancellationToken ct)
    {
        _templates.RemoveAll(t => t.Id == templateId.Value);
        _templateProjects.Remove(templateId.Value);
        return Task.CompletedTask;
    }

    public Task MoveTemplateAsync(ProjectId sourceProjectId, ProjectId targetProjectId, TemplateId templateId, CancellationToken ct)
    {
        // A template must always point at a project that exists, or it would drop out of every project.
        if (_projects.Any(p => p.Id == targetProjectId.Value) && _templateProjects.TryGetValue(templateId.Value, out var source))
        {
            _templateProjects[templateId.Value] = targetProjectId.Value;
            var template = _templates.Find(t => t.Id == templateId.Value);
            string?[] used = [template?.RepoProviderId, template?.IssueProviderId, template?.BrainProviderId, template?.PipelineProviderId];
            MoveConnections(source, targetProjectId.Value, connection => used.Contains(connection.Id));
        }
        return Task.CompletedTask;
    }

    /// <summary>The connections of a project change hands with its templates, as in the database store.</summary>
    private void MoveConnections(string source, string target, Func<ProviderConfig, bool> moves)
    {
        for (var i = 0; i < _providerConfigs.Count; i++)
        {
            if (_providerConfigs[i].OwnerProjectId == source && moves(_providerConfigs[i]))
                _providerConfigs[i] = _providerConfigs[i].WithOwner(target);
        }
    }

    public Task<bool> HasEnabledTemplatesAsync(CancellationToken ct) =>
        Task.FromResult(_templates.Any(t => t.Enabled));

    private PipelineProject WithMembers(PipelineProject project) =>
        project with { TemplateIds = MembersOf(project.Id).Select(t => t.Id).ToList() };

    private IEnumerable<PipelineJobTemplate> MembersOf(string projectId) =>
        TemplateOrder.ByName(
            _templates.Where(t => _templateProjects.GetValueOrDefault(t.Id) == projectId),
            t => t.Name,
            t => t.Id);
}
