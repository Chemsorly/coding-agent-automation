using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Owns the issue and repository provider caches, reconciling them with the needed set
/// of provider IDs each cycle. Disposes evicted providers and creates missing ones via
/// the <see cref="IProviderFactory"/>.
/// </summary>
// TODO: Add direct unit tests for ProviderCacheManager. Currently tested only indirectly
// through integration-level PipelineLoopServiceTests. Direct tests should cover: reconciliation
// lifecycle, eviction on auth error, double-dispose safety, and factory-throw scenarios.
internal sealed class ProviderCacheManager : IAsyncDisposable
{
    private readonly IProviderFactory _providerFactory;
    private readonly Serilog.ILogger _logger;

    /// <summary>Provider cache keyed by IssueProviderId. Reused across cycles.</summary>
    // TODO: Mutable dictionaries exposed via internal properties. Both TemplatePoller and
    // DispatchScheduler read directly while ReconcileCacheAsync mutates them. Safe today
    // (single-threaded loop) but fragile if concurrency is introduced. Consider exposing
    // IReadOnlyDictionary<> or TryGetProvider() accessors instead.
    internal Dictionary<string, IIssueProvider> IssueProviders { get; } = new();

    /// <summary>
    /// Issue-URL prefix per cached issue provider, used to route cross-tracker URL dependencies.
    /// Holds an entry only for providers that point at the public github.com or gitlab.com host;
    /// always a subset of the IDs in <see cref="IssueProviders"/>.
    /// </summary>
    internal Dictionary<string, string> IssueProviderUrlPrefixes { get; } = new(StringComparer.Ordinal);

    /// <summary>Repository provider cache keyed by RepoProviderId. Reused across cycles.</summary>
    internal Dictionary<string, IRepositoryProvider> RepoProviders { get; } = new();

    // The connection each cached provider was created from, to notice an edited one.
    private readonly Dictionary<string, ProviderConfig> _issueProviderSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProviderConfig> _repoProviderSources = new(StringComparer.Ordinal);

    internal ProviderCacheManager(IProviderFactory providerFactory, Serilog.ILogger logger)
    {
        _providerFactory = providerFactory;
        _logger = logger;
    }

    /// <summary>
    /// Reconciles the issue provider cache with the needed set of IssueProviderIds, then rebuilds
    /// the URL-prefix map from the configs of the providers still cached.
    /// </summary>
    internal async Task ReconcileIssueProvidersAsync(
        HashSet<string> neededIssueProviderIds,
        IReadOnlyList<ProviderConfig> issueProviderConfigs,
        CancellationToken ct)
    {
        await ReconcileCacheAsync(IssueProviders, _issueProviderSources, neededIssueProviderIds, issueProviderConfigs,
            _providerFactory.CreateIssueProvider, "issue", ct);

        RebuildIssueProviderUrlPrefixes(issueProviderConfigs);
    }

    /// <summary>
    /// Rebuilds the URL-prefix map so it matches the current provider cache exactly: providers
    /// evicted as stale, never created, or no longer configured lose their entry; a changed config
    /// refreshes the prefix.
    /// </summary>
    private void RebuildIssueProviderUrlPrefixes(IReadOnlyList<ProviderConfig> issueProviderConfigs)
    {
        IssueProviderUrlPrefixes.Clear();

        foreach (var providerId in IssueProviders.Keys)
        {
            var config = issueProviderConfigs.TryGetProviderConfig(providerId);
            if (config is not null && IssueProviderUrlPrefixResolver.Resolve(config) is { } prefix)
                IssueProviderUrlPrefixes[providerId] = prefix;
        }
    }

    /// <summary>
    /// Reconciles the repository provider cache with the needed set of RepoProviderIds.
    /// </summary>
    internal Task ReconcileRepoProvidersAsync(
        HashSet<string> neededRepoProviderIds,
        IReadOnlyList<ProviderConfig> repoProviderConfigs,
        CancellationToken ct)
        => ReconcileCacheAsync(RepoProviders, _repoProviderSources, neededRepoProviderIds, repoProviderConfigs,
            _providerFactory.CreateRepositoryProvider, "repo", ct);

    /// <summary>
    /// Evicts a provider from the cache due to an auth error. Disposes and removes it
    /// so the next cycle recreates a fresh instance.
    /// </summary>
    internal async Task EvictOnAuthErrorAsync(string issueProviderId)
    {
        if (IssueProviders.TryGetValue(issueProviderId, out var provider))
        {
            try { await provider.DisposeAsync(); }
            catch (Exception ex) { _logger.Warning(ex, "Failed to dispose provider {ProviderId} after auth error", issueProviderId); }
            IssueProviders.Remove(issueProviderId);
            IssueProviderUrlPrefixes.Remove(issueProviderId);
        }
    }

    /// <summary>
    /// Disposes all cached providers (both issue and repo).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var kvp in IssueProviders)
        {
            try { await kvp.Value.DisposeAsync(); }
            catch (Exception ex) { _logger.Warning(ex, "Failed to dispose cached provider {ProviderId}", kvp.Key); }
        }
        IssueProviders.Clear();
        IssueProviderUrlPrefixes.Clear();

        foreach (var kvp in RepoProviders)
        {
            try { await kvp.Value.DisposeAsync(); }
            catch (Exception ex) { _logger.Warning(ex, "Failed to dispose cached repo provider {ProviderId}", kvp.Key); }
        }
        RepoProviders.Clear();
    }

    /// <summary>
    /// Generic cache reconciliation: evicts entries that are no longer needed or whose connection was edited
    /// (disposes before removing), creates missing entries via the factory delegate.
    /// </summary>
    private async Task ReconcileCacheAsync<TProvider>(
        Dictionary<string, TProvider> cache,
        Dictionary<string, ProviderConfig> sources,
        HashSet<string> neededIds,
        IReadOnlyList<ProviderConfig> providerConfigs,
        Func<ProviderConfig, TProvider> factory,
        string providerKindLabel,
        CancellationToken ct) where TProvider : IAsyncDisposable
    {
        var unchangedIds = neededIds.Where(id => !HasChanged(id, sources, providerConfigs)).ToHashSet();
        await EvictStaleProvidersAsync(cache, unchangedIds, providerKindLabel);
        await CreateMissingProvidersAsync(cache, sources, neededIds, providerConfigs, factory, providerKindLabel, ct);
    }

    /// <summary>
    /// Whether the connection was edited after its provider was created. A provider without a known source, or whose
    /// connection is gone, counts as unchanged.
    /// </summary>
    private static bool HasChanged(
        string id, Dictionary<string, ProviderConfig> sources, IReadOnlyList<ProviderConfig> providerConfigs) =>
        sources.TryGetValue(id, out var source)
        && providerConfigs.TryGetProviderConfig(id) is { } current
        && !HasSameSettings(source, current);

    private static bool HasSameSettings(ProviderConfig a, ProviderConfig b) =>
        string.Equals(a.ProviderType, b.ProviderType, StringComparison.OrdinalIgnoreCase)
        && a.Settings.Count == b.Settings.Count
        && a.Settings.All(s => b.Settings.TryGetValue(s.Key, out var value) && string.Equals(value, s.Value, StringComparison.Ordinal));

    /// <summary>
    /// Disposes and removes all cache entries whose IDs are not in <paramref name="neededIds"/> (no longer needed, or
    /// edited).
    /// </summary>
    private async Task EvictStaleProvidersAsync<TProvider>(
        Dictionary<string, TProvider> cache,
        HashSet<string> neededIds,
        string providerKindLabel) where TProvider : IAsyncDisposable
    {
        var staleKeys = cache.Keys.Where(k => !neededIds.Contains(k)).ToList();
        foreach (var key in staleKeys)
        {
            if (cache.TryGetValue(key, out var provider))
            {
                try { await provider.DisposeAsync(); }
                catch (Exception ex) { _logger.Warning(ex, "Failed to dispose cached {Kind} provider {ProviderId}", providerKindLabel, key); }
                cache.Remove(key);
            }
        }
    }

    /// <summary>Creates providers for all needed IDs not already in the cache.</summary>
    private Task CreateMissingProvidersAsync<TProvider>(
        Dictionary<string, TProvider> cache,
        Dictionary<string, ProviderConfig> sources,
        HashSet<string> neededIds,
        IReadOnlyList<ProviderConfig> providerConfigs,
        Func<ProviderConfig, TProvider> factory,
        string providerKindLabel,
        CancellationToken ct) where TProvider : IAsyncDisposable
    {
        foreach (var neededId in neededIds)
        {
            ct.ThrowIfCancellationRequested();

            if (!cache.ContainsKey(neededId))
            {
                var config = providerConfigs.TryGetProviderConfig(neededId);
                if (config is not null)
                {
                    try
                    {
                        cache[neededId] = factory(config);
                        sources[neededId] = config;
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(ex, "Failed to create {Kind} provider for {ProviderId}", providerKindLabel, neededId);
                    }
                }
            }
        }

        return Task.CompletedTask;
    }
}
