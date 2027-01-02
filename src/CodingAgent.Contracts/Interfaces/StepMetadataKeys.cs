namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Wire names of the key-value metadata sent with pipeline step transitions.
/// The text of each key is a wire contract shared by the agent writer (<c>PipelineSignalRReporter</c>)
/// and the API readers (<c>StepMetadataApplier</c>, <c>AgentJobLifecycleService</c>); do not change a value.
/// </summary>
public static class StepMetadataKeys
{
    public const string BranchName = "BranchName";
    public const string BaselineHealthPassed = "BaselineHealthPassed";
    public const string AnalysisSkipped = "AnalysisSkipped";
    public const string BrainSkillsResult = "BrainSkillsResult";
    public const string BrainSkillsBytes = "BrainSkillsBytes";
    public const string BrainSkillsCommit = "BrainSkillsCommit";
    public const string FilesChangedCount = "FilesChangedCount";
    public const string LinesAdded = "LinesAdded";
    public const string LinesRemoved = "LinesRemoved";
    public const string CodeReviewIterationsTotal = "CodeReviewIterationsTotal";
    public const string CodeReviewIterationsCompleted = "CodeReviewIterationsCompleted";
    public const string CodeReviewIterationInProgress = "CodeReviewIterationInProgress";
    public const string CodeReviewCriticalCount = "CodeReviewCriticalCount";
    public const string CodeReviewWarningCount = "CodeReviewWarningCount";
    public const string CodeReviewSuggestionCount = "CodeReviewSuggestionCount";
    public const string CodeReviewAgentsRun = "CodeReviewAgentsRun";
    public const string OpenIssuesDownloaded = "OpenIssuesDownloaded";
    public const string DecompositionSubIssuesCreated = "DecompositionSubIssuesCreated";
    public const string DecompositionSubIssuesAttempted = "DecompositionSubIssuesAttempted";
    public const string RetryCount = "RetryCount";
    public const string InfrastructureRetryCount = "InfrastructureRetryCount";
    public const string TotalTokens = "TotalTokens";
    public const string TotalCost = "TotalCost";
    public const string PullRequestUrl = "PullRequestUrl";
    public const string PullRequestNumber = "PullRequestNumber";
    public const string IsDraftPr = "IsDraftPr";
}
