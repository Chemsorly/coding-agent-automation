using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Serilog;

namespace CodingAgent.Api.Browse;

/// <summary>
/// Checks whether the issues of the listed runs are closed in their issue providers. A live query, like
/// <see cref="BacklogService"/>: any provider error counts as open rather than throwing, so the UI degrades to
/// listing the runs.
/// </summary>
internal sealed class ClosedIssueService(IProviderConfigStore providerConfigs, IProviderFactory providerFactory)
{
    /// <summary>The RunIds of <paramref name="runs"/> whose issue is closed in its issue provider.</summary>
    public async Task<IReadOnlyList<string>> FindRunsWithClosedIssuesAsync(IReadOnlyList<PipelineRunSummary> runs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runs);

        var candidates = runs
            .Where(r => !string.IsNullOrEmpty(r.IssueProviderConfigId) && !string.IsNullOrEmpty(r.IssueIdentifier.Value))
            .ToList();
        if (candidates.Count == 0)
            return [];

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
            return [];
        }

        var closedRunIds = new List<string>();
        foreach (var group in candidates.GroupBy(r => r.IssueProviderConfigId!, StringComparer.Ordinal))
        {
            if (!configById.TryGetValue(group.Key, out var cfg))
                continue;

            var closedIdentifiers = new HashSet<string>(StringComparer.Ordinal);
            var providerOk = false;
            try
            {
                var provider = providerFactory.CreateIssueProvider(cfg);
                if (provider is null)
                    throw new InvalidOperationException("Issue provider factory returned null.");

                await using (provider)
                {
                    providerOk = true;
                    foreach (var identifier in group.Select(r => r.IssueIdentifier.Value).Distinct(StringComparer.Ordinal))
                    {
                        try
                        {
                            if (await provider.IsIssueClosedAsync(new IssueIdentifier(identifier), ct))
                                closedIdentifiers.Add(identifier);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Log.Warning(ex, "ClosedIssueService: issue provider {ProviderId} failed; treating its issues as open", group.Key);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warning(ex, "ClosedIssueService: issue provider {ProviderId} failed; treating its issues as open", group.Key);
                closedIdentifiers.Clear();
                providerOk = false;
            }

            if (!providerOk)
                continue;

            foreach (var run in group)
            {
                if (closedIdentifiers.Contains(run.IssueIdentifier.Value))
                    closedRunIds.Add(run.RunId);
            }
        }

        return closedRunIds;
    }
}
