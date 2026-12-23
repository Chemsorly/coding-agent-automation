using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Api.Browse;

/// <summary>
/// The issue trackers a URL dependency can point at, for one request: every configured issue provider with an
/// issue-URL prefix, as the dispatch loop has them (DispatchScheduler.Issues). Disposing it disposes the providers
/// it created.
/// </summary>
internal sealed class IssueDependencyRouting : IAsyncDisposable
{
    private readonly Dictionary<string, IIssueProvider> _providers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _prefixes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, bool>> _stateCaches = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a provider for every config in <paramref name="issueConfigs"/> that has an issue-URL prefix, and for every
    /// GitLab tracker, which is asked for its URLs (<see cref="IIssueProvider.OwnsIssueUrlAsync"/>).
    /// </summary>
    public static IssueDependencyRouting Create(IReadOnlyList<ProviderConfig>? issueConfigs, IProviderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var routing = new IssueDependencyRouting();
        foreach (var config in issueConfigs ?? [])
        {
            try
            {
                var prefix = IssueProviderUrlPrefixResolver.Resolve(config);
                if (prefix is null && !string.Equals(config.ProviderType, ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
                    continue;
                routing._providers[config.Id] = factory.CreateIssueProvider(config);
                if (prefix is not null)
                    routing._prefixes[config.Id] = prefix;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "IssueDependencyRouting: issue provider {ProviderId} could not be created; URL dependencies on it stay unresolved", config?.Id);
            }
        }
        return routing;
    }

    /// <summary>The routing for issues of <paramref name="defaultProviderId"/>; state caches are shared for the request.</summary>
    public DependencyRoutingContext For(IIssueProvider defaultProvider, string defaultProviderId)
    {
        ArgumentNullException.ThrowIfNull(defaultProvider);
        ArgumentNullException.ThrowIfNull(defaultProviderId);
        return new()
        {
            DefaultProvider = defaultProvider,
            DefaultProviderId = defaultProviderId,
            AllProviders = _providers,
            ProviderUrlPrefixes = _prefixes,
            StateCaches = _stateCaches,
        };
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (providerId, provider) in _providers)
        {
            try
            {
                await provider.DisposeAsync();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "IssueDependencyRouting: failed to dispose issue provider {ProviderId}", providerId);
            }
        }
    }
}
