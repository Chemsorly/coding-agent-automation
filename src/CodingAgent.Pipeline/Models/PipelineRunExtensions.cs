using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Models;

public static class PipelineRunExtensions
{
    /// <summary>
    /// Returns <see langword="true"/> when this run is a consolidation run.
    /// </summary>
    /// <remarks>
    /// The sentinel <see cref="ConsolidationConstants.ProviderConfigId"/> on
    /// <see cref="PipelineRun.IssueProviderConfigId"/> is authoritative —
    /// NOT <see cref="PipelineRun.RunType"/>. A run may have
    /// <c>RunType == Consolidation</c> yet lack the sentinel if it was created
    /// outside the normal factory path. Use <see cref="IsConsolidation"/> at
    /// all call sites instead of repeating the sentinel comparison.
    /// </remarks>
    // NOTE: The scope query `git grep -nE '[=!]= *ConsolidationConstants\.ProviderConfigId' -- src`
    // intentionally matches this line — it is the single authoritative implementation of the sentinel
    // comparison. All other call sites use IsConsolidation() instead of repeating the raw comparison.
    // The only additional matches are AgentOrphanRecoveryService.cs and PostgresPipelineRunHistoryService.cs,
    // which compare non-PipelineRun types and cannot use this extension method.
    public static bool IsConsolidation(this PipelineRun run)
        => run.IssueProviderConfigId == ConsolidationConstants.ProviderConfigId;

    /// <summary>
    /// Infers the last pipeline step that was reached before a terminal state.
    /// Used by UI components to determine which step to mark as failed/cancelled.
    /// When the run was seeded from a persisted summary (not a live snapshot), the in-memory
    /// fields (FilesChangedCount, LatestQualityReport, etc.) are all zero/null. In that case
    /// HighWaterMark — populated from <see cref="PipelineRunSummary.LastActiveStep"/> — is used
    /// as the direct authoritative answer rather than a fallback ordinal heuristic.
    /// </summary>
    public static PipelineStep GetLastReachedStep(this PipelineRun run)
    {
        if (!string.IsNullOrEmpty(run.PullRequestUrl)) return PipelineStep.FinalizingPullRequest;
        if (run.HighWaterMark >= PipelineStep.PreparingForPullRequest && run.LatestQualityReport is not null) return PipelineStep.PreparingForPullRequest;
        if (run.LatestQualityReport is not null) return PipelineStep.RunningQualityGates;
        if (run.CodeReviewIterationsCompleted > 0) return PipelineStep.ReviewingCode;
        if (run.FilesChangedCount > 0 || run.ChatHistory.Count > 0) return PipelineStep.GeneratingCode;
        if (run.AnalysisContent is not null) return PipelineStep.PostingAnalysis;
        // When specific data fields are absent (e.g. summary-seeded model), use HighWaterMark as
        // the authoritative last step — it holds the value persisted from PipelineRun.HighWaterMark
        // via PipelineRunSummary.LastActiveStep. Skip terminal and Created (ordinal 0) values.
        // NOTE: [WARNING] For live runs receiving partial hub snapshots, HighWaterMark may lag behind
        // data-field evidence: e.g. BranchName is already set (CreatingBranch reached) but HighWaterMark
        // is still CloningRepository. The pre-diff code refined the step via BranchName/WorkspacePath
        // checks *after* the HighWaterMark heuristic; placing the HighWaterMark block here causes the
        // sidebar to regress to an earlier step on live runs when HighWaterMark hasn't caught up.
        // For summary-seeded (terminal) runs this is correct; for live runs consider keeping the
        // BranchName/WorkspacePath checks before this block as a refinement layer.
        if (run.HighWaterMark is not PipelineStep.Created
            and not PipelineStep.Failed
            and not PipelineStep.Cancelled
            and not PipelineStep.Completed
            and not PipelineStep.ConflictRestart)
            return run.HighWaterMark;
        if (!string.IsNullOrEmpty(run.BranchName)) return PipelineStep.CreatingBranch;
        if (!string.IsNullOrEmpty(run.WorkspacePath)) return PipelineStep.CloningRepository;
        return PipelineStep.Created;
    }

    /// <summary>
    /// The cost this run has reported so far as text (see <see cref="RunUsage.CostText"/>), or null when its
    /// provider reported none. Used in text posted to the repository provider.
    /// </summary>
    public static string? ReportedCostText(this PipelineRun run) =>
        new RunUsage
        {
            Cost = run.TotalCost,
            BillingMode = RunUsage.ResolveBillingMode(run.Metrics.PhaseBreakdown.Values),
        }.CostText();

    /// <summary>
    /// Accumulates token usage and cost from an agent result into the pipeline run totals. The attempts discarded
    /// before it (<see cref="AgentResult.DiscardedAttempts"/>) are booked first, in order, each like a call of its own.
    /// </summary>
    public static void AccumulateTokenUsage(this PipelineRun run, AgentResult? result, string? phase = null)
    {
        if (result is null) return;

        foreach (var discarded in result.DiscardedAttempts)
            BookAttempt(run, discarded, phase);
        BookAttempt(run, result, phase);
    }

    /// <summary>Adds what one attempt used to the run totals and to its phase.</summary>
    private static void BookAttempt(PipelineRun run, AgentResult result, string? phase)
    {
        if (phase is not null && result is { ToolCalls.Count: > 0 } or { UnavailableMcpServers.Count: > 0 })
        {
            run.Metrics.PhaseBreakdown.AddOrUpdate(phase,
                AddToolCalls(new PhaseUsage(0, null), result),
                (_, existing) => AddToolCalls(existing, result));
        }

        if (result.UsageDetails is { RateLimits.Count: > 0 } details)
        {
            foreach (var observation in details.RateLimits)
                run.Metrics.RateLimits[observation.Window] = observation;
        }

        if (result.Usage is null)
        {
            // A provider without token counts (Kiro) can still report how full its context got.
            if (phase is not null && result.UsageDetails is { } contextOnly
                && (contextOnly.PeakContextTokens is not null || contextOnly.ContextWindowTokens is not null))
            {
                run.Metrics.PhaseBreakdown.AddOrUpdate(phase,
                    AddContext(new PhaseUsage(0, null), contextOnly),
                    (_, existing) => AddContext(existing, contextOnly));
            }
            return;
        }
        run.TotalTokens += result.Usage.TotalTokens;
        run.CacheReadTokens += result.Usage.CacheReadTokens;
        run.CacheWriteTokens += result.Usage.CacheWriteTokens;

        if (result.Cost is not null)
            run.TotalCost = (run.TotalCost ?? 0m) + result.Cost.Value;

        if (phase is not null)
        {
            run.Metrics.PhaseBreakdown.AddOrUpdate(UsageKey(run, phase, result.UsageDetails?.BillingMode),
                AddUsage(new PhaseUsage(0, null), result.Usage, result.Cost, result.UsageDetails),
                (_, existing) => AddUsage(existing, result.Usage, result.Cost, result.UsageDetails));
        }
    }

    /// <summary>
    /// Accumulates token usage from a <see cref="TokenUsage"/> object directly into the pipeline run totals.
    /// Use this overload when only a <see cref="TokenUsage"/> is available (e.g. from
    /// <see cref="CodingAgent.Pipeline.Services.AdversarialReviewResult.ReviewTokenUsage"/>),
    /// rather than a full <see cref="AgentResult"/>.
    /// Cost is not available in this overload — only token counts are accumulated.
    /// </summary>
    public static void AccumulateTokenUsage(this PipelineRun run, TokenUsage? usage, string? phase = null)
    {
        if (usage is null) return;
        run.TotalTokens += usage.TotalTokens;
        run.CacheReadTokens += usage.CacheReadTokens;
        run.CacheWriteTokens += usage.CacheWriteTokens;

        if (phase is not null)
        {
            run.Metrics.PhaseBreakdown.AddOrUpdate(phase,
                AddUsage(new PhaseUsage(0, null), usage, cost: null, details: null),
                (_, existing) => AddUsage(existing, usage, cost: null, details: null));
        }
    }

    /// <summary>The breakdown key of one call: the phase, or its fallback key when the phase's entry was paid another way.</summary>
    private static string UsageKey(PipelineRun run, string phase, string? billingMode) =>
        IsKnownBilling(billingMode)
        && run.Metrics.PhaseBreakdown.TryGetValue(phase, out var entry)
        && IsKnownBilling(entry.BillingMode)
        && entry.BillingMode != billingMode
            ? phase + PhaseUsage.FallbackKeySuffix
            : phase;

    private static bool IsKnownBilling(string? billingMode) =>
        billingMode is AgentBillingModes.Api or AgentBillingModes.Subscription;

    /// <summary>
    /// Returns <paramref name="phase"/> with tool calls and unavailable servers from <paramref name="result"/> merged in.
    /// Tool calls are summed per key; unavailable servers use the newer value on conflict.
    /// </summary>
    private static PhaseUsage AddToolCalls(PhaseUsage phase, AgentResult result)
    {
        IReadOnlyDictionary<string, McpCallCounts>? mergedCalls = null;
        if (result.ToolCalls is { Count: > 0 })
        {
            var calls = phase.ToolCalls is { Count: > 0 }
                ? new Dictionary<string, McpCallCounts>(phase.ToolCalls)
                : new Dictionary<string, McpCallCounts>();
            foreach (var (key, incoming) in result.ToolCalls)
            {
                calls[key] = calls.TryGetValue(key, out var existing)
                    ? existing.Add(incoming)
                    : incoming;
            }
            mergedCalls = calls;
        }
        else
        {
            mergedCalls = phase.ToolCalls;
        }

        IReadOnlyDictionary<string, string>? mergedServers = null;
        if (result.UnavailableMcpServers is { Count: > 0 })
        {
            var servers = phase.UnavailableMcpServers is { Count: > 0 }
                ? new Dictionary<string, string>(phase.UnavailableMcpServers)
                : new Dictionary<string, string>();
            foreach (var (server, status) in result.UnavailableMcpServers)
                servers[server] = status;
            mergedServers = servers;
        }
        else
        {
            mergedServers = phase.UnavailableMcpServers;
        }

        return phase with { ToolCalls = mergedCalls, UnavailableMcpServers = mergedServers };
    }

    /// <summary>
    /// Returns <paramref name="phase"/> with one invocation's tokens, cost and usage details added.
    /// </summary>
    private static PhaseUsage AddUsage(PhaseUsage phase, TokenUsage usage, decimal? cost, AgentUsageDetails? details) =>
        phase with
        {
            Tokens = phase.Tokens + usage.TotalTokens,
            Cost = phase.Cost is null && cost is null ? null : (phase.Cost ?? 0m) + (cost ?? 0m),
            InputTokens = phase.InputTokens + usage.InputTokens,
            OutputTokens = phase.OutputTokens + usage.OutputTokens,
            ReasoningTokens = phase.ReasoningTokens + usage.ReasoningTokens,
            CacheReadTokens = phase.CacheReadTokens + usage.CacheReadTokens,
            CacheWriteTokens = phase.CacheWriteTokens + usage.CacheWriteTokens,
            Turns = phase.Turns + (details?.Turns ?? 0),
            WebSearchRequests = phase.WebSearchRequests + (details?.WebSearchRequests ?? 0),
            BillingMode = phase.BillingMode ?? details?.BillingMode,
            PeakContextTokens = MaxOrNull(phase.PeakContextTokens, details?.PeakContextTokens),
            ContextWindowTokens = MaxOrNull(phase.ContextWindowTokens, details?.ContextWindowTokens)
        };

    /// <summary>Returns <paramref name="phase"/> with one invocation's context peak and window merged in (maximum, not sum).</summary>
    private static PhaseUsage AddContext(PhaseUsage phase, AgentUsageDetails details) =>
        phase with
        {
            PeakContextTokens = MaxOrNull(phase.PeakContextTokens, details.PeakContextTokens),
            ContextWindowTokens = MaxOrNull(phase.ContextWindowTokens, details.ContextWindowTokens)
        };

    /// <summary>The larger of two optional values; null only when both are null.</summary>
    private static long? MaxOrNull(long? a, long? b) =>
        a is null || b is null ? a ?? b : Math.Max(a.Value, b.Value);

    /// <summary>
    /// Records an agent session (invocation) into the per-phase breakdown.
    /// Updates the session count and elapsed time for the given phase.
    /// </summary>
    /// <param name="run">The pipeline run to update.</param>
    /// <param name="phase">The phase key (e.g. "analysis", "codegen"). Null is a no-op.</param>
    /// <param name="elapsedSeconds">Agent execution duration for this invocation.</param>
    /// <param name="provider">Provider name tag ("kiro", "opencode", etc.).</param>
    /// <param name="model">Model name, or null if unknown.</param>
    /// <param name="billingMode">How the call was paid for, or null if unknown.</param>
    public static void AccumulateAgentSession(this PipelineRun run, string? phase, double elapsedSeconds, string? provider = null, string? model = null, string? billingMode = null)
    {
        if (phase is null) return;

        run.Metrics.PhaseBreakdown.AddOrUpdate(UsageKey(run, phase, billingMode),
            new PhaseUsage(0, null, 1, elapsedSeconds, provider, model),
            (_, existing) => existing with
            {
                SessionCount = existing.SessionCount + 1,
                AgentTimeSeconds = existing.AgentTimeSeconds + elapsedSeconds,
                // Prefer the first non-null provider/model seen; calls paid another way have their own entry (UsageKey).
                Provider = existing.Provider ?? provider,
                Model = existing.Model ?? model
            });
    }
}
