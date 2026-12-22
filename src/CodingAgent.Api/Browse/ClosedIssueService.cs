using System.Collections.Concurrent;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Serilog;

namespace CodingAgent.Api.Browse;

/// <summary>
/// Checks whether the issues of the listed runs are closed in their issue providers. Answers are kept for
/// <see cref="AnswerLifetime"/> per provider and issue; a failed check is not kept: any provider error counts as open
/// rather than throwing, so the UI degrades to listing the runs.
/// </summary>
internal sealed class ClosedIssueService(
    IProviderConfigStore providerConfigs, IProviderFactory providerFactory, TimeProvider? time = null)
{
    /// <summary>
    /// How long an issue's answer is reused. Every open browser tab asks once a minute; that an issue was just closed is
    /// not urgent, and the provider's rate limit is shared with the pipeline.
    /// </summary>
    internal static readonly TimeSpan AnswerLifetime = TimeSpan.FromMinutes(5);

    private readonly record struct IssueKey(string ProviderConfigId, string Identifier);

    private readonly record struct Answer(bool Closed, DateTimeOffset ExpiresAt);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<IssueKey, Answer> _answers = new();

    /// <summary>The RunIds of <paramref name="runs"/> whose issue is closed in its issue provider.</summary>
    public async Task<IReadOnlyList<string>> FindRunsWithClosedIssuesAsync(IReadOnlyList<PipelineRunSummary> runs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runs);

        var candidates = runs
            .Where(r => !string.IsNullOrEmpty(r.IssueProviderConfigId) && !string.IsNullOrEmpty(r.IssueIdentifier.Value))
            .ToList();
        if (candidates.Count == 0)
            return [];

        var issues = candidates.Select(KeyOf).Distinct().ToList();
        var closedByIssue = ReadCachedAnswers(issues);
        var unanswered = issues.Where(i => !closedByIssue.ContainsKey(i)).ToList();
        if (unanswered.Count > 0)
            await AskProvidersAsync(unanswered, closedByIssue, ct);

        return candidates
            .Where(r => closedByIssue.GetValueOrDefault(KeyOf(r)))
            .Select(r => r.RunId)
            .ToList();
    }

    private static IssueKey KeyOf(PipelineRunSummary run) => new(run.IssueProviderConfigId!, run.IssueIdentifier.Value);

    /// <summary>The answers that are still valid; removes the expired ones, so the cache does not grow.</summary>
    private Dictionary<IssueKey, bool> ReadCachedAnswers(IReadOnlyList<IssueKey> issues)
    {
        var now = _time.GetUtcNow();
        foreach (var expired in _answers.Where(a => a.Value.ExpiresAt <= now))
            _answers.TryRemove(expired);

        var cached = new Dictionary<IssueKey, bool>();
        foreach (var issue in issues)
        {
            if (_answers.TryGetValue(issue, out var answer))
                cached[issue] = answer.Closed;
        }
        return cached;
    }

    /// <summary>
    /// Asks the providers about <paramref name="issues"/>, adds each answer to <paramref name="closedByIssue"/> and
    /// keeps it for <see cref="AnswerLifetime"/>.
    /// </summary>
    private async Task AskProvidersAsync(
        IReadOnlyList<IssueKey> issues, Dictionary<IssueKey, bool> closedByIssue, CancellationToken ct)
    {
        Dictionary<string, ProviderConfig> configById;
        try
        {
            var loaded = await providerConfigs.LoadProviderConfigsAsync(ProviderKind.Issue, ct);
            configById = new Dictionary<string, ProviderConfig>(StringComparer.Ordinal);
            if (loaded is not null)
            {
                foreach (var config in loaded)
                {
                    if (config is not null && !string.IsNullOrEmpty(config.Id))
                        configById[config.Id] = config;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warning(ex, "ClosedIssueService: could not load issue provider configs; treating all issues as open");
            return;
        }

        foreach (var group in issues.GroupBy(i => i.ProviderConfigId, StringComparer.Ordinal))
        {
            if (!configById.TryGetValue(group.Key, out var cfg))
                continue;

            foreach (var (issue, closed) in await AskProviderAsync(cfg, group.ToList(), ct))
            {
                closedByIssue[issue] = closed;
                _answers[issue] = new Answer(closed, _time.GetUtcNow() + AnswerLifetime);
            }
        }
    }

    /// <summary>
    /// The answers of one provider. An issue whose check fails has none; a provider that cannot be created or disposed
    /// has none at all.
    /// </summary>
    private async Task<Dictionary<IssueKey, bool>> AskProviderAsync(
        ProviderConfig config, IReadOnlyList<IssueKey> issues, CancellationToken ct)
    {
        try
        {
            var provider = providerFactory.CreateIssueProvider(config);
            if (provider is null)
                throw new InvalidOperationException("Issue provider factory returned null.");

            var answers = new Dictionary<IssueKey, bool>();
            await using (provider)
            {
                foreach (var issue in issues)
                {
                    try
                    {
                        answers[issue] = await provider.IsIssueClosedAsync(new IssueIdentifier(issue.Identifier), ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "ClosedIssueService: issue provider {ProviderId} failed; treating its issues as open", config.Id);
                    }
                }
            }

            return answers;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warning(ex, "ClosedIssueService: issue provider {ProviderId} failed; treating its issues as open", config.Id);
            return [];
        }
    }
}
