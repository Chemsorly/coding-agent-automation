using CodingAgent.Pipeline.CodeReview;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

public partial class AgentPhaseExecutor
{
    /// <inheritdoc />
    public async Task<string> ExecuteFollowUpAsync(
        AgentPhaseContext context,
        ReviewerConfiguration reviewerConfig,
        string followUpPrompt,
        CancellationToken ct)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(reviewerConfig);

            if (string.IsNullOrEmpty(followUpPrompt))
                return string.Empty;

            var run = context.Run;
            var config = context.Config;

            _logger.Information(
                "Pipeline {RunId} executing follow-up prompt for reviewer '{ReviewerName}' ({PromptLength} chars)",
                run.RunId, reviewerConfig.DisplayName, followUpPrompt.Length);

            // Dispatch as a fresh prompt (no resume) to the agent provider
            var agentResult = await ExecuteAgentRawAsync(
                new AgentExecutionRequest
                {
                    AgentProvider = context.AgentProvider,
                    Prompt = followUpPrompt,
                    Run = run,
                    Config = config,
                    Description = $"Follow-up for reviewer '{reviewerConfig.DisplayName}'",
                    OnChange = context.Callbacks.NotifyChange,
                    Logger = _logger,
                    OnOutputLine = line => context.Callbacks.EmitOutputLine(line),
                    EnvironmentVariables = context.InjectedSecrets,
                    Phase = $"follow_up_{reviewerConfig.DisplayName}"
                },
                ct);

            // Collect the agent's response text from output lines
            var responseText = agentResult.OutputLines.Count > 0
                ? string.Join(Environment.NewLine, agentResult.OutputLines)
                : string.Empty;

            _logger.Information(
                "Pipeline {RunId} follow-up for reviewer '{ReviewerName}' completed ({ResponseLength} chars response)",
                run.RunId, reviewerConfig.DisplayName, responseText.Length);

            return responseText;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Propagate cancellation — the caller (PostReviewFindingsStep) handles this
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Pipeline {RunId} follow-up for reviewer '{ReviewerName}' failed, returning empty string",
                context?.Run?.RunId, reviewerConfig?.DisplayName);
            return string.Empty;
        }
    }

    /// <summary>
    /// Executes the code review loop with multi-agent support and fix prompts.
    /// </summary>
    public async Task ExecuteCodeReviewAsync(
        AgentPhaseContext context,
        CancellationToken ct,
        IReadOnlyList<ReviewerConfiguration>? resolvedReviewerConfigs = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var run = context.Run;
        var config = context.Config;
        // CodeReview.MaxIterations = 0 turns off the review step of implementation runs only. A PR review run is
        // turned on and off by its template's Review switch, and always reviews once.
        if (run.RunType != PipelineRunType.Review && config.CodeReview.MaxIterations <= 0)
            return;

        // Determine which agents to run — skip review with observable signal if none resolved (Option B)
        IReadOnlyList<ReviewAgentConfig> agents;
        if (resolvedReviewerConfigs is { Count: > 0 })
        {
            agents = ReviewerResolver.FlattenAgents(resolvedReviewerConfigs);
        }
        else
        {
            // Design: warn-and-skip (Option B) — see docs/internals/behavioral-contracts.yaml for the updated contract assertion
            _logger.Warning(
                "Pipeline {RunId} no reviewer configurations matched — review phase skipped (no configs or all disabled). " +
                "To restore review, add or re-enable a reviewer configuration in Settings → Reviewers.",
                run.RunId);
            run.CodeReviewSkipReason =
                "No enabled reviewer configuration matches this repository's labels. Review skipped.";
            return;
        }

        if (agents.Count == 0)
        {
            _logger.Warning(
                "Pipeline {RunId} reviewer configurations matched but resolved to zero agents — review phase skipped. " +
                "Ensure each enabled ReviewerConfiguration has at least one agent defined.",
                run.RunId);
            run.CodeReviewSkipReason =
                "The reviewer configurations that match this repository's labels define no review agents. Review skipped.";
            return;
        }

        // For review runs (PR review pipeline), force single iteration and skip fix prompts.
        // The review pipeline is read-only — it reports findings but never modifies code.
        var maxIterations = run.RunType == PipelineRunType.Review ? 1 : config.CodeReview.MaxIterations;
        var skipFixPrompt = run.RunType == PipelineRunType.Review;

        run.CodeReviewIterationsTotal = maxIterations;

        // Write issue context file for review agents (may not exist if analysis phase was skipped)
        try
        {
            var issueContextPath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.IssueContextFilePath);
            if (!File.Exists(issueContextPath))
            {
                var issueContextContent = PromptBuilder.BuildIssueContextFileContent(
                    context.Issue, context.ParsedIssue, Array.Empty<IssueComment>(), context.DownloadedImages);
                await File.WriteAllTextAsync(issueContextPath, issueContextContent, ct);
                _logger.Debug("Pipeline {RunId} wrote issue context to {FilePath} for review agents",
                    run.RunId, AgentWorkspacePaths.IssueContextFilePath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to write issue context file, review agents may lack issue context", run.RunId);
        }

        // Determine if parallel execution is possible:
        // - Multiple agents (no point parallelizing 1 agent)
        // - Provider supports concurrent execution (SupportsParallelExecution)
        var useParallel = agents.Count > 1
                          && context.AgentProvider.SupportsParallelExecution;

        if (useParallel)
        {
            _logger.Information(
                "Pipeline {RunId} parallel review enabled for {AgentCount} agents (provider={ProviderType})",
                run.RunId, agents.Count, context.AgentProvider.ProviderType);
        }

        var orchestrator = new CodeReviewOrchestrator(_logger);
        await orchestrator.RunReviewLoopAsync(context, agents, maxIterations, skipFixPrompt, useParallel, ct);
        BrainEvidenceRecorder.RecordReview(context.Run);

        run.CodeReviewIterationInProgress = 0;
        await RecordReviewedTreeAsync(run, ct);

        // A review run with no reviewer left has nothing to summarize; ReviewCodeStep fails it.
        if (run.RunType == PipelineRunType.Review && run.CodeReviewAllAgentsFailed)
            return;

        // Generate review summary (non-fatal — failures are logged and skipped)
        await GenerateReviewSummarySafeAsync(context, ct);
    }

    private async Task RecordReviewedTreeAsync(PipelineRun run, CancellationToken ct)
    {
        if (run.RunType == PipelineRunType.Review || run.CodeReviewAllAgentsFailed || run.WorkspacePath is null)
            return;
        run.ReviewedTreeSha = await ReviewSnapshot.CaptureAsync(run.WorkspacePath, _logger, ct);
    }

    /// <inheritdoc />
    public async Task<bool> ReviewChangesSinceReviewAsync(
        AgentPhaseContext context,
        IReadOnlyList<ReviewerConfiguration>? reviewers,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            var run = context.Run;
            var workspace = run.WorkspacePath;
            var reviewedTree = run.ReviewedTreeSha;
            var agents = ReviewerResolver.FlattenAgents(reviewers);

            if (!CanReviewChanges(run, agents) || workspace is null || reviewedTree is null)
                return false;

            var current = await ReviewSnapshot.CaptureAsync(workspace, _logger, ct);
            if (current is null)
            {
                _logger.Warning("Pipeline {RunId} review of fixes skipped: the code could not be snapshotted", run.RunId);
                return false;
            }

            if (!await ReviewSnapshot.WriteDeltaDiffAsync(workspace, reviewedTree, current, ct))
            {
                context.Callbacks.EmitOutputLine("⏭️ Review of fixes skipped — nothing changed since the code review");
                _logger.Information("Pipeline {RunId} review of fixes: {Outcome}", run.RunId, "skipped");
                run.ReviewedFixAttempts = run.RetryCount;
                return false;
            }

            ReviewSnapshot.KeepPreviousFindings(workspace);
            run.CodeReviewIterationsTotal = run.CodeReviewIterationsCompleted + 1;
            context.Callbacks.TransitionTo(PipelineStep.ReviewingCode);
            context.Callbacks.EmitOutputLine("🔍 Reviewing the changes made since the code review");

            var useParallel = agents.Count > 1
                              && context.AgentProvider.SupportsParallelExecution;
            // Without the old file, only a check that wrote a new report replaces the run's report.
            var reportBefore = run.AcceptanceCriteriaReport;
            File.Delete(Path.Combine(workspace, AgentWorkspacePaths.AcceptanceCriteriaFilePath));
            await new CodeReviewOrchestrator(_logger).RunReviewLoopAsync(
                context with { ReviewScope = new ReviewScope(reviewedTree) },
                agents, maxIterations: 1, skipFixPrompt: false, useParallel, ct);
            run.CodeReviewIterationInProgress = 0;
            if (!ReferenceEquals(run.AcceptanceCriteriaReport, reportBefore))
                run.ReviewedFixAttempts = run.RetryCount;

            var after = await ReviewSnapshot.CaptureAsync(workspace, _logger, ct);
            var changed = after is null || after != current;
            _logger.Information("Pipeline {RunId} review of fixes: {Outcome}", run.RunId, changed ? "fixed" : "clean");
            return changed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning("Pipeline {RunId} review of fixes failed: {Message}", context?.Run?.RunId, ex.Message);
            return false;
        }
    }

    private static bool CanReviewChanges(PipelineRun run, IReadOnlyList<ReviewAgentConfig> agents) =>
        run.ReviewedTreeSha is not null
        && run.WorkspacePath is not null
        && run.RunType != PipelineRunType.Review
        && agents.Count > 0;

    /// <summary>
    /// Determines the fix-prompt action based on skip flag, prompt configuration, and finding counts.
    /// Pure logic — no I/O, no async.
    /// </summary>
    internal static FixPromptDecision DetermineFixPromptAction(
        bool skipFixPrompt,
        string? fixPrompt,
        int iterationCriticalCount,
        string iterationFindingsText)
    {
        if (skipFixPrompt || string.IsNullOrEmpty(fixPrompt))
            return FixPromptDecision.Skip;

        if (iterationCriticalCount > 0)
            return FixPromptDecision.SendFixAndContinue;

        if (SeverityParser.Parse(iterationFindingsText.Split('\n')).Warning > 0)
            return FixPromptDecision.SendFixAndBreak;

        return FixPromptDecision.NoFindingsBreak;
    }

    /// <summary>Outcome of the fix-prompt decision tree in the code review loop.</summary>
    internal enum FixPromptDecision
    {
        /// <summary>CRITICAL findings exist — send fix prompt and continue to next iteration.</summary>
        SendFixAndContinue,

        /// <summary>Warnings/suggestions only — send fix prompt then exit the review loop.</summary>
        SendFixAndBreak,

        /// <summary>No critical or warning findings — exit the review loop immediately.</summary>
        NoFindingsBreak,

        /// <summary>Fix prompt is skipped (review run) or not configured — continue to next iteration.</summary>
        Skip
    }

    /// <summary>
    /// Generates an AI summary of code review findings (change summary + verdict).
    /// Non-fatal — logs a warning and returns on any failure. Runs regardless of finding counts.
    /// </summary>
    private async Task GenerateReviewSummarySafeAsync(AgentPhaseContext context, CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;

        try
        {
            _logger.Information("Pipeline {RunId} generating code review summary", run.RunId);
            context.Callbacks.EmitOutputLine("📝 Generating review summary...");

            // Read diff stat if available
            var diffStat = string.Empty;
            if (run.WorkspacePath is not null)
            {
                var diffStatPath = Path.Combine(run.WorkspacePath, AgentWorkspacePaths.DiffStatFilePath);
                if (File.Exists(diffStatPath))
                {
                    diffStat = await File.ReadAllTextAsync(diffStatPath, ct);
                }
            }

            // Concatenate per-agent findings
            var findings = string.Join(
                Environment.NewLine,
                run.CodeReviewAgentFindings
                    .Where(kv => !string.IsNullOrEmpty(kv.Value))
                    .Select(kv => $"--- Agent: {kv.Key} ---{Environment.NewLine}{kv.Value}"));

            var prompt = PromptBuilder.BuildReviewSummaryPrompt(diffStat, run.GetPromptIssueTitle(), findings);

            var agentResult = await ExecuteAgentRawAsync(
                new AgentExecutionRequest
                {
                    AgentProvider = context.AgentProvider,
                    Prompt = prompt,
                    Run = run,
                    Config = config,
                    Description = "Review summary generation",
                    OnChange = context.Callbacks.NotifyChange,
                    Logger = _logger,
                    OnOutputLine = line => context.Callbacks.EmitOutputLine($"[ReviewSummary] {line}"),
                    EnvironmentVariables = context.InjectedSecrets,
                    Phase = "review_summary",
                    UseLightTier = true
                },
                ct);

            // Parse the output for ## Change Summary and ## Review Verdict sections
            var output = agentResult.OutputLines.Count > 0
                ? string.Join(Environment.NewLine, agentResult.OutputLines)
                : string.Empty;

            var (changeSummary, verdictSummary) = ReviewSummaryParser.Parse(output);

            if (changeSummary is null && verdictSummary is null)
            {
                _logger.Warning(
                    "Pipeline {RunId} review summary agent produced malformed output (missing headings), skipping summary",
                    run.RunId);
                return;
            }

            run.CodeReviewChangeSummary = changeSummary;
            run.CodeReviewVerdictSummary = verdictSummary;

            _logger.Information(
                "Pipeline {RunId} review summary generated (change={ChangeLen} chars, verdict={VerdictLen} chars)",
                run.RunId, changeSummary?.Length ?? 0, verdictSummary?.Length ?? 0);
            context.Callbacks.EmitOutputLine("✅ Review summary generated");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Propagate cancellation
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} review summary generation failed (non-fatal), skipping", run.RunId);
        }
    }

    /// <summary>
    /// Pre-computes git diff artifacts (stat + full diff) and writes them to the workspace
    /// so review agents can read them selectively instead of running git diff themselves.
    /// This reduces context window usage and eliminates initial tool-call rounds.
    /// Review runs diff against the PR's target branch, all other runs against <see cref="PipelineRun.BaseBranch"/>.
    /// </summary>
    internal static async Task PreComputeDiffArtifactsAsync(PipelineRun run, Serilog.ILogger logger, CancellationToken ct)
    {
        if (run.WorkspacePath is null) return;

        // Guard: skip if workspace is not a git repository to avoid spawning processes in non-git contexts
        if (!Directory.Exists(Path.Combine(run.WorkspacePath, ".git")))
        {
            logger.Debug("Pipeline {RunId} workspace is not a git repository, skipping diff pre-computation", run.RunId);
            return;
        }

        var agentDir = Path.Combine(run.WorkspacePath, AgentWorkspacePaths.MetadataDirectory);
        Directory.CreateDirectory(agentDir);

        // Review runs diff against the PR's target branch, all other runs against the repository's base branch
        var targetBranch = run.RunType == PipelineRunType.Review && !string.IsNullOrEmpty(run.ReviewPrTargetBranch)
            ? run.ReviewPrTargetBranch
            : run.BaseBranch;

        // Validate branch name to prevent git argument injection
        var diffBase = $"origin/{targetBranch}";
        if (string.IsNullOrEmpty(targetBranch) || targetBranch.StartsWith('-') ||
            !System.Text.RegularExpressions.Regex.IsMatch(targetBranch, @"^[a-zA-Z0-9._/\-]+$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            logger.Warning("Pipeline {RunId} has unsafe diff base branch '{Branch}', falling back to origin/main",
                run.RunId, targetBranch);
            diffBase = "origin/main";
        }

        try
        {
            // Mark untracked files as intent-to-add so they appear in git diff.
            // Respects .gitignore by default. No-op if no untracked files exist.
            await RunGitCommandAsync(run.WorkspacePath, "add -N .", ct);

            // Compute merge-base to align local diff with GitLab's MR diff view.
            // GitLab uses a merge-base (three-dot) diff for MR changes, while a plain
            // `git diff origin/target` is a two-dot diff that may include commits merged
            // into the target branch after this branch was created. Using merge-base
            // ensures we only see changes introduced by this branch.
            string effectiveDiffBase;
            try
            {
                var mergeBase = await RunGitCommandAsync(run.WorkspacePath, $"merge-base {diffBase} HEAD", ct);
                effectiveDiffBase = mergeBase.Trim();
                if (string.IsNullOrEmpty(effectiveDiffBase))
                    effectiveDiffBase = diffBase;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not TimeoutException)
            {
                // If merge-base fails (e.g., unrelated histories), fall back to direct diff
                // NOTE (WARNING — Correctness): ex is now attached to the log event AND ex.Message is passed as {Error},
                // so the exception message appears twice in structured log output. Out of scope per issue #3398
                // ("Do not remove ex.Message placeholders"), but worth removing {Error}/{ex.Message} in a future cleanup.
                logger.Debug(ex, "Pipeline {RunId} merge-base computation failed, falling back to direct diff against {DiffBase}: {Error}", run.RunId, diffBase, ex.Message);
                effectiveDiffBase = diffBase;
            }

            // Generate diff stat (compact file list with line counts)
            var diffStatResult = await RunGitCommandAsync(run.WorkspacePath, $"diff --stat {effectiveDiffBase}", ct);
            var diffStatPath = Path.Combine(run.WorkspacePath, AgentWorkspacePaths.DiffStatFilePath);
            await File.WriteAllTextAsync(diffStatPath, diffStatResult, ct);
            logger.Debug("Pipeline {RunId} wrote diff stat to {FilePath} ({Length} chars, base: {DiffBase})",
                run.RunId, AgentWorkspacePaths.DiffStatFilePath, diffStatResult.Length, effectiveDiffBase);

            // Generate full diff
            var fullDiffResult = await RunGitCommandAsync(run.WorkspacePath, $"diff {effectiveDiffBase}", ct);
            var fullDiffPath = Path.Combine(run.WorkspacePath, AgentWorkspacePaths.FullDiffFilePath);
            await File.WriteAllTextAsync(fullDiffPath, fullDiffResult, ct);
            logger.Debug("Pipeline {RunId} wrote full diff to {FilePath} ({Length} chars, base: {DiffBase})",
                run.RunId, AgentWorkspacePaths.FullDiffFilePath, fullDiffResult.Length, effectiveDiffBase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex, "Pipeline {RunId} failed to pre-compute diff artifacts, review agents will fall back to running git diff", run.RunId);
        }
        finally
        {
            // Reset intent-to-add entries to restore clean index state.
            // RunGitCommandAsync doesn't throw on non-zero exit codes — this catch
            // handles TimeoutException (30s timeout) only.
            try
            {
                await RunGitCommandAsync(run.WorkspacePath, "reset", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warning(ex, "Pipeline {RunId} git reset after diff pre-computation failed (non-fatal, index may have stale ITA entries)", run.RunId);
            }
        }
    }

    private static Task<string> RunGitCommandAsync(string workingDirectory, string arguments, CancellationToken ct)
        => GitProcessRunner.RunAsync(workingDirectory, arguments, ct, throwOnNonZeroExit: false);
}
