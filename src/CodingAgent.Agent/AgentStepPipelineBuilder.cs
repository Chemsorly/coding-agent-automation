using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;

namespace CodingAgent.Agent;

/// <summary>
/// Constructs ordered step pipelines for each run type (implementation, review, rework, decomposition).
/// Extracted from <see cref="LocalPipelineExecutor"/> to reduce file size and merge conflict surface.
/// </summary>
internal static class AgentStepPipelineBuilder
{
    /// <summary>
    /// Builds the common step prefix shared by all pipelines:
    /// Clone → EnsureGitignore → [CloneProjectRepositories] → WriteMcpConfig → WriteSteering.
    /// </summary>
    private static List<IPipelineStep> BuildCommonPrefix(JobAssignmentMessage job, bool includeProjectClone = false)
    {
        var steps = new List<IPipelineStep>
        {
            new CloneRepositoryStep(),
            new EnsureAgentGitignoreStep(),
        };
        if (includeProjectClone)
            steps.Add(new CloneProjectRepositoriesStep());
        steps.Add(new WriteMcpConfigStep(job));
        steps.Add(new WriteSteeringStep(job));
        return steps;
    }

    /// <summary>
    /// Builds the full step prefix (common prefix + RunEnvironmentSetup + SyncBrainPreRun + DownloadIssueImages).
    /// Used by agent and decomposition pipelines.
    /// </summary>
    private static List<IPipelineStep> BuildFullPrefix(JobAssignmentMessage job, OrchestratorProxy proxy, ProviderConfig repoConfig, bool includeProjectClone = false)
    {
        var steps = BuildCommonPrefix(job, includeProjectClone);
        steps.Add(new RunEnvironmentSetupStep(job));
        steps.Add(new SyncBrainPreRunStep());
        steps.Add(new WriteBrainSkillsStep());
        steps.Add(new DownloadIssueImagesStep(
            ct => proxy.RequestTokenRefreshAsync(ProviderKind.Repository, ct),
            repoConfig));
        return steps;
    }

    /// <summary>
    /// Builds the ordered step pipeline for agent-side execution.
    /// Issue data comes from the job assignment, so no step fetches it. Adds the MCP config step.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildAgentStepPipeline(
        JobAssignmentMessage job, OrchestratorProxy proxy, ProviderConfig repoConfig)
    {
        var steps = BuildFullPrefix(job, proxy, repoConfig);
        steps.AddRange(PipelineStepFactory.CreateCoreImplementationSteps());
        return steps;
    }

    /// <summary>
    /// Builds the ordered step pipeline for PR review runs.
    /// Shorter sequence: Clone → WriteMcpConfig → WriteSteering → CreateBranch → SyncBrain → DownloadIssueImages → ExtractLinkedIssues →
    /// CloneProjectReviewRepositories → ReviewCode → PostFindings.
    /// Skips analysis, code generation, quality gates, and rework detection.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildReviewStepPipeline(
        JobAssignmentMessage job, OrchestratorProxy proxy, ProviderConfig repoConfig)
    {
        var steps = BuildCommonPrefix(job);
        steps.AddRange([
            new CreateBranchStep(),
            new SyncBrainPreRunStep(),
            new WriteBrainSkillsStep(),
            new DownloadIssueImagesStep(
                ct => proxy.RequestTokenRefreshAsync(ProviderKind.Repository, ct),
                repoConfig),
            new ExtractLinkedIssuesStep(new IssueDescriptionParser()),
            new CloneProjectReviewRepositoriesStep(),
            new ReviewCodeStep(),
            new PostReviewFindingsStep()
        ]);
        return steps;
    }

    /// <summary>
    /// Builds the step pipeline for a PR rework run: the full prefix, then PrepareRework → CreateBranch →
    /// VerifyBaseline → AwaitBaseline → GenerateRework → RunQualityGates. There is no analysis, code review or
    /// pull request creation.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildReworkStepPipeline(
        JobAssignmentMessage job, OrchestratorProxy proxy, ProviderConfig repoConfig)
    {
        var steps = BuildFullPrefix(job, proxy, repoConfig);
        steps.AddRange([
            new PrepareReworkStep(),
            new CreateBranchStep(),
            new VerifyBaselineStep(),
            new AwaitBaselineStep(),
            new GenerateReworkStep(),
            new RunQualityGatesStep()
        ]);
        return steps;
    }

    /// <summary>
    /// Builds the step pipeline for DecompositionAnalysis (Phase 1).
    /// Sequence: Clone → CloneProjectRepos → WriteMcpConfig → WriteSteering → RunEnvironmentSetup → SyncBrain → DownloadIssueImages → WriteProjectContext → WriteOpenIssueContext → DecompositionAnalysis → PostDecompositionPlan.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildDecompositionAnalysisStepPipeline(
        JobAssignmentMessage job,
        OrchestratorProxy proxy,
        ProviderConfig repoConfig)
    {
        var steps = BuildFullPrefix(job, proxy, repoConfig, includeProjectClone: true);
        steps.AddRange([
            new WriteProjectContextStep(),
            new WriteOpenIssueContextStep(),
            new DecompositionAnalysisStep(),
            new PostDecompositionPlanStep()
        ]);
        return steps;
    }

    /// <summary>
    /// Builds the step pipeline for a triage run.
    /// Sequence: Clone → CloneProjectRepos → WriteMcpConfig → WriteSteering → RunEnvironmentSetup → SyncBrain → DownloadIssueImages → WriteProjectContext → WriteTriageContext → TriageInvestigation → ReportTriageResult.
    /// A triage of a tracker issue posts its result on the issue; an operator triage (the "triage" sentinel
    /// tracker) reports it only to the API.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildTriageStepPipeline(
        JobAssignmentMessage job,
        OrchestratorProxy proxy,
        ProviderConfig repoConfig)
    {
        var reportToTracker = !TriageConstants.IsOperatorTriage(job.IssueProviderConfigId);
        var mcpSecrets = TriageSecretMasking.McpSecrets(job.McpServers);
        var steps = BuildFullPrefix(job, proxy, repoConfig, includeProjectClone: true);
        steps.AddRange([
            new WriteProjectContextStep(),
            new WriteTriageContextStep(job.TriageContextMarkdown, job.IssueProviderConfigId),
            new TriageInvestigationStep(reportToTracker, job.McpServers.Where(s => !s.Disabled).Select(s => s.Name).ToList(), mcpSecrets),
            new ReportTriageResultStep(reportToTracker, mcpSecrets)
        ]);
        return steps;
    }

    /// <summary>
    /// Builds the step pipeline for Decomposition (Phase 2).
    /// Sequence: Clone → CloneProjectRepos → WriteMcpConfig → WriteSteering → RunEnvironmentSetup → SyncBrain → DownloadIssueImages → WriteProjectContext → WriteOpenIssueContext → Decomposition → CreateSubIssues → PostDecompositionSummary.
    /// WriteProjectContextStep is included so the agent has cross-repo routing context
    /// when generating sub-issue JSON files with targetRepository values.
    /// WriteOpenIssueContextStep provides deduplication context for the agent.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildDecompositionStepPipeline(
        JobAssignmentMessage job,
        OrchestratorProxy proxy,
        ProviderConfig repoConfig)
    {
        var steps = BuildFullPrefix(job, proxy, repoConfig, includeProjectClone: true);
        steps.AddRange([
            new WriteProjectContextStep(),
            new WriteOpenIssueContextStep(),
            new DecompositionStep(),
            new CreateSubIssuesStep(),
            new PostDecompositionSummaryStep()
        ]);
        return steps;
    }

    /// <summary>
    /// Builds the step pipeline for EpicReview (Phase 3).
    /// Sequence: Clone → CloneProjectRepos → WriteMcpConfig → WriteSteering → RunEnvironmentSetup → SyncBrain → DownloadIssueImages → WriteProjectContext → WriteOpenIssueContext → WriteEpicParts → EpicReview → PostEpicReview.
    /// </summary>
    internal static IReadOnlyList<IPipelineStep> BuildEpicReviewStepPipeline(
        JobAssignmentMessage job,
        OrchestratorProxy proxy,
        ProviderConfig repoConfig)
    {
        var steps = BuildFullPrefix(job, proxy, repoConfig, includeProjectClone: true);
        steps.AddRange([
            new WriteProjectContextStep(),
            new WriteOpenIssueContextStep(),
            new WriteEpicPartsStep(job.EpicScope),
            new EpicReviewStep(),
            new PostEpicReviewStep(TriageSecretMasking.McpSecrets(job.McpServers))
        ]);
        return steps;
    }
}
