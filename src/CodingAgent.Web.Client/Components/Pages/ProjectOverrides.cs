using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Components.Pages;

/// <summary>
/// One setting a project can override: where it stands on the project, and what the global value is. The value is an
/// <see cref="int"/>, <see cref="bool"/>, <see cref="FindingSeverity"/>, <see cref="string"/> or a list of paths; null
/// inherits the global one.
/// </summary>
/// <param name="Setting">The path of the setting, as in <see cref="PipelineSettingsValidator.ProjectOverridablePaths"/>.</param>
public sealed record ProjectOverride(
    string Group,
    string Label,
    string Setting,
    Func<PipelineProject, object?> Get,
    Func<PipelineProject, object?, PipelineProject> Set,
    Func<PipelineConfiguration, object> Global)
{
    /// <summary>The unit a number is shown in.</summary>
    public SettingUnit Unit { get; init; }

    /// <summary>The API keeps the stored value when a project admin saves.</summary>
    public bool GlobalAdminOnly { get; init; }
}

/// <summary>Every setting a project can override, in the order the project's Settings tab lists them.</summary>
public static class ProjectOverrides
{
    public static IReadOnlyList<ProjectOverride> All { get; } =
    [
        Int("Retries & Timeouts", "Max Retries", nameof(PipelineConfiguration.MaxRetries), p => p.MaxRetries, (p, v) => p with { MaxRetries = v }, c => c.MaxRetries),
        Int("Retries & Timeouts", "Max Analysis Retries", nameof(PipelineConfiguration.MaxAnalysisRetries), p => p.MaxAnalysisRetries, (p, v) => p with { MaxAnalysisRetries = v }, c => c.MaxAnalysisRetries),
        Int("Retries & Timeouts", "Agent Timeout (minutes)", nameof(PipelineConfiguration.AgentTimeout), p => Minutes(p.AgentTimeout), (p, v) => p with { AgentTimeout = FromMinutes(v) }, c => (int)c.AgentTimeout.TotalMinutes) with { Unit = SettingUnit.Minutes },
        Int("Retries & Timeouts", "Max Infrastructure Retries", nameof(PipelineConfiguration.MaxInfrastructureRetries), p => p.MaxInfrastructureRetries, (p, v) => p with { MaxInfrastructureRetries = v }, c => c.MaxInfrastructureRetries),
        Int("Retries & Timeouts", "Stall Warning Interval (seconds)", nameof(PipelineConfiguration.StallWarningInterval), p => Seconds(p.StallWarningInterval), (p, v) => p with { StallWarningInterval = FromSeconds(v) }, c => (int)c.StallWarningInterval.TotalSeconds) with { Unit = SettingUnit.Seconds },
        Int("Retries & Timeouts", "Feedback Timeout (seconds)", nameof(PipelineConfiguration.FeedbackTimeoutSeconds), p => p.FeedbackTimeoutSeconds, (p, v) => p with { FeedbackTimeoutSeconds = v }, c => c.FeedbackTimeoutSeconds),
        Bool("Analysis", "Baseline Health Check Enabled", nameof(PipelineConfiguration.BaselineHealthCheckEnabled), p => p.BaselineHealthCheckEnabled, (p, v) => p with { BaselineHealthCheckEnabled = v }, c => c.BaselineHealthCheckEnabled),
        Bool("Analysis", "Analysis Review Enabled", nameof(PipelineConfiguration.AnalysisReviewEnabled), p => p.AnalysisReviewEnabled, (p, v) => p with { AnalysisReviewEnabled = v }, c => c.AnalysisReviewEnabled),
        Int("Analysis", "Analysis Refresh After Commits", nameof(PipelineConfiguration.AnalysisCommitThreshold), p => p.AnalysisCommitThreshold, (p, v) => p with { AnalysisCommitThreshold = v }, c => c.AnalysisCommitThreshold),
        Int("External CI", "CI Timeout (minutes)", nameof(PipelineConfiguration.ExternalCiTimeout), p => Minutes(p.ExternalCiTimeout), (p, v) => p with { ExternalCiTimeout = FromMinutes(v) }, c => (int)c.ExternalCiTimeout.TotalMinutes) with { Unit = SettingUnit.Minutes },
        Int("External CI", "CI Poll Interval (seconds)", nameof(PipelineConfiguration.ExternalCiPollInterval), p => Seconds(p.ExternalCiPollInterval), (p, v) => p with { ExternalCiPollInterval = FromSeconds(v) }, c => (int)c.ExternalCiPollInterval.TotalSeconds) with { Unit = SettingUnit.Seconds },
        Int("External CI", "CI Not Started Timeout (minutes)", nameof(PipelineConfiguration.CiNotStartedTimeout), p => Minutes(p.CiNotStartedTimeout), (p, v) => p with { CiNotStartedTimeout = FromMinutes(v) }, c => (int)c.CiNotStartedTimeout.TotalMinutes) with { Unit = SettingUnit.Minutes },
        Int("External CI", "CI Not Started Max Retries", nameof(PipelineConfiguration.CiNotStartedMaxRetries), p => p.CiNotStartedMaxRetries, (p, v) => p with { CiNotStartedMaxRetries = v }, c => c.CiNotStartedMaxRetries),
        Int("External CI", "CI Re-Polls After Branch Moves", nameof(PipelineConfiguration.CiCancelledMoveMaxRetries), p => p.CiCancelledMoveMaxRetries, (p, v) => p with { CiCancelledMoveMaxRetries = v }, c => c.CiCancelledMoveMaxRetries),
        Int("Code Review", "Review Iterations in Implementation Runs (0 = off)", "CodeReview.MaxIterations", p => p.CodeReview?.MaxIterations, (p, v) => SetCodeReview(p, o => o with { MaxIterations = v }), c => c.CodeReview.MaxIterations),
        String("Code Review", "Fix Prompt", "CodeReview.FixPrompt", p => p.CodeReview?.FixPrompt, (p, v) => SetCodeReview(p, o => o with { FixPrompt = v }), c => c.CodeReview.FixPrompt ?? ""),
        Bool("Code Review", "Acceptance Criteria Check", nameof(PipelineConfiguration.AcceptanceCriteriaEnabled), p => p.AcceptanceCriteriaEnabled, (p, v) => p with { AcceptanceCriteriaEnabled = v }, c => c.AcceptanceCriteriaEnabled),
        Bool("Code Review", "Inline Comments on PR Reviews", "CodeReview.InlineComments.Enabled", p => p.CodeReview?.InlineComments?.Enabled, (p, v) => SetInlineComments(p, o => o with { Enabled = v }), c => c.CodeReview.InlineComments.Enabled),
        Severity("Code Review", "Minimum Severity for Inline Comments", "CodeReview.InlineComments.SeverityThreshold", p => p.CodeReview?.InlineComments?.SeverityThreshold, (p, v) => SetInlineComments(p, o => o with { SeverityThreshold = v }), c => c.CodeReview.InlineComments.SeverityThreshold),
        Int("Code Review", "Max Inline Comments per Review", "CodeReview.InlineComments.MaxInlineComments", p => p.CodeReview?.InlineComments?.MaxInlineComments, (p, v) => SetInlineComments(p, o => o with { MaxInlineComments = v }), c => c.CodeReview.InlineComments.MaxInlineComments),
        Bool("Code Review", "Prioritize Inline Comments by Severity", "CodeReview.InlineComments.OrderBySeverity", p => p.CodeReview?.InlineComments?.OrderBySeverity, (p, v) => SetInlineComments(p, o => o with { OrderBySeverity = v }), c => c.CodeReview.InlineComments.OrderBySeverity),
        Int("Code Review", "Format Correction Retries", "CodeReview.InlineComments.MaxRetries", p => p.CodeReview?.InlineComments?.MaxRetries, (p, v) => SetInlineComments(p, o => o with { MaxRetries = v }), c => c.CodeReview.InlineComments.MaxRetries),
        Int("Decomposition", "Max Sub-Issues Per Epic", nameof(PipelineConfiguration.MaxDecompositionSubIssues), p => p.MaxDecompositionSubIssues, (p, v) => p with { MaxDecompositionSubIssues = v }, c => c.MaxDecompositionSubIssues),
        Int("Decomposition", "Max Files Per Sub-Issue", nameof(PipelineConfiguration.MaxDecompositionSubIssueFiles), p => p.MaxDecompositionSubIssueFiles, (p, v) => p with { MaxDecompositionSubIssueFiles = v }, c => c.MaxDecompositionSubIssueFiles),
        Int("Decomposition", "Max Open Issues for Context", nameof(PipelineConfiguration.MaxOpenIssuesForContext), p => p.MaxOpenIssuesForContext, (p, v) => p with { MaxOpenIssuesForContext = v }, c => c.MaxOpenIssuesForContext),
        Int("Consolidation", "Max Refactoring Proposals", nameof(PipelineConfiguration.MaxRefactoringProposals), p => p.MaxRefactoringProposals, (p, v) => p with { MaxRefactoringProposals = v }, c => c.MaxRefactoringProposals),
        Bool("Consolidation", "Refactoring Review Enabled", nameof(PipelineConfiguration.RefactoringReviewEnabled), p => p.RefactoringReviewEnabled, (p, v) => p with { RefactoringReviewEnabled = v }, c => c.RefactoringReviewEnabled),
        Bool("Consolidation", "Brain Consolidation Review Enabled", nameof(PipelineConfiguration.BrainConsolidationReviewEnabled), p => p.BrainConsolidationReviewEnabled, (p, v) => p with { BrainConsolidationReviewEnabled = v }, c => c.BrainConsolidationReviewEnabled) with { GlobalAdminOnly = true },
        Bool("Consolidation", "Brain Read-Only", nameof(PipelineConfiguration.BrainReadOnly), p => p.BrainReadOnly, (p, v) => p with { BrainReadOnly = v }, c => c.BrainReadOnly) with { GlobalAdminOnly = true },
        Bool("Triage", "Triage Review Enabled", nameof(PipelineConfiguration.TriageReviewEnabled), p => p.TriageReviewEnabled, (p, v) => p with { TriageReviewEnabled = v }, c => c.TriageReviewEnabled),
        String("Prompts", "Analysis Prompt", nameof(PipelineConfiguration.AnalysisPrompt), p => p.AnalysisPrompt, (p, v) => p with { AnalysisPrompt = v }, c => c.AnalysisPrompt),
        String("Prompts", "Implementation Prompt", nameof(PipelineConfiguration.ImplementationPrompt), p => p.ImplementationPrompt, (p, v) => p with { ImplementationPrompt = v }, c => c.ImplementationPrompt),
        String("Prompts", "Analysis Review Prompt", nameof(PipelineConfiguration.AnalysisReviewPrompt), p => p.AnalysisReviewPrompt, (p, v) => p with { AnalysisReviewPrompt = v }, c => c.AnalysisReviewPrompt),
        String("Prompts", "Analysis Refinement Prompt", nameof(PipelineConfiguration.AnalysisRefinementPrompt), p => p.AnalysisRefinementPrompt, (p, v) => p with { AnalysisRefinementPrompt = v }, c => c.AnalysisRefinementPrompt),
        new("Commit Blacklist", "Blacklisted Paths", nameof(PipelineConfiguration.BlacklistedPaths), p => p.BlacklistedPaths,
            (p, v) => p with { BlacklistedPaths = (IReadOnlyList<string>?)v }, c => c.BlacklistedPaths),
    ];

    private static ProjectOverride Int(string group, string label, string setting,
        Func<PipelineProject, int?> get, Func<PipelineProject, int?, PipelineProject> set, Func<PipelineConfiguration, int> global) =>
        new(group, label, setting, p => get(p), (p, v) => set(p, (int?)v), c => global(c));

    private static ProjectOverride Bool(string group, string label, string setting,
        Func<PipelineProject, bool?> get, Func<PipelineProject, bool?, PipelineProject> set, Func<PipelineConfiguration, bool> global) =>
        new(group, label, setting, p => get(p), (p, v) => set(p, (bool?)v), c => global(c));

    private static ProjectOverride Severity(string group, string label, string setting,
        Func<PipelineProject, FindingSeverity?> get, Func<PipelineProject, FindingSeverity?, PipelineProject> set,
        Func<PipelineConfiguration, FindingSeverity> global) =>
        new(group, label, setting, p => get(p), (p, v) => set(p, (FindingSeverity?)v), c => global(c));

    private static ProjectOverride String(string group, string label, string setting,
        Func<PipelineProject, string?> get, Func<PipelineProject, string?, PipelineProject> set, Func<PipelineConfiguration, string> global) =>
        new(group, label, setting, get, (p, v) => set(p, (string?)v), global);

    private static int? Minutes(TimeSpan? value) => value.HasValue ? (int)value.Value.TotalMinutes : null;
    private static int? Seconds(TimeSpan? value) => value.HasValue ? (int)value.Value.TotalSeconds : null;
    private static TimeSpan? FromMinutes(int? value) => value.HasValue ? TimeSpan.FromMinutes(value.Value) : null;
    private static TimeSpan? FromSeconds(int? value) => value.HasValue ? TimeSpan.FromSeconds(value.Value) : null;

    /// <summary>Changes the project's code review overrides; overrides with nothing set become null (inherit everything).</summary>
    private static PipelineProject SetCodeReview(PipelineProject project, Func<CodeReviewOverrides, CodeReviewOverrides> change)
    {
        var next = change(project.CodeReview ?? new CodeReviewOverrides());
        var empty = next.FixPrompt is null && next.MaxIterations is null && next.InlineComments is null;
        return project with { CodeReview = empty ? null : next };
    }

    private static PipelineProject SetInlineComments(PipelineProject project, Func<InlineCommentOverrides, InlineCommentOverrides> change)
    {
        var next = change(project.CodeReview?.InlineComments ?? new InlineCommentOverrides());
        var empty = next.Enabled is null && next.MaxInlineComments is null && next.MaxRetries is null
            && next.OrderBySeverity is null && next.SeverityThreshold is null;
        return SetCodeReview(project, o => o with { InlineComments = empty ? null : next });
    }
}
