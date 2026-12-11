using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Serilog;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Configuration for a single adversarial review pass.
/// </summary>
public sealed record AdversarialReviewConfig
{
    /// <summary>Whether the review is enabled for this phase.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Timeout for both the review and refinement agent calls.</summary>
    public required TimeSpan AgentTimeout { get; init; }
}

/// <summary>
/// The prompts and findings file for a single adversarial review pass.
/// </summary>
/// <param name="ReviewPrompt">Prompt for the isolated discriminator (reviewer) agent call.</param>
/// <param name="RefinementPrompt">Prompt for the generator refinement call, sent when the review finds CRITICAL/WARNING issues.</param>
/// <param name="ReviewFilePath">Workspace-relative path of the review findings file the reviewer writes.</param>
public sealed record AdversarialReviewPrompts(string ReviewPrompt, string RefinementPrompt, string ReviewFilePath);

/// <summary>
/// Inputs for <see cref="AdversarialReviewHelper.ExecuteReviewAsync"/> (S107 parameter object).
/// </summary>
/// <param name="AgentProvider">Agent provider used to dispatch the review and refinement calls.</param>
/// <param name="WorkspacePath">Absolute workspace path the review reads from and writes findings to.</param>
/// <param name="Prompts">Prompts and findings file for this review pass.</param>
/// <param name="Config">Whether the review is enabled and its agent timeout.</param>
/// <param name="OnOutputLine">Receives progress output lines; may be null.</param>
/// <param name="Logger">Logger for review and refinement warnings.</param>
/// <param name="ExecuteAgent">
/// Runs each agent call of the review. Null calls <c>agentProvider.ExecuteAsync</c> directly.
/// Pipeline callers pass a delegate that goes through <c>AgentStallMonitor.ExecuteWithMonitoringAsync</c>,
/// so the calls get the provider retry and stall monitoring.
/// </param>
public sealed record AdversarialReviewRequest(
    IAgentProvider AgentProvider,
    string WorkspacePath,
    AdversarialReviewPrompts Prompts,
    AdversarialReviewConfig Config,
    Action<string>? OnOutputLine,
    ILogger Logger,
    Func<AgentRequest, AdversarialReviewCall, CancellationToken, Task<AgentResult>>? ExecuteAgent = null);

/// <summary>
/// Result of an adversarial review pass, including whether review ran,
/// whether refinement was triggered, and the agent results (tokens, cost) of both calls.
/// </summary>
public sealed record AdversarialReviewResult
{
    /// <summary>Whether the review was executed (false if disabled or skipped).</summary>
    public bool ReviewExecuted { get; init; }

    /// <summary>Whether refinement was triggered (CRITICAL/WARNING found).</summary>
    public bool RefinementTriggered { get; init; }

    /// <summary>The discriminator call's result (tokens, cost, usage details), or null if not executed.</summary>
    public AgentResult? ReviewAgentResult { get; init; }

    /// <summary>The refinement call's result (tokens, cost, usage details), or null if not executed.</summary>
    public AgentResult? RefinementAgentResult { get; init; }

    /// <summary>Token usage from the discriminator call, or null if not executed.</summary>
    public TokenUsage? ReviewTokenUsage => ReviewAgentResult?.Usage;

    /// <summary>Token usage from the refinement call, or null if not executed.</summary>
    public TokenUsage? RefinementTokenUsage => RefinementAgentResult?.Usage;

    /// <summary>Severity counts parsed from the review findings.</summary>
    public CodeReview.SeverityCounts? Severities { get; init; }

    public static AdversarialReviewResult Skipped { get; } = new() { ReviewExecuted = false };
}

/// <summary>
/// Which call of the adversarial review a delegate passed to <see cref="AdversarialReviewHelper.ExecuteReviewAsync"/> runs.
/// </summary>
public enum AdversarialReviewCall { Review, Refinement }

/// <summary>
/// Shared helper that encapsulates the adversarial review-and-refine pattern
/// used across all consolidation phases.
/// </summary>
public static class AdversarialReviewHelper
{
    /// <summary>
    /// Minimum character count for generator output files (diff summary, suggestions output)
    /// before the discriminator is dispatched. Prevents reviewing trivially short content.
    /// </summary>
    public const int MinimumContentThreshold = 20;

    /// <summary>
    /// Executes the review-and-refine cycle:
    /// 1. Delete existing review file (prevent stale findings)
    /// 2. Dispatch discriminator agent (UseResume=false, isolated session)
    /// 3. Read findings file, parse severity via SeverityParser
    /// 4. If CRITICAL or WARNING found: dispatch refinement (UseResume=true)
    /// 5. Return result with token usage and severity counts
    /// 
    /// All failures are caught (except OperationCanceledException) and logged.
    /// On failure, returns a result indicating review did not complete.
    /// </summary>
    /// <param name="request">The review inputs.</param>
    /// <param name="ct">Cancellation token for the review and refinement agent calls.</param>
    public static async Task<AdversarialReviewResult> ExecuteReviewAsync(
        AdversarialReviewRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (agentProvider, workspacePath, prompts, config, onOutputLine, logger, executeAgent) = request;
        ArgumentNullException.ThrowIfNull(agentProvider);
        ArgumentNullException.ThrowIfNull(workspacePath);
        ArgumentNullException.ThrowIfNull(prompts);
        var reviewPrompt = prompts.ReviewPrompt;
        var refinementPrompt = prompts.RefinementPrompt;
        var reviewFilePath = prompts.ReviewFilePath;
        ArgumentNullException.ThrowIfNull(reviewPrompt);
        ArgumentNullException.ThrowIfNull(refinementPrompt);
        ArgumentNullException.ThrowIfNull(reviewFilePath);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);

        if (!config.Enabled)
        {
            onOutputLine?.Invoke("⏭️ Adversarial review disabled, skipping");
            return AdversarialReviewResult.Skipped;
        }

        var absoluteReviewPath = Path.Combine(workspacePath, reviewFilePath);

        // 1. Delete stale review file
        if (File.Exists(absoluteReviewPath))
            File.Delete(absoluteReviewPath);

        try
        {
            // CRITICAL 1: Capture generator's session ID before dispatching discriminator
            var generatorSessionId = await agentProvider.GetLatestSessionIdAsync(workspacePath, ct);

            // 2. Dispatch discriminator (isolated session)
            onOutputLine?.Invoke("🔍 Dispatching adversarial reviewer...");

            var reviewRequest = new AgentRequest
            {
                Prompt = reviewPrompt,
                WorkspacePath = workspacePath,
                Timeout = config.AgentTimeout,
                UseResume = false // Isolated — no shared context
            };
            var reviewResult = executeAgent is null
                ? await agentProvider.ExecuteAsync(reviewRequest, ct)
                : await executeAgent(reviewRequest, AdversarialReviewCall.Review, ct);

            // 2a. Check discriminator exit code — non-zero means agent crashed/failed
            if (!reviewResult.Success)
            {
                logger.Warning("Review agent exited with code {ExitCode}, skipping refinement", reviewResult.ExitCode);
                onOutputLine?.Invoke($"⚠️ Review agent exited with code {reviewResult.ExitCode} — skipping refinement");
                return new AdversarialReviewResult
                {
                    ReviewExecuted = true,
                    RefinementTriggered = false,
                    ReviewAgentResult = reviewResult
                };
            }

            // 3. Read and parse findings
            if (!File.Exists(absoluteReviewPath))
            {
                logger.Warning("Review agent did not write findings to {Path}, skipping refinement", reviewFilePath);
                onOutputLine?.Invoke("⚠️ Review produced no findings file — skipping refinement");
                return new AdversarialReviewResult
                {
                    ReviewExecuted = true,
                    RefinementTriggered = false,
                    ReviewAgentResult = reviewResult
                };
            }

            var findingsContent = await File.ReadAllTextAsync(absoluteReviewPath, ct);
            var findingsLines = findingsContent.Split('\n');
            var severities = CodeReview.SeverityParser.Parse(findingsLines);

            onOutputLine?.Invoke($"📋 Review complete: {severities.Critical} CRITICAL, " +
                                $"{severities.Warning} WARNING, {severities.Suggestion} SUGGESTION");

            // 4. Conditional refinement — only on CRITICAL or WARNING
            if (severities.Critical == 0 && severities.Warning == 0)
            {
                onOutputLine?.Invoke("✅ No critical/warning findings — skipping refinement");
                return new AdversarialReviewResult
                {
                    ReviewExecuted = true,
                    RefinementTriggered = false,
                    ReviewAgentResult = reviewResult,
                    Severities = severities
                };
            }

            // 5. Dispatch refinement (resume generator session)
            onOutputLine?.Invoke("📝 Refinement triggered — sending findings to generator...");

            // CRITICAL 2: Inner try-catch around refinement to preserve review usage on failure
            try
            {
                var refinementRequest = new AgentRequest
                {
                    Prompt = refinementPrompt,
                    WorkspacePath = workspacePath,
                    Timeout = config.AgentTimeout,
                    UseResume = true,
                    ResumeSessionId = generatorSessionId // Explicitly target generator's session
                };
                var refinementResult = executeAgent is null
                    ? await agentProvider.ExecuteAsync(refinementRequest, ct)
                    : await executeAgent(refinementRequest, AdversarialReviewCall.Refinement, ct);

                // 5a. Check refinement exit code — non-zero means refinement failed
                if (!refinementResult.Success)
                {
                    logger.Warning("Refinement agent exited with code {ExitCode}, keeping original output",
                        refinementResult.ExitCode);
                    onOutputLine?.Invoke($"⚠️ Refinement agent exited with code {refinementResult.ExitCode} — keeping original output");
                    return new AdversarialReviewResult
                    {
                        ReviewExecuted = true,
                        RefinementTriggered = false, // Treat as "not successfully refined"
                        ReviewAgentResult = reviewResult,
                        RefinementAgentResult = refinementResult,
                        Severities = severities
                    };
                }

                onOutputLine?.Invoke("✅ Refinement complete");

                return new AdversarialReviewResult
                {
                    ReviewExecuted = true,
                    RefinementTriggered = true,
                    ReviewAgentResult = reviewResult,
                    RefinementAgentResult = refinementResult,
                    Severities = severities
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warning(ex, "Refinement failed: {Message}", ex.Message);
                onOutputLine?.Invoke($"⚠️ Refinement failed: {ex.Message} — keeping original output");
                return new AdversarialReviewResult
                {
                    ReviewExecuted = true,
                    RefinementTriggered = false,
                    ReviewAgentResult = reviewResult,
                    Severities = severities
                };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex, "Adversarial review failed: {Message}", ex.Message);
            onOutputLine?.Invoke($"⚠️ Review failed: {ex.Message} — proceeding with original output");
            return new AdversarialReviewResult { ReviewExecuted = false };
        }
    }
}
