using System.Collections.Concurrent;
using System.Globalization;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Resilience;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Dispatch;

/// <summary>What <see cref="QueueLabelGuard.CheckAsync"/> decided for a queued item that is about to start.</summary>
internal enum QueueLabelVerdict
{
    /// <summary>The item starts: its queue label is still there, or there is nothing to check.</summary>
    Start,

    /// <summary>The label could not be read: the item stays Pending.</summary>
    Wait,

    /// <summary>The label is gone: the item was cancelled and left the queue.</summary>
    Removed,

    /// <summary>The item left Pending while its label was read.</summary>
    NotPending,
}

/// <summary>The verdict, with the hold text of <see cref="QueueLabelVerdict.Wait"/>.</summary>
internal sealed record QueueLabelResult(QueueLabelVerdict Verdict, string? HoldText = null);

/// <summary>
/// The label reads that are paused at this moment: every item of <paramref name="Trackers"/> (provider config ids) and
/// the single <paramref name="WorkItems"/>.
/// </summary>
internal sealed record QueueLabelPauses(IReadOnlyList<string> Trackers, IReadOnlyList<Guid> WorkItems);

/// <summary>
/// Right before a queued item starts: is the label that queued it still on its issue or pull request? A person who takes
/// the label off withdraws the work, so the item leaves the queue instead of starting. This closes the gap between the
/// label's removal and the loop's next queue sweep, and holds when the sweep is off.
///
/// <para>
/// Only work the polling loop queued is checked: manual work never needed the label. The check costs one tracker request
/// per actual start. After a failed read, <see cref="WaitText"/> answers for the tracker's other items without a request
/// until the pause is over, so a broken tracker gets one request a minute however many items wait for it. The pauses live
/// in this process only: a restart, or a second API replica, costs one more request.
/// </para>
/// </summary>
internal sealed class QueueLabelGuard(
    IProviderConfigStore configs,
    IProviderFactory providers,
    WorkItemStatusTransitionService transitions,
    TimeProvider time,
    Serilog.ILogger logger)
{
    /// <summary>
    /// The longest one label read may take. It runs inside the agent start lock, which chats wait for too (60 s at most),
    /// and inside one attempt of the Scheduler's dispatch call (10 s). A rate limit ends here as well: the provider waits
    /// for its reset.
    /// </summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a tracker that could not be read gets no further request.</summary>
    internal static readonly TimeSpan TrackerPause = TimeSpan.FromMinutes(1);

    /// <summary>How long an item whose issue the tracker does not find gets no further request.</summary>
    internal static readonly TimeSpan MissingIssuePause = TimeSpan.FromMinutes(10);

    private static readonly QueueLabelResult Start = new(QueueLabelVerdict.Start);

    private readonly Serilog.ILogger _log = logger.ForContext<QueueLabelGuard>();

    /// <summary>The running pauses, by tracker (its provider config id) or by work item id.</summary>
    private readonly ConcurrentDictionary<string, Pause> _pauses = new(StringComparer.Ordinal);

    private sealed record Pause(DateTimeOffset Until, string HoldText);

    /// <summary>
    /// The hold text while the item's tracker, or its issue, could not be read a moment ago; null when the item may be
    /// tried. Asks no tracker.
    /// </summary>
    public string? WaitText(Guid id, JobDistributionRequest request) =>
        ExpectedLabel(request) is null ? null : PauseText(TrackerOf(request)) ?? PauseText(id.ToString());

    /// <summary>
    /// What is paused now; null when nothing is. The pending query puts the held items of a pause last, so they do not
    /// fill the dispatch window while no request may be made for them. When the pause ends they are back in their turn.
    /// </summary>
    public QueueLabelPauses? Paused()
    {
        var now = time.GetUtcNow();
        var keys = _pauses.Where(p => p.Value.Until > now).Select(p => p.Key).ToList();
        // A key is either; an id that is none of the two matches nothing.
        return keys.Count == 0
            ? null
            : new QueueLabelPauses(keys, keys.Where(k => Guid.TryParse(k, out _)).Select(Guid.Parse).ToList());
    }

    /// <summary>
    /// Reads the labels and decides. On <see cref="QueueLabelVerdict.Removed"/> the item is already cancelled. The caller
    /// holds the agent start lock.
    /// </summary>
    public async Task<QueueLabelResult> CheckAsync(Guid id, JobDistributionRequest request, CancellationToken ct)
    {
        if (ExpectedLabel(request) is not { } label)
            return Start;

        string? withdrawn;
        try
        {
            withdrawn = await WhyWithdrawnAsync(request, label, ct);
        }
        catch (NotSupportedException ex)
        {
            // This provider can never answer, so waiting would never end.
            _log.Warning(ex, "Queue label of work item {WorkItemId} cannot be checked on {ProviderConfigId}; the item starts unchecked",
                id, TrackerOf(request));
            return Start;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Includes the read timeout, which surfaces as a cancellation while ct is not cancelled.
            return Wait(id, request, ex);
        }

        if (withdrawn is null)
            return Start;
        if (!await transitions.CancelQueuedAsync(id, withdrawn, ct))
            return new QueueLabelResult(QueueLabelVerdict.NotPending);

        _log.Information("Removed work item {WorkItemId} ({IssueIdentifier}) from the queue: {Reason}",
            id, LogSanitizer.SanitizeForLog(request.IssueIdentifier.Value), withdrawn);
        return new QueueLabelResult(QueueLabelVerdict.Removed);
    }

    /// <summary>The label that queued the item; null when a person or a consolidation queued it.</summary>
    private static string? ExpectedLabel(JobDistributionRequest request) =>
        InitiatedByConstants.IsLoop(request.InitiatedBy) ? QueueLabels.For(request.RunType, request.IsEpicCheck) : null;

    /// <summary>A review's or rework's labels live on its pull request in the repository, all others on the issue in the tracker.</summary>
    private static bool IsOnPullRequest(JobDistributionRequest request) => request.RunType.IsPullRequestRun();

    private static string TrackerOf(JobDistributionRequest request) =>
        IsOnPullRequest(request) ? request.RepoProviderConfigId : request.IssueProviderConfigId;

    private async Task<string?> WhyWithdrawnAsync(JobDistributionRequest request, string label, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        // WaitAsync as well: a provider's blocking call does not stop on the token.
        var labels = await ReadLabelsAsync(request, limit.Token).WaitAsync(limit.Token);
        if (labels is null)
            return "The pull request was closed before the run started";

        // agent:state:in-progress starts too: a provider failure queues the work again before it swaps that label back, and the
        // swap is best effort. An issue has one live item at most, so this item is the reason for the label.
        return labels.Contains(label, StringComparer.OrdinalIgnoreCase)
            || labels.Contains(AgentLabels.InProgress, StringComparer.OrdinalIgnoreCase)
                ? null
                : $"{label} was removed before the run started";
    }

    /// <summary>The labels of the issue or the open pull request; null when the pull request is not open any more.</summary>
    private async Task<IReadOnlyList<string>?> ReadLabelsAsync(JobDistributionRequest request, CancellationToken ct)
    {
        if (IsOnPullRequest(request))
        {
            await using var repository = providers.CreateRepositoryProvider(await ConfigAsync(request, ProviderKind.Repository, ct));
            var number = int.Parse(request.IssueIdentifier.Value, CultureInfo.InvariantCulture);
            return (await repository.GetOpenPullRequestAsync(number, ct))?.Labels;
        }

        await using var tracker = providers.CreateIssueProvider(await ConfigAsync(request, ProviderKind.Issue, ct));
        return (await tracker.GetIssueAsync(request.IssueIdentifier, ct)).Labels;
    }

    private async Task<ProviderConfig> ConfigAsync(JobDistributionRequest request, ProviderKind kind, CancellationToken ct) =>
        await configs.GetProviderConfigByIdAsync(TrackerOf(request), kind, ct)
            ?? throw new InvalidOperationException($"{kind} provider config '{TrackerOf(request)}' does not exist");

    /// <summary>Pauses the tracker, or only the item when the tracker answered that the issue does not exist.</summary>
    private QueueLabelResult Wait(Guid id, JobDistributionRequest request, Exception ex)
    {
        var (key, duration, text) = ProviderReadErrorClassifier.IsItemMissing(ex)
            ? (id.ToString(), MissingIssuePause, HoldTexts.IssueNotFound)
            : (TrackerOf(request), TrackerPause, HoldTexts.TrackerUnavailable);
        var now = time.GetUtcNow();
        foreach (var ended in _pauses.Where(p => p.Value.Until <= now))
            _pauses.TryRemove(ended);
        _pauses[key] = new Pause(now + duration, text);

        _log.Warning(ex, "Queue label of work item {WorkItemId} ({IssueIdentifier}) cannot be read from {ProviderConfigId}; it waits, next request after {Pause}",
            id, LogSanitizer.SanitizeForLog(request.IssueIdentifier.Value), TrackerOf(request), duration);
        return new QueueLabelResult(QueueLabelVerdict.Wait, text);
    }

    private string? PauseText(string key) =>
        _pauses.TryGetValue(key, out var pause) && pause.Until > time.GetUtcNow() ? pause.HoldText : null;
}
