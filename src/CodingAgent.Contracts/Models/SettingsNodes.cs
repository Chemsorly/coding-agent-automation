namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Constants for settings tree navigation node IDs.
/// Used by SettingsTreeNav and Settings.razor to avoid magic strings.
/// </summary>
public static class SettingsNodes
{
    public const string ProvidersIssue = "providers-issue";
    public const string ProvidersRepository = "providers-repository";

    /// <summary>The former agent provider node (spec 053 req 1.6). Old deep links to it open <see cref="AgentProfiles"/>.</summary>
    public const string ProvidersAgent = "providers-agent";
    public const string ProvidersPipeline = "providers-pipeline";
    public const string PipelineGeneral = "pipeline-general";
    public const string PipelineLoop = "pipeline-loop";
    public const string PipelinePrompts = "pipeline-prompts";
    public const string PipelineCi = "pipeline-ci";
    public const string PipelineCodeReview = "pipeline-code-review";
    public const string PipelineDecomposition = "pipeline-decomposition";
    public const string PipelineConsolidation = "pipeline-consolidation";
    public const string PipelineTriage = "pipeline-triage";
    /// <summary>
    /// The former Advanced node, split into <see cref="IssueImages"/> and <see cref="RetentionDelivery"/>; its brain
    /// settings moved to Consolidation. Old deep links to it open <see cref="RetentionDelivery"/>.
    /// </summary>
    public const string PipelineAdvanced = "pipeline-advanced";
    /// <summary>Settings → System → Issue images.</summary>
    public const string IssueImages = "system-issue-images";
    /// <summary>Settings → System → Retention &amp; delivery.</summary>
    public const string RetentionDelivery = "system-retention-delivery";
    /// <summary>Spec 059: Settings → System → Notifications.</summary>
    public const string Notifications = "system-notifications";
    public const string AgentProfiles = "agent-profiles";
    public const string AgentRouting = "agent-routing";
    /// <summary>Spec 057: Settings → Agents → Capacity.</summary>
    public const string AgentCapacity = "agent-capacity";
    /// <summary>Spec 056: Settings → Agents → Credentials.</summary>
    public const string AgentCredentials = "agent-credentials";
    public const string QualityGateConfigs = "quality-gate-configs";
    public const string ReviewerConfigs = "reviewer-configs";
    public const string Projects = "projects";
    public const string ProjectDetail = "project-detail";

    /// <summary>The tree node of one project's page (<c>/projects/{id}</c>).</summary>
    public static string ForProject(string projectId) => $"{ProjectDetail}:{projectId}";
    public const string ConfigImportExport = "config-import-export";
}
