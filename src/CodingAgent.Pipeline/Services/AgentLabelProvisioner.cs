using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Creates the agent labels the polled trackers and repositories need (<see cref="AgentLabelNeeds"/>), so a feature that
/// is switched on later, or a new version, brings its labels without a click. Each connection is asked once per process,
/// and again when its needs or the connection change; a failure is tried again after <see cref="RetryAfter"/>.
/// Used by the loop only, which runs one cycle at a time.
/// </summary>
internal sealed class AgentLabelProvisioner(ProviderCacheManager cache, Serilog.ILogger logger, TimeProvider? time = null)
{
    /// <summary>How long a connection whose labels could not be created gets no further request.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The last attempt per connection. The provider is part of it: an edited connection gets a new one.</summary>
    private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    private sealed record Attempt(object Provider, IReadOnlySet<string> Labels, DateTimeOffset? RetryAt);

    /// <param name="polled">The templates of this cycle; only their connections are asked.</param>
    /// <param name="enabled">All enabled templates; together they say what a connection needs.</param>
    public async Task EnsureAsync(
        IReadOnlyList<PipelineJobTemplate> polled, IReadOnlyList<PipelineJobTemplate> enabled,
        IReadOnlyList<PipelineProject> projects, CancellationToken ct)
    {
        var polledIds = polled.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var trackers = polled.Select(t => t.IssueProviderId)
            .Concat(projects.Where(p => p.Enabled && p.TemplateIds.Any(polledIds.Contains)).Select(p => p.EpicIssueProviderId));
        foreach (var id in trackers.OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (cache.IssueProviders.TryGetValue(id, out var tracker))
                await EnsureAsync($"tracker {id}", tracker, AgentLabelNeeds.ForTracker(id, enabled, projects), (l, c) => tracker.EnsureAgentLabelsAsync(l, c), ct);
        }

        foreach (var id in polled.Select(t => t.RepoProviderId).Distinct(StringComparer.Ordinal))
        {
            if (cache.RepoProviders.TryGetValue(id, out var repository))
                await EnsureAsync($"repository {id}", repository, AgentLabelNeeds.ForRepository(id, enabled), (l, c) => repository.EnsureAgentLabelsAsync(l, c), ct);
        }
    }

    private async Task EnsureAsync(
        string connection, object provider, IReadOnlySet<string> labels,
        Func<IReadOnlySet<string>, CancellationToken, Task<bool>> ensure, CancellationToken ct)
    {
        if (labels.Count == 0)
            return;
        if (_attempts.TryGetValue(connection, out var last) && ReferenceEquals(last.Provider, provider)
            && last.Labels.SetEquals(labels) && !(last.RetryAt <= _time.GetUtcNow()))
            return;

        var allExist = false;
        try
        {
            allExist = await ensure(labels, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.Warning(ex, "Agent labels of {Connection} could not be read or created", connection);
        }

        ct.ThrowIfCancellationRequested();
        _attempts[connection] = new Attempt(provider, labels, allExist ? null : _time.GetUtcNow() + RetryAfter);
        if (allExist)
            logger.Information("Agent labels of {Connection} exist: {Labels}", connection, labels);
        else
            logger.Warning("Some agent labels of {Connection} are missing; next attempt in {RetryAfter}", connection, RetryAfter);
    }
}
