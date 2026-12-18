using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

public partial class AgentPhaseExecutor
{
    /// <summary>The phase the analysis agent calls' token usage is recorded under.</summary>
    private const string AnalysisPhase = "analysis";

    /// <summary>
    /// Executes the analysis phase: checks for existing analysis, runs agent analysis if needed,
    /// reads the analysis file, evaluates the confidence gate, and posts the analysis comment.
    /// Returns true if the pipeline should continue to code generation, false if it should stop.
    /// </summary>
    public async Task<bool> ExecuteAnalysisPhaseAsync(
        AgentPhaseContext context,
        IReadOnlyList<IssueComment> issueComments,
        bool forceRefreshFromDispatch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(issueComments);

        var (existingAnalysis, _) = DetermineExistingAnalysis(issueComments, forceRefreshFromDispatch);

        await WriteIssueContextFileAsync(context, issueComments, ct);

        if (existingAnalysis != null)
        {
            try
            {
                await UseExistingAnalysisAsync(context, existingAnalysis, ct);
            }
            catch (ProviderUnavailableException ex)
            {
                await FailForUnavailableProviderAsync(context, ex);
                return false;
            }
            return true;
        }

        // RunAgentAnalysisWithRetriesAsync returns null when RunFailure.FailAsync was already called internally
        var (analysisSucceeded, assessment) = await RunAgentAnalysisWithRetriesAsync(context, ct);
        if (!analysisSucceeded)
            return false;

        assessment = await RunAnalysisReviewIfNeededAsync(context, assessment, ct);

        return await EvaluateAnalysisGateAsync(context, issueComments, assessment, ct);
    }

    /// <summary>
    /// Determines whether an existing analysis comment is present and whether a force-refresh is needed.
    /// Returns (existingAnalysis, forceRefresh) where existingAnalysis is null if agent must re-run.
    /// </summary>
    private static (string? ExistingAnalysis, bool ForceRefresh) DetermineExistingAnalysis(
        IReadOnlyList<IssueComment> issueComments,
        bool forceRefreshFromDispatch)
    {
        var analysisComment = issueComments
            .Where(c => c.HasVerifiedMarker(CommentMarkers.AnalysisHeader))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefault();
        var gateRejection = issueComments
            .Where(c => c.HasVerifiedMarker(CommentMarkers.GateRejection))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefault();
        var gateWontDo = issueComments
            .Where(c => c.HasVerifiedMarker(CommentMarkers.GateWontDo))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefault();

        var latestGateComment = new[] { gateRejection, gateWontDo }
            .Where(c => c != null)
            .OrderByDescending(c => c!.CreatedAt)
            .FirstOrDefault();

        // Merge dispatch-level staleness with local gate-rejection detection
        bool forceRefresh = forceRefreshFromDispatch
            || (latestGateComment != null
                && (analysisComment == null
                    || latestGateComment.CreatedAt > AnalysisCommentTime.Of(analysisComment, DateTime.UtcNow)));

        if (analysisComment != null && !forceRefresh)
            return (analysisComment.Body, forceRefresh);

        return (null, forceRefresh);
    }

    /// <summary>Writes the issue context file to the workspace before running analysis.</summary>
    private async Task WriteIssueContextFileAsync(
        AgentPhaseContext context,
        IReadOnlyList<IssueComment> issueComments,
        CancellationToken ct)
    {
        var run = context.Run;
        UnverifiedInputTelemetry.RecordIssueContext(Activity.Current, _logger, run.RunId, context.Issue, issueComments);
        try
        {
            var agentDir = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.MetadataDirectory);
            Directory.CreateDirectory(agentDir);

            var issueContextContent = PromptBuilder.BuildIssueContextFileContent(context.Issue, context.ParsedIssue, issueComments, context.DownloadedImages);
            await File.WriteAllTextAsync(Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.IssueContextFilePath), issueContextContent, ct);
            _logger.Debug("Pipeline {RunId} wrote issue context to {FilePath}", run.RunId, AgentWorkspacePaths.IssueContextFilePath);
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to write issue context file, continuing without it", run.RunId);
        }
    }

    /// <summary>Uses a previously found analysis comment — warms session and transitions to posting.</summary>
    private async Task UseExistingAnalysisAsync(
        AgentPhaseContext context,
        string existingAnalysis,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        _logger.Information("Pipeline {RunId} found existing analysis comment on issue {IssueIdentifier}, skipping agent analysis",
            run.RunId, run.IssueIdentifier);
        run.AnalysisContent = existingAnalysis;
        try
        {
            var agentDir = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.MetadataDirectory);
            Directory.CreateDirectory(agentDir);
            await File.WriteAllTextAsync(Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.AnalysisFilePath), existingAnalysis, ct);
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to write existing analysis to {FilePath}, continuing without it",
                run.RunId, AgentWorkspacePaths.AnalysisFilePath);
        }
        run.AnalysisSkipped = true;
        context.Callbacks.TransitionTo(PipelineStep.AnalyzingCode);
        await AgentStallMonitor.MonitorAsync(
            new AgentMonitorContext(context.AgentProvider, run, config, "Session warm-up", context.Callbacks.NotifyChange, _logger),
            () => context.AgentProvider.EnsureSessionAsync(run.WorkspacePath!, ct),
            ct: ct);
        context.Callbacks.TransitionTo(PipelineStep.PostingAnalysis);
    }

    /// <summary>
    /// Runs the agent analysis with retries. Returns (true, assessment) on success,
    /// or (false, null) if RunFailure.FailAsync was called (pipeline should stop).
    /// </summary>
    private async Task<(bool Succeeded, AnalysisAssessment? Assessment)> RunAgentAnalysisWithRetriesAsync(
        AgentPhaseContext context,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;
        context.Callbacks.TransitionTo(PipelineStep.AnalyzingCode);

        var analysisFilePath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.AnalysisFilePath);
        var assessmentFilePath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.AnalysisAssessmentFilePath);
        AnalysisAssessment? assessment = null;
        var maxRetries = Math.Max(0, config.MaxAnalysisRetries);

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            // Delete stale artifacts before each attempt
            DeleteIfExists(analysisFilePath);
            DeleteIfExists(assessmentFilePath);

            try
            {
                try
                {
                    assessment = await RunSingleAnalysisAttemptAsync(context, analysisFilePath, assessmentFilePath, ct);
                    break; // Success — exit retry loop
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not AnalysisIncompleteException and not ProviderUnavailableException)
                {
                    throw new AnalysisIncompleteException($"Agent execution failed: {ex.Message}", ex);
                }
            }
            catch (ProviderUnavailableException ex)
            {
                await FailForUnavailableProviderAsync(context, ex);
                return (false, null);
            }
            catch (AnalysisIncompleteException ex)
            {
                if (attempt < maxRetries)
                {
                    var logException = ex.InnerException ?? ex;
                    _logger.Warning(logException, "Pipeline {RunId} analysis attempt {Attempt}/{MaxAttempts} failed, retrying", // NOSONAR S6667 — logs the unwrapped inner exception on purpose
                        run.RunId, attempt + 1, maxRetries + 1);
                    run.ChatHistory.Enqueue(new ChatEntry
                    {
                        Role = ChatRole.System,
                        Content = $"Analysis attempt {attempt + 1} failed: {ex.Message}. Retrying..."
                    });
                    context.Callbacks.NotifyChange();
                    run.AnalysisContent = null;
                    continue;
                }

                var terminalLogException = ex.InnerException ?? ex;
                _logger.Error(terminalLogException, "Pipeline {RunId} analysis failed after {Attempts} attempt(s)",
                    run.RunId, attempt + 1);
                await RunFailure.FailAsync(new FailPhaseRequest(
                    run,
                    $"Analysis failed after {attempt + 1} attempt(s): {ex.Message}",
                    PipelineStep.Failed, context.Callbacks, CancellationToken.None)
                {
                    Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.Error)
                });
                return (false, null);
            }
        }

        return (true, assessment);
    }

    /// <summary>
    /// Runs a single analysis attempt: warms session, builds prompt, executes agent,
    /// validates analysis.md and assessment.json. Throws AnalysisIncompleteException on failure.
    /// </summary>
    private async Task<AnalysisAssessment?> RunSingleAnalysisAttemptAsync(
        AgentPhaseContext context,
        string analysisFilePath,
        string assessmentFilePath,
        CancellationToken ct)
    {
        var run = context.Run;
        var config = context.Config;

        await AgentStallMonitor.MonitorAsync(
            new AgentMonitorContext(context.AgentProvider, run, config, "Session warm-up", context.Callbacks.NotifyChange, _logger),
            () => context.AgentProvider.EnsureSessionAsync(run.WorkspacePath!, ct),
            ct: ct);

        AnalysisReworkContext? reworkContext = null;
        if (run.LinkedPullRequest is not null)
        {
            var hasReviewFeedback = run.LinkedPullRequest.ReviewComments.Count > 0 || run.HasVerifiedPrComments;

            reworkContext = new AnalysisReworkContext(
                PrNumber: run.LinkedPullRequest.Number,
                BranchName: run.BranchName ?? run.LinkedPullRequest.BranchName,
                ForceResolvedFiles: run.MergeForceResolved ? run.MergeConflictFiles : Array.Empty<string>(),
                HasReviewFeedback: hasReviewFeedback);
        }

        var analysisPrompt = PromptBuilder.BuildAnalysisPrompt(
            config.AnalysisPrompt, context.Issue, context.ParsedIssue,
            imageCount: context.DownloadedImages?.Count ?? 0,
            reworkContext: reworkContext,
            hasLinkedIssues: run.LinkedPullRequest is null && run.LinkedIssueContexts is { Count: > 0 });
        _logger.Debug("Pipeline {RunId} analysis prompt:\n{Prompt}", run.RunId, analysisPrompt);
        Activity.Current?.SetTag("pipeline.prompt_length_chars", analysisPrompt.Length);

        var analysisResult = await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(context.AgentProvider, run, config, "Analysis agent", context.Callbacks.NotifyChange, _logger),
            new AgentRequest
            {
                Prompt = analysisPrompt,
                WorkspacePath = run.WorkspacePath!,
                Timeout = config.AgentTimeout,
                UseResume = true,
                ImagePaths = context.Config.EnableNativeImageParts
                    ? context.DownloadedImages?.Select(d => d.LocalPath).ToList()
                    : null,
                EnvironmentVariables = context.InjectedSecrets
            },
            line => context.Callbacks.EmitOutputLine(line),
            reportStallEvent: BuildStallEventReporter(context.ReportPipelineRunEvent),
            phase: AnalysisPhase,
            ct: ct);

        run.AccumulateTokenUsage(analysisResult, phase: AnalysisPhase);

        _logger.Information("Pipeline {RunId} analysis agent completed with exit code {ExitCode}, output lines: {LineCount}",
            run.RunId, analysisResult.ExitCode, analysisResult.OutputLines.Count);

        if (!analysisResult.Success && ProviderUnavailableException.IsProviderFailure(analysisResult.ErrorCategory))
            throw new ProviderUnavailableException(analysisResult.ErrorCategory, ProviderUnavailableException.Describe(analysisResult));

        ValidateAnalysisFile(run, analysisFilePath, analysisResult);

        run.AnalysisContent = await File.ReadAllTextAsync(analysisFilePath, ct);
        _logger.Information("Pipeline {RunId} read analysis from {AnalysisFilePath}", run.RunId, analysisFilePath);

        if (!File.Exists(assessmentFilePath))
        {
            var tailOutput = analysisResult.OutputLines.Count > 0
                ? string.Join(Environment.NewLine, analysisResult.OutputLines.TakeLast(PipelineConstants.OutputTailLineCount))
                : PipelineConstants.NoOutputFallback;
            _logger.Warning("Pipeline {RunId} analysis-assessment.json not found. Exit code: {ExitCode}, last output:\n{Output}",
                run.RunId, analysisResult.ExitCode, tailOutput);
        }

        return await ReadAssessmentAsync(run, ct);
    }

    /// <summary>
    /// Ends a run whose model provider is unavailable (rate limit, overload, rejected credentials, a CLI
    /// that refused its configuration) as an infrastructure failure. A rate limit or overload reaches this
    /// point only after the agent call's own retries (AgentStallMonitor.MaxProviderRetries) are used up.
    /// The run ends with <c>agent:error</c> like other infrastructure failures, not
    /// <c>agent:needs-refinement</c>, which would ask the author to rewrite an issue that is not at fault.
    /// </summary>
    private async Task FailForUnavailableProviderAsync(AgentPhaseContext context, ProviderUnavailableException ex)
    {
        var run = context.Run;
        _logger.Error("Pipeline {RunId} stopped: {Message}", run.RunId, ex.Message);
        await RunFailure.FailAsync(new FailPhaseRequest(
            run, ex.Message, PipelineStep.Failed, context.Callbacks, CancellationToken.None)
        {
            FailureCategory = FailureReason.InfrastructureFailure,
            OutputLine = $"❌ {ex.Message} — an infrastructure failure, not a problem with the issue"
        });
    }

    /// <summary>Validates that analysis.md exists and meets minimum length. Throws AnalysisIncompleteException if not.</summary>
    private void ValidateAnalysisFile(PipelineRun run, string analysisFilePath, AgentResult analysisResult)
    {
        if (!File.Exists(analysisFilePath))
        {
            var tailOutput = analysisResult.OutputLines.Count > 0
                ? string.Join(Environment.NewLine, analysisResult.OutputLines.TakeLast(PipelineConstants.OutputTailLineCount))
                : PipelineConstants.NoOutputFallback;
            _logger.Warning("Pipeline {RunId} analysis.md not found. Exit code: {ExitCode}, last output:\n{Output}",
                run.RunId, analysisResult.ExitCode, tailOutput);
            throw new AnalysisIncompleteException("analysis.md not found after agent execution");
        }

        var analysisLength = new FileInfo(analysisFilePath).Length;
        if (analysisLength < MinAnalysisLength)
        {
            _logger.Warning("Pipeline {RunId} analysis.md too short ({Length} bytes, minimum {MinLength})",
                run.RunId, analysisLength, MinAnalysisLength);
            throw new AnalysisIncompleteException($"analysis.md too short ({analysisLength} bytes, minimum {MinAnalysisLength})");
        }
    }

    /// <summary>
    /// Runs adversarial review if needed, then re-reads analysis outputs if refinement was triggered.
    /// Returns the (potentially updated) assessment.
    /// </summary>
    private async Task<AnalysisAssessment?> RunAnalysisReviewIfNeededAsync(
        AgentPhaseContext context,
        AnalysisAssessment? currentAssessment,
        CancellationToken ct)
    {
        if (context.Run.AnalysisContent is null) return currentAssessment;

        var run = context.Run;
        var config = context.Config;
        var analysisFilePath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.AnalysisFilePath);

        context.Callbacks.TransitionTo(PipelineStep.ReviewingAnalysis);
        _logger.Information("Pipeline {RunId} starting analysis review (adversarial feedback loop)", run.RunId);

        var reviewConfig = new AdversarialReviewConfig
        {
            Enabled = config.AnalysisReviewEnabled,
            AgentTimeout = config.AgentTimeout
        };

        var reviewPrompt = PromptBuilder.BuildAnalysisReviewPrompt(
            config.AnalysisReviewPrompt, context.Issue, context.ParsedIssue);
        var refinementPrompt = PromptBuilder.BuildAnalysisRefinementPrompt(config.AnalysisRefinementPrompt);

        var reviewAgents = new AdversarialReviewAgentOptions(
            "Analysis review agent", "Analysis refinement agent", AnalysisPhase, AnalysisPhase);

        var reviewResult = await AdversarialReviewHelper.ExecuteReviewAsync(
            new AdversarialReviewRequest(
                context.AgentProvider,
                run.WorkspacePath!,
                new AdversarialReviewPrompts(
                    reviewPrompt,
                    refinementPrompt,
                    AgentWorkspacePaths.AnalysisReviewFilePath),
                reviewConfig,
                line => context.Callbacks.EmitOutputLine(line),
                _logger,
                BuildReviewExecuteAgent(context.AgentProvider, run, config, context.Callbacks,
                    context.ReportPipelineRunEvent, _logger, reviewAgents)),
            ct);

        // The reviewer and the refinement are agent calls of their own; count their tokens too.
        AccumulateReviewTokenUsage(run, reviewResult, reviewAgents);

        if (!reviewResult.RefinementTriggered) return currentAssessment;

        return await ReReadAnalysisAfterRefinementAsync(run, analysisFilePath, currentAssessment, ct);
    }

    /// <summary>Re-reads analysis.md and assessment.json after adversarial refinement. Returns updated assessment.</summary>
    private async Task<AnalysisAssessment?> ReReadAnalysisAfterRefinementAsync(PipelineRun run, string analysisFilePath, AnalysisAssessment? currentAssessment, CancellationToken ct)
    {
        if (File.Exists(analysisFilePath))
        {
            var refinedLength = new FileInfo(analysisFilePath).Length;
            if (refinedLength >= MinAnalysisLength)
            {
                run.AnalysisContent = await File.ReadAllTextAsync(analysisFilePath, ct);
                _logger.Information("Pipeline {RunId} re-read refined analysis ({Length} bytes)", run.RunId, refinedLength);
            }
            else
            {
                _logger.Warning("Pipeline {RunId} refined analysis too short ({Length} bytes), keeping original", run.RunId, refinedLength);
            }
        }

        try
        {
            return await ReadAssessmentAsync(run, ct);
        }
        catch (AnalysisIncompleteException ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to re-read assessment after refinement, keeping original", run.RunId);
            return currentAssessment;
        }
    }

    /// <summary>
    /// Evaluates the analysis gate (not_ready / wont_do / ready) and posts the appropriate comment.
    /// Returns false if the pipeline should stop; true if it should continue.
    /// </summary>
    private async Task<bool> EvaluateAnalysisGateAsync(
        AgentPhaseContext context,
        IReadOnlyList<IssueComment> issueComments,
        AnalysisAssessment? assessment,
        CancellationToken ct)
    {
        var run = context.Run;

        run.AnalysisRecommendation = ParseRecommendation(assessment?.Recommendation);
        run.AnalysisConcerns = assessment?.Concerns ?? Array.Empty<string>();
        run.AnalysisBlockingIssues = assessment?.BlockingIssues ?? Array.Empty<string>();

        // isNotReady is checked first: non-empty blockingIssues forces not_ready regardless of recommendation
        var isNotReady = assessment != null && (
            run.AnalysisRecommendation == AnalysisGateResult.NotReady
            || (assessment.BlockingIssues.Count > 0));

        var isWontDo = run.AnalysisRecommendation == AnalysisGateResult.WontDo;

        if (isNotReady)
            return await HandleNotReadyGateAsync(context, issueComments, assessment!, ct);

        if (isWontDo)
            return await HandleWontDoGateAsync(context, issueComments, assessment!, ct);

        // Ready path — post analysis and continue
        context.Callbacks.TransitionTo(PipelineStep.PostingAnalysis);
        await PostAnalysisCommentAsync(run, context.Issue, context.IssueOps, assessment, issueComments, ct);
        return true;
    }

    /// <summary>Handles the not-ready gate path: posts comments and ends the run with agent:needs-refinement.</summary>
    private async Task<bool> HandleNotReadyGateAsync(
        AgentPhaseContext context,
        IReadOnlyList<IssueComment> issueComments,
        AnalysisAssessment assessment,
        CancellationToken ct)
    {
        var run = context.Run;
        context.Callbacks.TransitionTo(PipelineStep.PostingAnalysis);
        await PostAnalysisCommentAsync(run, context.Issue, context.IssueOps, assessment, issueComments, ct);

        var abortComment = BuildNotReadyComment(assessment,
            AgentPostFooter.Format(run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedAnalysisSuffix));
        try { await context.IssueOps.PostCommentAsync(run.IssueIdentifier, abortComment, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.Warning(ex, "Pipeline {RunId} failed to post not-ready comment", run.RunId); }

        // GateRejected marks the run as stopped by the gate, as on the won't-do path. The run ends
        // Completed: the agent reports Succeeded and the label comes from FinalLabel
        // (agent:needs-refinement) on every completion path.
        run.FailureCategory = FailureReason.GateRejected;
        // Blocking issues force this path whatever the recommendation; record the verdict acted on,
        // so telemetry, the stored outcome and the Attention page see a not-ready run.
        run.AnalysisRecommendation = AnalysisGateResult.NotReady;
        return await RunFailure.FailAsync(new FailPhaseRequest(
            run,
            $"Analysis gate: needs refinement — {assessment.Reason ?? "issue not ready"}",
            PipelineStep.Completed, context.Callbacks, ct)
        {
            Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.NeedsRefinement)
        });
    }

    /// <summary>Handles the won't-do gate path: posts comment and fails the phase.</summary>
    private async Task<bool> HandleWontDoGateAsync(
        AgentPhaseContext context,
        IReadOnlyList<IssueComment> issueComments,
        AnalysisAssessment assessment,
        CancellationToken ct)
    {
        var run = context.Run;
        context.Callbacks.TransitionTo(PipelineStep.PostingAnalysis);
        await PostAnalysisCommentAsync(run, context.Issue, context.IssueOps, assessment, issueComments, ct);

        var wontDoComment = BuildWontDoComment(assessment,
            AgentPostFooter.Format(run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedAnalysisSuffix));
        try { await context.IssueOps.PostCommentAsync(run.IssueIdentifier, wontDoComment, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.Warning(ex, "Pipeline {RunId} failed to post won't-do comment", run.RunId); }

        // Set GateRejected for consistent in-memory and DB categorisation (issue #2956).
        // Won't-do uses PipelineStep.Completed → HttpPrimaryCompletionReporter maps this to
        // WorkItemStatus.Succeeded. The reporter persists FailureReason via
        // payload.FailureCategory?.ToString() (fallback from the resolver) so GateRejected IS
        // written to the DB for won't-do rows even though status is Succeeded.
        // HasAgentErrorSince only queries Status == Failed && FailureReason == AgentError, so
        // writing GateRejected on a Succeeded row is harmless for that check.
        run.FailureCategory = FailureReason.GateRejected;
        return await RunFailure.FailAsync(new FailPhaseRequest(
            run,
            $"Analysis gate: won't do — {assessment.Reason ?? "no code changes needed"}",
            PipelineStep.Completed, context.Callbacks, ct)
        {
            Swap = LabelSwap.ViaIssueOps(context.IssueOps, run.IssueIdentifier, AgentLabels.WontDo)
        });
    }

    private async Task<AnalysisAssessment> ReadAssessmentAsync(PipelineRun run, CancellationToken ct)
    {
        var assessmentPath = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.AnalysisAssessmentFilePath);
        // NOTE: This method intentionally does NOT use JsonFileReader.TryReadJsonFileAsync.
        // The shared helper returns null on any error condition, but ReadAssessmentAsync must
        // throw AnalysisIncompleteException so the pipeline can surface actionable failure
        // messages (missing file, deserialized-to-null, missing recommendation field, malformed JSON,
        // I/O failure) with run-scoped context. Replacing this with the null-returning helper would
        // silently swallow errors that the pipeline depends on for retry/failure routing.
        if (!File.Exists(assessmentPath))
        {
            _logger.Warning("Pipeline {RunId} analysis-assessment.json not found at {Path}", run.RunId, assessmentPath);
            throw new AnalysisIncompleteException("analysis-assessment.json not found after agent execution");
        }

        try
        {
            var json = await File.ReadAllTextAsync(assessmentPath, ct);
            var result = JsonSerializer.Deserialize<AnalysisAssessment>(json, PipelineJsonOptions.Lenient);
            if (result is null)
            {
                _logger.Warning("Pipeline {RunId} analysis-assessment.json deserialized to null", run.RunId);
                throw new AnalysisIncompleteException("analysis-assessment.json deserialized to null");
            }
            if (string.IsNullOrWhiteSpace(result.Recommendation))
            {
                _logger.Warning("Pipeline {RunId} analysis-assessment.json missing 'recommendation' field", run.RunId);
                throw new AnalysisIncompleteException("analysis-assessment.json missing required 'recommendation' field");
            }
            return result;
        }
        catch (JsonException ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} analysis-assessment.json contains malformed JSON", run.RunId);
            throw new AnalysisIncompleteException("analysis-assessment.json contains malformed JSON", ex);
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to read analysis-assessment.json", run.RunId);
            throw new AnalysisIncompleteException($"Failed to read analysis-assessment.json: {ex.Message}", ex);
        }
    }

    private async Task PostAnalysisCommentAsync(
        PipelineRun run, IssueDetail issue,
        IAgentIssueOperations issueOps, AnalysisAssessment? assessment,
        IReadOnlyList<IssueComment> issueComments, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(run.AnalysisContent))
        {
            _logger.Warning("Pipeline {RunId} skipping analysis comment — no content", run.RunId);
            return;
        }

        try
        {
            var analysis = IssueAnalysisComment.FromAgentAnalysis(issue, run.AnalysisContent, assessment);
            var markdown = analysis.ToMarkdown();
            markdown += Environment.NewLine + Environment.NewLine
                + AgentPostFooter.Format(run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedAnalysisSuffix);

            // Embed body hash for staleness detection
            var bodyHash = AnalysisBodyHash.Compute(issue.Description);
            markdown += $"\n<!-- agent:analysis-body-hash:{bodyHash} -->";
            // One minute early: the pod's clock and the provider's clock differ, and a gate comment is posted seconds after this edit.
            // A marker later than that gate comment would hide the rejection from the next run.
            markdown += "\n" + AnalysisCommentTime.Marker(DateTime.UtcNow.AddMinutes(-1));

            var existingComment = issueComments
                .Where(c => c.HasVerifiedMarker(CommentMarkers.AnalysisHeader))
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefault();

            if (existingComment is not null)
            {
                // TODO: long.Parse throws FormatException if a provider returns a non-numeric comment ID.
                // Use long.TryParse with a fallback to PostCommentAsync and a descriptive log warning
                // once non-GitHub/GitLab providers are introduced. See review finding on AgentPhaseExecutor.Analysis.cs:502.
                await issueOps.UpdateCommentAsync(run.IssueIdentifier, long.Parse(existingComment.Id), markdown, ct);
                _logger.Information("Pipeline {RunId} updated existing analysis comment on issue {IssueIdentifier}",
                    run.RunId, run.IssueIdentifier);
            }
            else
            {
                await issueOps.PostCommentAsync(run.IssueIdentifier, markdown, ct);
                _logger.Information("Pipeline {RunId} posted new analysis comment on issue {IssueIdentifier}",
                    run.RunId, run.IssueIdentifier);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to post analysis comment on issue {IssueIdentifier}", run.RunId, run.IssueIdentifier);
        }
    }

    public static string BuildNotReadyComment(AnalysisAssessment assessment, string? footer = null)
        => BuildGateComment(
            "## ⚠️ Analysis Gate: Needs Refinement",
            assessment.Reason,
            assessment.BlockingIssues,
            "*The issue has been labeled `agent:needs-refinement`. Refine the issue description addressing the blocking issues above, then remove the `agent:needs-refinement` label and add `agent:next` to retry. An issue that still carries `agent:needs-refinement` is not picked up.*",
            CommentMarkers.GateRejection,
            footer);

    public static string BuildWontDoComment(AnalysisAssessment assessment, string? footer = null)
        => BuildGateComment(
            "## 🚫 Analysis Gate: Won't Do",
            assessment.Reason,
            null,
            "*The agent analyzed the codebase and determined no code changes are needed. The issue has been labeled `agent:wont-do`. If you disagree with this assessment, remove the label and re-apply `agent:next` to retry with a fresh analysis.*",
            CommentMarkers.GateWontDo,
            footer);

    private static string BuildGateComment(
        string header,
        string? reason,
        IReadOnlyList<string>? blockingIssues,
        string footerText,
        string marker,
        string? footer)
    {
        var sb = new StringBuilder();
        sb.AppendLine(header);
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(reason))
            sb.AppendLine(reason);

        if (blockingIssues is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("### Blocking Issues");
            foreach (var issue in blockingIssues)
                sb.AppendLine($"- {issue}");
        }

        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine(footerText);
        if (footer is not null)
        {
            sb.AppendLine();
            sb.AppendLine(footer);
        }
        sb.AppendLine();
        sb.AppendLine(marker);
        return sb.ToString().TrimEnd();
    }

    private static AnalysisGateResult? ParseRecommendation(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return AnalysisGateResult.NotReady;

        if (string.Equals(value, "ready", StringComparison.OrdinalIgnoreCase))
            return AnalysisGateResult.Ready;
        if (string.Equals(value, "not_ready", StringComparison.OrdinalIgnoreCase))
            return AnalysisGateResult.NotReady;
        if (string.Equals(value, "wont_do", StringComparison.OrdinalIgnoreCase))
            return AnalysisGateResult.WontDo;

        return AnalysisGateResult.NotReady;
    }
}
