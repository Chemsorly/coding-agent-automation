using CodingAgent.Contracts.Ui;

namespace CodingAgent.Web.Ui;

/// <summary>The configuration every role's pages read (spec 051 2.1a).</summary>
public interface IUiConfigClient
{
    /// <summary>The projects the user can read, by name.</summary>
    Task<IReadOnlyList<UiProject>> GetProjectsAsync(CancellationToken ct = default);

    /// <summary>The templates of a project the user can read.</summary>
    Task<IReadOnlyList<UiTemplate>> GetTemplatesAsync(string projectId, CancellationToken ct = default);

    Task<UiPipelineSettings> GetPipelineSettingsAsync(CancellationToken ct = default);

    /// <summary>The pipelines the user can read, disabled ones included, by name.</summary>
    Task<IReadOnlyList<UiPipelineName>> GetPipelineNamesAsync(CancellationToken ct = default);

    /// <summary>The Pipelines page: the readable projects' templates and the configuration the template table shows.</summary>
    Task<UiPipelinesPage> GetPipelinesPageAsync(CancellationToken ct = default);
}

public sealed class UiConfigClient(HttpClient http, IUiAccessTokenSource tokens) : UiApiClient(http, tokens), IUiConfigClient
{
    public Task<IReadOnlyList<UiProject>> GetProjectsAsync(CancellationToken ct = default) =>
        GetAsync("/api/ui/projects", UiJsonContext.Default.IReadOnlyListUiProject, ct);

    public Task<IReadOnlyList<UiTemplate>> GetTemplatesAsync(string projectId, CancellationToken ct = default) =>
        GetAsync($"/api/ui/projects/{Uri.EscapeDataString(projectId)}/templates", UiJsonContext.Default.IReadOnlyListUiTemplate, ct);

    public Task<UiPipelineSettings> GetPipelineSettingsAsync(CancellationToken ct = default) =>
        GetAsync("/api/ui/pipeline-settings", UiJsonContext.Default.UiPipelineSettings, ct);

    public Task<IReadOnlyList<UiPipelineName>> GetPipelineNamesAsync(CancellationToken ct = default) =>
        GetAsync("/api/ui/pipeline-names", UiJsonContext.Default.IReadOnlyListUiPipelineName, ct);

    public Task<UiPipelinesPage> GetPipelinesPageAsync(CancellationToken ct = default) =>
        GetAsync("/api/ui/pipelines", UiJsonContext.Default.UiPipelinesPage, ct);
}
