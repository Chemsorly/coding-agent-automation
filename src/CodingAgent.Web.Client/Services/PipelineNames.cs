using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.Services;

/// <summary>Names the pipeline of a run, a work item or an issue by the connection it came through.</summary>
public sealed class PipelineNames(IUiConfigClient config, ILogger<PipelineNames> logger)
{
    private IReadOnlyList<UiPipelineName> _all = [];

    /// <summary>Loads the names. A failure keeps the last list: the pages then show the project only.</summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            _all = await config.GetPipelineNamesAsync(ct);
        }
        catch (OperationCanceledException) { /* The page is gone. */ }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The pipeline names could not be loaded");
        }
    }

    /// <summary>
    /// The pipeline that uses this tracker or repository. Null for a project's own epic tracker, for the fixed value of a
    /// consolidation or a triage started by hand, and for a deleted pipeline.
    /// </summary>
    public UiPipelineName? ForConnection(string? connectionId) =>
        string.IsNullOrEmpty(connectionId)
            ? null
            : _all.Where(p => p.IssueProviderId == connectionId || p.RepoProviderId == connectionId)
                .OrderByDescending(p => p.Enabled)
                .FirstOrDefault();

    /// <summary>The pipeline of a run. The review of a brain works on the brain, so it has none.</summary>
    public UiPipelineName? ForRun(PipelineRunSummary run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.ConsolidationType switch
        {
            null => ForConnection(run.IssueProviderConfigId),
            ConsolidationRunType.RefactoringDetection => _all.FirstOrDefault(p => p.Id == run.ConsolidationTemplateId),
            _ => null,
        };
    }

    /// <summary>The pipeline of a run, else its project, followed by " · "; empty when neither is known.</summary>
    public string PrefixFor(PipelineRunSummary run)
    {
        var name = ForRun(run)?.Name ?? run.ProjectName;
        return string.IsNullOrEmpty(name) ? "" : $"{name} · ";
    }
}
