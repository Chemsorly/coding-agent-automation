namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Result of a work distribution attempt via <see cref="Interfaces.IWorkDistributor"/>.
/// </summary>
/// <param name="Success">Whether the work item was successfully distributed.</param>
/// <param name="WorkItemId">The ID of the created work item, or <c>null</c> if not applicable.</param>
/// <param name="ErrorMessage">Error details when <paramref name="Success"/> is false.</param>
/// <param name="Queued">
/// When <c>true</c>, the work item was queued as Pending (no idle agent available) rather than
/// immediately dispatched to an agent. Callers should NOT swap the issue label to
/// <c>agent:state:in-progress</c> — the label swap happens later when the drain service assigns it.
/// </param>
/// <param name="AlreadyExists">
/// When <c>true</c>, the distribution was rejected because a live WorkItem already exists for
/// this issue (HTTP 409 from <c>POST /api/work-items</c> — partial unique index conflict).
/// Callers must treat this as a skip: do not increment processed/budget counters, do not emit
/// a <c>Dispatched</c> decision, and emit <c>SkippedAlreadyProcessing</c> instead.
/// <see cref="Success"/> is <c>true</c> in this case because no label revert is needed.
/// </param>
/// <param name="Refused">
/// When <c>true</c>, the job names a repository or connection its project may no longer use (HTTP 422, spec 062).
/// <see cref="Success"/> is <c>false</c> and <see cref="ErrorMessage"/> is the text for the user. Callers must not write a
/// label: the tracker the job names may belong to another project now.
/// </param>
public record DistributionResult(
    bool Success,
    string? WorkItemId,
    string? ErrorMessage,
    bool Queued = false,
    bool AlreadyExists = false,
    bool Refused = false);
