using System.Diagnostics;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Agent.Executors;

/// <summary>
/// Executes brain consolidation: clones the brain repo, runs the 4-phase consolidation
/// agent prompt, commits all changes, and pushes to the base branch.
/// </summary>
public sealed class BrainConsolidationExecutor : ConsolidationExecutorBase
{
    private readonly IBrainUpdateService _brainUpdateService;
    private readonly string? _claudeRulesDirectory;
    private readonly string? _openCodeDirectory;

    protected override string ExecutorName => "Brain consolidation";

    public BrainConsolidationExecutor(
        Serilog.ILogger logger,
        IBrainUpdateService brainUpdateService,
        ConsolidationProgress? progress = null,
        string? claudeRulesDirectory = null,
        string? openCodeDirectory = null) : base(logger, progress)
    {
        ArgumentNullException.ThrowIfNull(brainUpdateService);
        _brainUpdateService = brainUpdateService;
        _claudeRulesDirectory = claudeRulesDirectory;
        _openCodeDirectory = openCodeDirectory;
    }

    /// <summary>
    /// Executes the brain consolidation workflow:
    /// 1. Clone brain repo into the run's workspace (refused when the brain is read-only for the template)
    /// 2. Build 4-phase consolidation prompt
    /// 3. Execute agent with prompt in the cloned workspace
    /// 4. Produce diff summary and run adversarial review (if enabled), then validate the working tree against the
    ///    commit the agent started from (its own commits, branch moves and staged files count for nothing)
    /// 5. Commit the validated changes on that commit via brainProvider.CommitAllAsync()
    /// 6. Push to the base branch via IBrainUpdateService.PushConsolidationAsync(), which merges the
    ///    lines other runs pushed to the brain in the meantime instead of failing
    /// 7. Parse agent output for metrics, format summary
    /// 8. Return ConsolidationJobResult with success and summary
    /// </summary>
    public async Task<ConsolidationJobResult> ExecuteAsync(
        ConsolidationJobMessage job,
        IRepositoryProvider brainProvider,
        IAgentProvider agentProvider,
        CancellationToken ct,
        Action<string>? onOutputLine = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(brainProvider);
        ArgumentNullException.ThrowIfNull(agentProvider);

        var invalid = ValidateJobId(job);
        if (invalid is not null) return invalid;

        // The trigger refuses a read-only brain; this covers a setting changed after the trigger. The
        // configuration is resolved at claim time: global, the project's override, then the template's flag.
        if (job.PipelineConfiguration.BrainReadOnly)
        {
            Logger.Warning("Brain consolidation run {RunId} not started: the brain is read-only for its template", job.JobId);
            return new ConsolidationJobResult
            {
                JobId = job.JobId,
                Success = false,
                ErrorMessage = "The brain is read-only for this template, so brain consolidation does not run from it."
            };
        }

        var workspacePath = ResolveWorkspacePath(job);

        return await WrapWithCancellationHandlingAsync(job.JobId, async () =>
        {
            // 1. Clone brain repo and archive v1 content
            await CloneAndArchiveBrainAsync(job, brainProvider, workspacePath, ct);

            // The steering of the brain's project, written after the clone because that needs an empty folder.
            WriteSteeringAndReport(
                () => PipelineSteeringWriter.Write(agentProvider.ProviderType, workspacePath,
                    job.ProjectSteeringContent, job.RepoSteeringContent, _claudeRulesDirectory, _openCodeDirectory),
                agentProvider.ProviderType, _claudeRulesDirectory, _openCodeDirectory, job.JobId, onOutputLine);

            // 2. Write review input (spec 054, Task 7A.3)
            var reviewInputWriter = new BrainReviewInputWriter(_brainUpdateService, Logger);
            var reviewedInboxFiles = await reviewInputWriter.WriteAsync(workspacePath, job.BrainGroup, ct);

            // The commit the agent starts from. Validation and the review commit start from it, not from HEAD, the
            // branch or the index, which every agent call below can change: a commit the agent makes itself never
            // reaches the brain past the validator.
            var baseCommitSha = _brainUpdateService.GetHeadCommitSha(workspacePath);

            // 3. Execute agent
            TransitionTo(PipelineStep.ConsolidatingKnowledge);
            Logger.Information("Executing brain consolidation agent for run {RunId}", job.JobId);
            var (agentResult, agentFailure) = await RunConsolidationAgentAsync(job, agentProvider, workspacePath, onOutputLine, ct);
            if (agentFailure is not null) return agentFailure;

            // 4. Diff summary and adversarial review
            TransitionTo(PipelineStep.ReviewingBrainChanges);
            var (skipReview, diffResult) = await TryGenerateDiffSummaryAsync(job, agentProvider, workspacePath, onOutputLine, ct);
            var diffSummaryTokenUsage = diffResult?.Usage;
            var reviewResult = await RunAdversarialReviewPhaseAsync(job, agentProvider, workspacePath, skipReview, onOutputLine, ct);

            // 5. Capture token usage (preserved regardless of subsequent step outcomes)
            RecordUsage(diffResult, "brain_diff_summary");
            RecordReviewUsage(reviewResult);
            var usage = (Diff: diffSummaryTokenUsage, Review: reviewResult?.ReviewTokenUsage, Refinement: reviewResult?.RefinementTokenUsage);

            // 6. Validate and record review outcome (spec 054, Task 7B)
            var review = await ValidateBrainReviewAsync(job, workspacePath, baseCommitSha, ct);

            // A format problem in one skill file or in review/pending.md, or too many removed skill lines, can be fixed by
            // the agent: give it one repair round before refusing.
            review = await RepairRefusedReviewAsync(job, agentProvider, baseCommitSha, review, onOutputLine, ct);

            // A refused review changes nothing: no commit, no push, and the inbox stays for a later run.
            if (review.refusalReason is not null)
                return CreateRefusalResult(job, review, usage);

            // Delete the inbox files the review was given (spec 054, req 7.8) so every review reads new
            // evidence. Only the returned list is touched: files another run pushed after the clone are
            // not in it and stay for a later review.
            DeleteReviewedInboxFiles(workspacePath, job, reviewedInboxFiles, review.validated);

            // 7. Commit and push
            var (pushAttempts, pushedSha, pushFailure) = await CommitAndPushBrainAsync(
                job, brainProvider, workspacePath, baseCommitSha, usage, ct);
            if (pushFailure is not null) return pushFailure;

            // 8. Parse metrics from agent output and format the summary
            return CreateSuccessResult(job, brainProvider, review.outcome, agentResult, (pushAttempts, pushedSha), usage);
        }, ct);
    }

    /// <summary>
    /// Gives a repairable refused review one repair round and returns the resulting review outcome.
    /// A non-repairable refusal is returned unchanged.
    /// </summary>
    private async Task<(string? refusalReason, string? refusalDetail, BrainConsolidationOutcome? outcome, bool validated)> RepairRefusedReviewAsync(
        ConsolidationJobMessage job,
        IAgentProvider agentProvider,
        string baseCommitSha,
        (string? refusalReason, string? refusalDetail, BrainConsolidationOutcome? outcome, bool validated) review,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        if (review.refusalReason is { } refusedReason
            && CodingAgent.Pipeline.Brain.BrainReviewRefusalReasons.Repairable.Contains(refusedReason))
        {
            return await RepairBrainReviewAsync(
                job, agentProvider, baseCommitSha, (refusedReason, review.refusalDetail, review.outcome), onOutputLine, ct);
        }

        return review;
    }

    /// <summary>Builds the failure result for a refused review, carrying the token usages.</summary>
    private static ConsolidationJobResult CreateRefusalResult(
        ConsolidationJobMessage job,
        (string? refusalReason, string? refusalDetail, BrainConsolidationOutcome? outcome, bool validated) review,
        (TokenUsage? Diff, TokenUsage? Review, TokenUsage? Refinement) usage)
    {
        var showDetail = review.refusalReason is { } reason
            && review.refusalDetail is not null
            && CodingAgent.Pipeline.Brain.BrainReviewRefusalReasons.DetailShownInMessage.Contains(reason);

        return new ConsolidationJobResult
        {
            JobId = job.JobId,
            Success = false,
            ErrorMessage = showDetail ? $"Brain review refused: {review.refusalReason} ({review.refusalDetail})" : $"Brain review refused: {review.refusalReason}",
            BrainReviewRefusalReason = review.refusalReason,
            DiffSummaryTokenUsage = usage.Diff,
            ReviewTokenUsage = usage.Review,
            RefinementTokenUsage = usage.Refinement
        };
    }

    /// <summary>
    /// Deletes the inbox files the review was given (spec 054, req 7.8) so every review reads new
    /// evidence. Only the returned list is touched: files another run pushed after the clone are not
    /// in it and stay for a later review.
    /// </summary>
    private void DeleteReviewedInboxFiles(
        string workspacePath,
        ConsolidationJobMessage job,
        IReadOnlyList<string> reviewedInboxFiles,
        bool reviewValidated)
    {
        if (reviewValidated)
        {
            foreach (var inboxPath in reviewedInboxFiles)
            {
                try
                {
                    File.Delete(Path.Combine(workspacePath, inboxPath.Replace('/', Path.DirectorySeparatorChar)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An undeletable inbox file must not abort an otherwise valid, accepted review.
                    Logger.Warning(ex, "Failed to delete reviewed inbox file {InboxFile} for run {RunId}, continuing",
                        inboxPath, job.JobId);
                }
            }
            Logger.Information("Brain review deleted {InboxFiles} reviewed inbox files for run {RunId}",
                reviewedInboxFiles.Count, job.JobId);
        }
        else
        {
            Logger.Warning("Brain review kept the inbox for run {RunId}: validation did not complete", job.JobId);
        }
    }

    /// <summary>
    /// Parses metrics from the agent output, formats the summary and builds the success result.
    /// </summary>
    private ConsolidationJobResult CreateSuccessResult(
        ConsolidationJobMessage job,
        IRepositoryProvider brainProvider,
        BrainConsolidationOutcome? reviewOutcome,
        AgentResult agentResult,
        (int Attempts, string? Sha) push,
        (TokenUsage? Diff, TokenUsage? Review, TokenUsage? Refinement) usage)
    {
        // Parse metrics from agent output
        var responseText = string.Join("\n", agentResult.OutputLines);
        var (filesModified, entriesMerged, contradictionsResolved, entriesPruned) = ParseMetrics(responseText);

        // Format summary and return
        var summary = reviewOutcome is not null
            ? ConsolidationPromptBuilder.FormatBrainReviewSummary(reviewOutcome)
            : ConsolidationPromptBuilder.FormatBrainConsolidationSummary(
                filesModified, entriesMerged, contradictionsResolved, entriesPruned);

        Logger.Information("{ExecutorName} run {RunId} completed: {Summary}", ExecutorName, job.JobId, summary);

        return new ConsolidationJobResult
        {
            JobId = job.JobId,
            Success = true,
            Summary = summary,
            DiffSummaryTokenUsage = usage.Diff,
            ReviewTokenUsage = usage.Review,
            RefinementTokenUsage = usage.Refinement,
            BrainOutcome = (reviewOutcome ?? new BrainConsolidationOutcome
            {
                FilesModified = filesModified,
                EntriesMerged = entriesMerged,
                ContradictionsResolved = contradictionsResolved,
                EntriesPruned = entriesPruned
            }) with
            {
                PushedCommitSha = push.Sha,
                PushedCommitUrl = push.Sha is null ? null : brainProvider.GetCommitWebUrl(push.Sha),
                PushAttempts = push.Attempts,
                BaseBranch = brainProvider.BaseBranch
            }
        };
    }

    /// <summary>
    /// Captures the review phase token usage (preserved regardless of subsequent step outcomes).
    /// </summary>
    private void RecordReviewUsage(AdversarialReviewResult? reviewResult)
    {
        if (reviewResult is null)
            return;

        RecordUsage(reviewResult.ReviewAgentResult, "brain_review");
        RecordUsage(reviewResult.RefinementAgentResult, "brain_refinement");
    }


    /// <summary>
    /// Step 1: Clones the brain repo and archives any v1 content (spec 054, Task 7A.2).
    /// Non-fatal for the archive step — failures are logged as warnings and the run continues.
    /// </summary>
    private async Task CloneAndArchiveBrainAsync(
        ConsolidationJobMessage job,
        IRepositoryProvider brainProvider,
        string workspacePath,
        CancellationToken ct)
    {
        TransitionTo(PipelineStep.CloningRepository);
        Directory.CreateDirectory(workspacePath);
        Logger.Information("Cloning brain repo for consolidation run {RunId} into {Workspace}", // NOSONAR S6664 — one progress log per consolidation phase
            job.JobId, workspacePath);

        await RunWithTracingAsync("BrainConsolidation.Clone", job.JobId, async _ =>
        {
            await brainProvider.CloneAsync(workspacePath, ct);
        });

        // Archive v1 content
        try
        {
            var trackedFiles = (await _brainUpdateService.ListTrackedFilesAsync(workspacePath, ct))
                .Select(p =>
                {
                    string? firstLine = null;
                    var full = Path.Combine(workspacePath, p.Replace('/', Path.DirectorySeparatorChar));
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        using var sr = new System.IO.StreamReader(full, new System.Text.UTF8Encoding(false, true));
                        firstLine = sr.ReadLine();
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Logger.Warning(ex, "Failed to read brain file {Path}", full); }
                    return new CodingAgent.Pipeline.Brain.BrainTrackedFile(p, firstLine);
                }).ToList();

            var moves = CodingAgent.Pipeline.Brain.BrainV1Archiver.Plan(trackedFiles);
            foreach (var move in moves)
            {
                var from = Path.Combine(workspacePath, move.From.Replace('/', Path.DirectorySeparatorChar));
                var to = Path.Combine(workspacePath, move.To.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to, overwrite: true);
            }

            var readmePath = Path.Combine(workspacePath, "README.md");
            var readmeContent = CodingAgent.Pipeline.Brain.BrainReadmeTemplate.Text;
            if (!File.Exists(readmePath) || await File.ReadAllTextAsync(readmePath, ct) != readmeContent)
                await File.WriteAllTextAsync(readmePath, readmeContent, new System.Text.UTF8Encoding(false), ct);

            if (moves.Count > 0)
            {
                await brainProvider.CommitAllAsync(workspacePath, CodingAgent.Pipeline.Brain.BrainLayout.ArchiveCommitMessage, ct);
                Logger.Information("Brain consolidation archived {Count} v1 files for run {RunId}", moves.Count, job.JobId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Brain archive step failed for run {RunId}, continuing", job.JobId);
        }
    }

    /// <summary>
    /// Step 3: Executes the consolidation agent and returns the result.
    /// Returns a non-null failure when the agent step fails so the caller can early-return.
    /// </summary>
    private async Task<(AgentResult agentResult, ConsolidationJobResult? failure)> RunConsolidationAgentAsync(
        ConsolidationJobMessage job,
        IAgentProvider agentProvider,
        string workspacePath,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var prompt = ConsolidationPromptBuilder.BuildBrainReviewPrompt();
        return await RunWithTracingAsync("BrainConsolidation.AgentExecution", job.JobId, async _ =>
        {
            return await ExecuteAgentAndCheckAsync(
                agentProvider,
                new AgentRequest
                {
                    Prompt = prompt,
                    WorkspacePath = workspacePath,
                    Timeout = job.PipelineConfiguration.AgentTimeout
                },
                job,
                onOutputLine,
                "brain_consolidation",
                ct: ct);
        });
    }

    /// <summary>
    /// Step 4b: Runs the adversarial review phase. Returns null when <paramref name="skipReview"/> is true.
    /// </summary>
    private async Task<AdversarialReviewResult?> RunAdversarialReviewPhaseAsync(
        ConsolidationJobMessage job,
        IAgentProvider agentProvider,
        string workspacePath,
        bool skipReview,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        if (skipReview) return null;

        return await RunWithTracingAsync("BrainConsolidation.AdversarialReview", job.JobId, async _ =>
        {
            return await AdversarialReviewHelper.ExecuteReviewAsync(
                new AdversarialReviewRequest(
                    agentProvider,
                    workspacePath,
                    new AdversarialReviewPrompts(
                        ConsolidationPromptBuilder.BuildBrainConsolidationReviewPrompt(),
                        ConsolidationPromptBuilder.BuildBrainConsolidationRefinementPrompt(),
                        AgentWorkspacePaths.BrainConsolidationReviewFilePath),
                    new AdversarialReviewConfig
                    {
                        Enabled = job.PipelineConfiguration.BrainConsolidationReviewEnabled,
                        AgentTimeout = job.PipelineConfiguration.AgentTimeout
                    },
                    onOutputLine,
                    Logger,
                    ExecuteAgent: (r, _, c) => ExecuteWithProviderRetryAsync(
                        agentProvider, r, job, onOutputLine, c)),
                ct);
        });
    }

    /// <summary>
    /// Step 6: Reads the review summary file, parses it, validates the working-tree changes against
    /// <paramref name="baseCommitSha"/>, and returns the refusal reason and outcome. Commits the agent made itself count
    /// as working-tree changes like any other. An exception during validation is a refusal (`validation_error`): nothing
    /// is committed or pushed.
    /// </summary>
    private async Task<(string? refusalReason, string? refusalDetail, BrainConsolidationOutcome? outcome, bool validated)> ValidateBrainReviewAsync(
        ConsolidationJobMessage job,
        string workspacePath,
        string baseCommitSha,
        CancellationToken ct)
    {
        var reviewValidated = false;
        try
        {
            var summaryPath = Path.Combine(workspacePath, CodingAgent.Pipeline.AgentWorkspacePaths.BrainReviewSummaryFilePath);
            var summaryJson = File.Exists(summaryPath) ? await File.ReadAllTextAsync(summaryPath, ct) : null;
            var parseResult = CodingAgent.Pipeline.Brain.BrainReviewSummaryParser.Parse(summaryJson);
            BrainConsolidationOutcome? reviewOutcome = null;
            if (parseResult.Summary is not null)
            {
                reviewOutcome = CodingAgent.Pipeline.Brain.BrainReviewSummaryParser.ToOutcome(parseResult.Summary);
                reviewOutcome = CodingAgent.Pipeline.Brain.BrainReviewSummaryParser.Cap(reviewOutcome);
            }

            var changes = _brainUpdateService.GetWorkingTreeChanges(workspacePath, baseCommitSha);
            var baseContents = _brainUpdateService.ReadFilesAtCommit(workspacePath, baseCommitSha);
            if (parseResult.Summary is not null)
            {
                reviewOutcome = CodingAgent.Pipeline.Brain.BrainReviewSummaryParser.Cap(
                    CodingAgent.Pipeline.Brain.BrainReviewSummaryParser.ToOutcome(
                        CodingAgent.Pipeline.Brain.BrainReviewSummaryParser.Reconcile(parseResult.Summary, baseContents)));
            }
            var secrets = ConsolidationSecretMasking.NotIn(ConsolidationSecretMasking.SecretsOf(job), baseContents.Values);
            var newContents = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var c in changes)
            {
                if (c.Kind == CodingAgent.Pipeline.Models.BrainPathChangeKind.Deleted)
                {
                    newContents[c.Path] = null;
                    continue;
                }
                var fullChangedPath = Path.Combine(workspacePath, c.Path.Replace('/', Path.DirectorySeparatorChar));
                newContents[c.Path] = File.Exists(fullChangedPath)
                    ? await ReadMaskedAsync(fullChangedPath, secrets, ct)
                    : null;
            }

            var validationInput = new CodingAgent.Pipeline.Brain.BrainReviewValidationInput(
                changes, baseContents, newContents,
                GroupRepositoryNames: job.BrainGroup?.Select(m => m.RepositoryShortName).ToList() ?? [],
                SummaryJson: summaryJson);
            var validation = CodingAgent.Pipeline.Brain.BrainReviewValidator.Validate(validationInput);
            if (!validation.IsValid)
            {
                Logger.Warning("Brain review validation refused for run {RunId}: {Reason} ({Detail})",
                    job.JobId, validation.Reason, validation.Detail);
                return (validation.Reason, validation.Detail, reviewOutcome, reviewValidated);
            }

            reviewValidated = true;
            return (null, null, reviewOutcome, reviewValidated);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Brain review validation failed for run {RunId}; refusing the push", job.JobId);
            return (CodingAgent.Pipeline.Brain.BrainReviewRefusalReasons.ValidationError, ex.Message, null, false);
        }
    }

    /// <summary>
    /// Reads a changed file and masks <paramref name="secrets"/> in it, in the file too: the review commits the working tree.
    /// </summary>
    private static async Task<string> ReadMaskedAsync(string path, IReadOnlyDictionary<string, string> secrets, CancellationToken ct)
    {
        var content = await File.ReadAllTextAsync(path, ct);
        var masked = SecretMasker.Mask(content, secrets);
        if (masked != content)
            await File.WriteAllTextAsync(path, masked, ct);
        return masked;
    }

    /// <summary>
    /// Step 6b: Gives the agent exactly one repair round for a repairable refusal, then validates again.
    /// Returns the original refusal when the repair cannot run, fails, or still cannot be validated.
    /// </summary>
    private async Task<(string? refusalReason, string? refusalDetail, BrainConsolidationOutcome? outcome, bool validated)> RepairBrainReviewAsync(
        ConsolidationJobMessage job,
        IAgentProvider agentProvider,
        string baseCommitSha,
        (string Reason, string? Detail, BrainConsolidationOutcome? Outcome) refusal,
        Action<string>? onOutputLine,
        CancellationToken ct)
    {
        var (reason, detail, outcome) = refusal;
        var original = (reason, detail, outcome, false);
        var workspacePath = ResolveWorkspacePath(job);
        Logger.Information("Brain review repair round for run {RunId}: {Reason} ({Detail})",
            job.JobId, reason, detail);

        AgentResult result;
        try
        {
            result = await RunWithTracingAsync("BrainConsolidation.Repair", job.JobId, async _ =>
                await ExecuteWithProviderRetryAsync(
                    agentProvider,
                    new AgentRequest
                    {
                        Prompt = ConsolidationPromptBuilder.BuildBrainReviewRepairPrompt(reason, detail, baseCommitSha),
                        WorkspacePath = workspacePath,
                        Timeout = job.PipelineConfiguration.AgentTimeout,
                        UseResume = false
                    },
                    job,
                    onOutputLine,
                    ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Brain review repair for run {RunId} did not finish; keeping the refusal", job.JobId);
            return original;
        }

        RecordUsage(result, "brain_repair");

        if (result.ExitCode != 0)
        {
            Logger.Warning("Brain review repair for run {RunId} did not finish; keeping the refusal", job.JobId);
            return original;
        }

        var (newReason, newDetail, newOutcome, newValidated) =
            await ValidateBrainReviewAsync(job, workspacePath, baseCommitSha, ct);

        if (newReason == CodingAgent.Pipeline.Brain.BrainReviewRefusalReasons.ValidationError || (newReason is null && !newValidated))
        {
            Logger.Warning("Brain review repair for run {RunId} could not be validated; keeping the refusal", job.JobId);
            return original;
        }

        Logger.Information("Brain review repair for run {RunId}: {RepairOutcome}",
            job.JobId, newReason is null ? "fixed" : $"still refused: {newReason}");
        return (newReason, newDetail, newOutcome, newValidated);
    }

    /// <summary>
    /// Steps 7a and 7b: Commits the validated working-tree changes on <paramref name="baseCommitSha"/> and pushes them to
    /// the base branch. Whatever the agent committed, moved or staged is dropped first, so the push carries the worker's
    /// one commit on the commit the agent started from.
    /// Returns a non-null failure (with token usages populated) when commit or push fails.
    /// </summary>
    private async Task<(int pushAttempts, string? pushedSha, ConsolidationJobResult? failure)> CommitAndPushBrainAsync(
        ConsolidationJobMessage job,
        IRepositoryProvider brainProvider,
        string workspacePath,
        string baseCommitSha,
        (TokenUsage? Diff, TokenUsage? Review, TokenUsage? Refinement) usage,
        CancellationToken ct)
    {
        TransitionTo(PipelineStep.PushingBrainChanges);
        Logger.Information("Committing brain consolidation changes for run {RunId}", job.JobId);
        var commitMessage = CodingAgent.Pipeline.Brain.BrainLayout.ReviewCommitMessage(job.JobId);

        using (var commitActivity = PipelineTelemetry.ActivitySource.StartActivity("BrainConsolidation.Commit"))
        {
            commitActivity?.SetTag("pipeline.run_id", job.JobId);
            try
            {
                _brainUpdateService.ResetBranchToCommit(workspacePath, brainProvider.BaseBranch, baseCommitSha);
                await brainProvider.CommitAllAsync(workspacePath, commitMessage, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                commitActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                commitActivity?.AddException(ex);
                Logger.Error(ex, "Commit failed for brain consolidation run {RunId}: {Message}", job.JobId, ex.Message);
                return (0, null, new ConsolidationJobResult
                {
                    JobId = job.JobId,
                    Success = false,
                    ErrorMessage = $"Commit failed: {ex.Message}",
                    DiffSummaryTokenUsage = usage.Diff,
                    ReviewTokenUsage = usage.Review,
                    RefinementTokenUsage = usage.Refinement
                });
            }
        }

        // Push to base branch. Many repositories feed one brain, so their runs may have pushed
        // lessons since the clone; the push then merges those lines in instead of failing.
        Logger.Information("Pushing brain consolidation changes for run {RunId}", job.JobId);
        int pushAttempts;
        using (var pushActivity = PipelineTelemetry.ActivitySource.StartActivity("BrainConsolidation.Push"))
        {
            pushActivity?.SetTag("pipeline.run_id", job.JobId);
            try
            {
                pushAttempts = await _brainUpdateService.PushConsolidationAsync(
                    workspacePath, commitMessage, brainProvider, ct, job.PipelineConfiguration.BrainPushMaxRetries);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pushActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                pushActivity?.AddException(ex);
                Logger.Error(ex, "Push failed for brain consolidation run {RunId}: {Message}", job.JobId, ex.Message);
                return (0, null, new ConsolidationJobResult
                {
                    JobId = job.JobId,
                    Success = false,
                    ErrorMessage = $"Push failed: {ex.Message}",
                    DiffSummaryTokenUsage = usage.Diff,
                    ReviewTokenUsage = usage.Review,
                    RefinementTokenUsage = usage.Refinement
                });
            }
        }

        // Read the SHA of the commit that was just pushed. Failure here must never fail the run.
        string? pushedSha = null;
        try
        {
            pushedSha = await brainProvider.GetHeadCommitShaAsync(workspacePath, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Could not read the pushed brain commit for run {RunId}", job.JobId);
        }
        if (string.IsNullOrEmpty(pushedSha)) pushedSha = null;

        return (pushAttempts, pushedSha, null);
    }

    /// <summary>
    /// Generates the diff summary file and validates its content threshold.
    /// Returns (skipReview, diffResult).
    /// </summary>
    private async Task<(bool skipReview, AgentResult? diffResult)> TryGenerateDiffSummaryAsync(
        ConsolidationJobMessage job, IAgentProvider agentProvider, string workspacePath,
        Action<string>? onOutputLine, CancellationToken ct)
    {
        // The diff summary only feeds the adversarial review; without the review it would be a wasted agent call.
        if (!job.PipelineConfiguration.BrainConsolidationReviewEnabled)
        {
            onOutputLine?.Invoke("⏭️ Adversarial review disabled, skipping the diff summary");
            return (skipReview: true, null);
        }

        using var diffActivity = PipelineTelemetry.ActivitySource.StartActivity("BrainConsolidation.DiffGeneration");
        diffActivity?.SetTag("pipeline.run_id", job.JobId);
        try
        {
            var diffFilePath = Path.Combine(workspacePath, AgentWorkspacePaths.BrainConsolidationDiffFilePath);
            if (File.Exists(diffFilePath)) File.Delete(diffFilePath);

            onOutputLine?.Invoke("📝 Requesting diff summary from generator...");
            var diffResult = await ExecuteWithProviderRetryAsync(
                agentProvider,
                new AgentRequest
                {
                    Prompt = ConsolidationPromptBuilder.BuildBrainConsolidationDiffPrompt(),
                    WorkspacePath = workspacePath,
                    Timeout = job.PipelineConfiguration.AgentTimeout,
                    UseResume = true
                },
                job, onOutputLine, ct);

            if (!File.Exists(diffFilePath))
            {
                Logger.Warning("Diff summary file not produced at {Path}, skipping review", AgentWorkspacePaths.BrainConsolidationDiffFilePath);
                onOutputLine?.Invoke("⚠️ Diff summary file not produced — skipping review");
                return (skipReview: true, diffResult);
            }

            var diffContent = await File.ReadAllTextAsync(diffFilePath, ct);
            if (diffContent.Trim().Length < AdversarialReviewHelper.MinimumContentThreshold)
            {
                Logger.Warning("Diff summary file too short ({Length} chars), skipping review", diffContent.Trim().Length);
                onOutputLine?.Invoke($"⚠️ Diff summary too short ({diffContent.Trim().Length} chars) — skipping review");
                return (skipReview: true, diffResult);
            }

            return (skipReview: false, diffResult);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diffActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            diffActivity?.AddException(ex);
            Logger.Warning(ex, "Diff summary step failed: {Message}, skipping review entirely", ex.Message);
            onOutputLine?.Invoke($"⚠️ Diff summary failed: {ex.Message} — skipping review");
            return (skipReview: true, null);
        }
    }

    /// <summary>
    /// Parses consolidation metrics from the agent's output text.
    /// Looks for patterns like "Files modified: N", "Entries merged: N", etc.
    /// Returns zeros for any metrics not found.
    /// </summary>
    internal static (int FilesModified, int EntriesMerged, int ContradictionsResolved, int EntriesPruned) ParseMetrics(string responseText)
    {
        var filesModified = ExtractMetric(responseText, @"[Ff]iles?\s+modified\D*(\d+)");
        var entriesMerged = ExtractMetric(responseText, @"[Ee]ntries?\s+merged\D*(\d+)");
        var contradictionsResolved = ExtractMetric(responseText, @"[Cc]ontradictions?\s+resolved\D*(\d+)");
        var entriesPruned = ExtractMetric(responseText, @"[Ee]ntries?\s+pruned\D*(\d+)");

        return (filesModified, entriesMerged, contradictionsResolved, entriesPruned);
    }

    private static int ExtractMetric(string text, string pattern)
    {
        var match = Regex.Match(text, pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }
}
