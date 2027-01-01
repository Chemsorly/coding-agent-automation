namespace CodingAgent.Pipeline;

/// <summary>
/// Centralized constants for workspace-relative paths used by the pipeline
/// to store agent metadata, analysis output, and quality gate results.
/// </summary>
public static class AgentWorkspacePaths
{
    /// <summary>
    /// The root metadata directory inside target workspaces.
    /// </summary>
    public const string MetadataDirectory = ".agent";

    /// <summary>
    /// The file path (relative to workspace) where the agent writes its analysis.
    /// </summary>
    public const string AnalysisFilePath = ".agent/analysis.md";

    /// <summary>
    /// The file path (relative to workspace) where the agent writes its structured assessment.
    /// </summary>
    public const string AnalysisAssessmentFilePath = ".agent/analysis-assessment.json";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes consolidated
    /// review findings for the fix agent to read.
    /// </summary>
    public const string ReviewFindingsFilePath = ".agent/review-findings.md";

    /// <summary>
    /// The directory (relative to workspace) with the read-only clones of the project's other repositories, which the
    /// project reviewers read. It is inside <see cref="MetadataDirectory"/>, so the clones never show up in the diff
    /// or a commit.
    /// </summary>
    public const string ProjectReviewRepositoriesDirectory = ".agent/project-repos";

    /// <summary>
    /// The directory (relative to workspace) where quality gate output files are written.
    /// Each gate writes its stdout/stderr here; the agent discovers files by listing the directory.
    /// </summary>
    public const string QualityGatesOutputDirectory = ".agent/quality-gates";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes issue context
    /// (description + comments) for the agent to read on demand.
    /// </summary>
    public const string IssueContextFilePath = ".agent/issue-context.md";

    /// <summary>
    /// The file path (relative to workspace) where refactoring proposals are written.
    /// </summary>
    public const string RefactoringProposalsFilePath = ".agent/refactoring-proposals.json";

    /// <summary>
    /// The file path (relative to workspace) where the analysis review agent writes its feedback.
    /// </summary>
    public const string AnalysisReviewFilePath = ".agent/analysis-review.md";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes the prompt input
    /// for file-reference-based prompt delivery.
    /// </summary>
    public const string PromptInputFilePath = ".agent/prompt-input.md";

    /// <summary>
    /// The file path (relative to workspace) where the agent writes the PR description markdown.
    /// </summary>
    public const string PrDescriptionFilePath = ".agent/pr-description.md";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes the diff stat
    /// (file list with line counts) for review agents to triage changes efficiently.
    /// </summary>
    public const string DiffStatFilePath = ".agent/diff-stat.txt";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes the full git diff
    /// for review agents to read selectively instead of running git diff themselves.
    /// </summary>
    public const string FullDiffFilePath = ".agent/full-diff.txt";

    /// <summary>Diff of the changes made since the code review; written before a scoped review pass.</summary>
    public const string DeltaDiffFilePath = ".agent/delta-diff.txt";

    /// <summary>Diff stat of <see cref="DeltaDiffFilePath"/>.</summary>
    public const string DeltaDiffStatFilePath = ".agent/delta-diff-stat.txt";

    /// <summary>Each reviewer's findings from the earlier review, kept for a scoped review pass.</summary>
    public const string PreviousReviewFindingsDirectory = ".agent/review-previous";

    /// <summary>Temporary git index used to snapshot the working tree; never the repository's own index.</summary>
    public const string ReviewSnapshotIndexPath = ".agent/review-snapshot.index";

    /// <summary>
    /// The file path (relative to workspace) where the refactoring review agent writes its findings.
    /// </summary>
    public const string RefactoringReviewFilePath = ".agent/refactoring-review.md";

    /// <summary>
    /// The file path (relative to workspace) where the brain consolidation review agent writes its findings.
    /// </summary>
    public const string BrainConsolidationReviewFilePath = ".agent/brain-consolidation-review.md";

    /// <summary>
    /// The file path (relative to workspace) where the brain consolidation agent writes its diff summary.
    /// </summary>
    public const string BrainConsolidationDiffFilePath = ".agent/brain-consolidation-diff.md";

    /// <summary>
    /// The file path (relative to workspace) where the hotspot analysis is written
    /// for the refactoring detection agent to consult.
    /// </summary>
    public const string HotspotAnalysisFilePath = ".agent/hotspot-analysis.txt";

    /// <summary>
    /// The file path (relative to workspace) where Phase 0 context extraction writes
    /// project conventions for downstream refactoring sub-agents.
    /// </summary>
    public const string RefactoringConventionsFilePath = ".agent/refactoring-conventions.json";

    /// <summary>
    /// The file path (relative to workspace) where Agent A (structural debt) writes its findings.
    /// </summary>
    public const string RefactoringStructuralFindingsFilePath = ".agent/refactoring-structural-findings.json";

    /// <summary>
    /// The file path (relative to workspace) where Agent B (correctness) writes its findings.
    /// </summary>
    public const string RefactoringCorrectnessFindingsFilePath = ".agent/refactoring-correctness-findings.json";

    /// <summary>
    /// The file path (relative to workspace) where Agent C (design consistency) writes its findings.
    /// </summary>
    public const string RefactoringDesignFindingsFilePath = ".agent/refactoring-design-findings.json";

    /// <summary>
    /// The file (relative to workspace) where refactoring Phase 1 Agent D (test gaps) writes its findings.
    /// </summary>
    public const string RefactoringTestGapFindingsFilePath = ".agent/refactoring-test-gap-findings.json";

    /// <summary>
    /// The file path (relative to workspace) where Phase 2a structural scoring agent writes its compact candidates.
    /// </summary>
    public const string RefactoringPhase2aStructuralFilePath = ".agent/refactoring-phase2a-structural.json";

    /// <summary>
    /// The file path (relative to workspace) where Phase 2a correctness scoring agent writes its compact candidates.
    /// </summary>
    public const string RefactoringPhase2aCorrectnessFilePath = ".agent/refactoring-phase2a-correctness.json";

    /// <summary>
    /// The file path (relative to workspace) where Phase 2a design scoring agent writes its compact candidates.
    /// </summary>
    public const string RefactoringPhase2aDesignFilePath = ".agent/refactoring-phase2a-design.json";

    /// <summary>
    /// The file path (relative to workspace) where Phase 2a test-gaps scoring agent writes its compact candidates.
    /// </summary>
    public const string RefactoringPhase2aTestGapsFilePath = ".agent/refactoring-phase2a-test-gaps.json";

    /// <summary>
    /// The file path (relative to workspace) where the refactoring aggregation step writes its analysis log
    /// (findings received, dropped and why, ranking scores) for the review step to read.
    /// </summary>
    public const string RefactoringAnalysisFilePath = ".agent/refactoring-analysis.md";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes the open issues and past proposal outcomes
    /// that refactoring proposals must not duplicate, so the review step can check overlap too.
    /// </summary>
    public const string RefactoringIssueContextFilePath = ".agent/refactoring-issue-context.md";

    /// <summary>
    /// The directory (relative to workspace) where refactoring Phase 0 saves the raw output of the project's
    /// analyzers, so the parallel detection agents read it instead of each running builds in the shared workspace.
    /// </summary>
    public const string RefactoringToolOutputDirectory = ".agent/refactoring-tool-output";

    /// <summary>
    /// The directory (relative to workspace) where open issue context files are written
    /// for the agent to consult during decomposition and refactoring detection.
    /// </summary>
    public const string OpenIssuesDirectory = ".agent/open-issues";

    /// <summary>
    /// The directory (relative to workspace) where a triage run gets the most recently updated closed issues, one
    /// file each. <see cref="ClosedIssuesIndexFilePath"/> lists them.
    /// </summary>
    public const string ClosedIssuesDirectory = ".agent/closed-issues";

    /// <summary>The file path (relative to workspace) of the index of <see cref="ClosedIssuesDirectory"/>, one line per issue.</summary>
    public const string ClosedIssuesIndexFilePath = ".agent/closed-issues.md";

    /// <summary>
    /// The file path (relative to workspace) where the decomposition plan is written.
    /// </summary>
    public const string DecompositionPlanFilePath = ".agent/decomposition-plan.md";

    /// <summary>
    /// The file path (relative to workspace) where the decomposition review agent writes its findings.
    /// </summary>
    public const string DecompositionReviewFilePath = ".agent/decomposition-review.md";

    /// <summary>The directory (relative to workspace) with the sub-issues of the epic that is reviewed, one file each.</summary>
    public const string EpicPartsDirectory = ".agent/epic-parts";

    /// <summary>The file path (relative to workspace) of the index of <see cref="EpicPartsDirectory"/>, one line per sub-issue.</summary>
    public const string EpicPartsIndexFilePath = ".agent/epic-parts.md";

    /// <summary>The file path (relative to workspace) where the agent writes the result of an epic review (JSON).</summary>
    public const string EpicReviewResultFilePath = ".agent/epic-review.json";

    /// <summary>The file path (relative to workspace) where the second agent writes what is wrong with the epic review.</summary>
    public const string EpicReviewFindingsFilePath = ".agent/epic-review-findings.md";

    /// <summary>
    /// The file path (relative to workspace) of the project's repository list, written for project-scoped runs.
    /// </summary>
    public const string ProjectContextFilePath = ".agent/project-context.md";

    /// <summary>
    /// The file path (relative to workspace) where the triage agent writes its result (JSON).
    /// </summary>
    public const string TriageResultFilePath = ".agent/triage-result.json";

    /// <summary>
    /// The file path (relative to workspace) of the triage's earlier attempts and the project's other
    /// triages, written for the triage agent.
    /// </summary>
    public const string TriageContextFilePath = ".agent/triage-context.md";

    /// <summary>
    /// The file path (relative to workspace) where the triage review agent writes its findings.
    /// </summary>
    public const string TriageReviewFilePath = ".agent/triage-review.md";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes PR conversation
    /// context (discussion comments, prior review findings, human replies) for review agents.
    /// </summary>
    public const string PrConversationContextFilePath = ".agent/pr-conversation-context.md";

    /// <summary>
    /// The file path (relative to workspace) where the pipeline writes, for a rework run whose
    /// rebase onto main dropped the branch's changes to conflicting files, what was dropped and
    /// what main changed in those files.
    /// </summary>
    public const string ReworkContextFilePath = ".agent/rework-context.md";

    /// <summary>
    /// The file path (relative to workspace) where a PR rework run gets the pull request's title,
    /// description and branches.
    /// </summary>
    public const string PullRequestContextFilePath = ".agent/pull-request.md";

    /// <summary>
    /// The file path (relative to workspace) where the agent of a PR rework run writes what it did with
    /// each request. The pipeline posts it on the pull request.
    /// </summary>
    public const string ReworkSummaryFilePath = ".agent/rework-summary.md";

    /// <summary>
    /// The directory (relative to workspace) where sub-issue JSON files are written
    /// by the decomposition agent for subsequent issue creation.
    /// </summary>
    public const string SubIssuesDirectory = ".agent/sub-issues";

    /// <summary>
    /// Returns a per-agent findings file path to prevent sub-agent overwrite conflicts.
    /// Each review agent writes to its own isolated file.
    /// </summary>
    public static string GetReviewFindingsFilePath(string agentName)
    {
        ArgumentNullException.ThrowIfNull(agentName);
        var sanitized = agentName.ToLowerInvariant()
            .Replace(' ', '-').Replace('/', '-').Replace('\\', '-');
        return $".agent/review-findings-{sanitized}.md";
    }

    /// <summary>
    /// The file path (relative to workspace) where the acceptance criteria agent writes
    /// its structured compliance report (JSON).
    /// </summary>
    public const string AcceptanceCriteriaFilePath = ".agent/acceptance-criteria.json";

    /// <summary>
    /// The brain repository directory inside target workspaces.
    /// </summary>
    public const string BrainDirectory = ".brain";

    /// <summary>Kiro CLI steering file for project-level content.</summary>
    public const string KiroSteeringProjectFilePath = ".kiro/steering/pipeline-project.md";

    /// <summary>Kiro CLI steering file for repository-level content.</summary>
    public const string KiroSteeringRepoFilePath = ".kiro/steering/pipeline-repo.md";

    /// <summary>Kiro CLI steering file for brain skills (spec 054, req 5.4).</summary>
    public const string KiroSteeringBrainFilePath = ".kiro/steering/pipeline-brain.md";

    /// <summary>Agent candidates file written during the reflection phase (spec 054).</summary>
    public const string BrainCandidatesFilePath = ".agent/brain-candidates.md";

    /// <summary>Review input file written before the brain review agent runs (spec 054, Task 7A.3).</summary>
    public const string BrainReviewInputFilePath = ".agent/brain-review-input.md";

    /// <summary>Review summary JSON written by the brain review agent (spec 054, Task 7B).</summary>
    public const string BrainReviewSummaryFilePath = ".agent/brain-review-summary.json";
}
