namespace CodingAgent.Pipeline.Models;

/// <summary>
/// When a person last accepted an issue for work, and when its title or description last changed. A run on an issue by
/// an author outside the repository reads the issue only as the person who accepted it saw it.
/// </summary>
/// <param name="AcceptedAt">
/// When a person last put a label on the issue that starts work (<see cref="StartLabels"/>). A label set by a bot
/// account, the pipeline's own included, or by the issue's author does not count. Null when there is none.
/// </param>
/// <param name="ChangedAt">When the title or the description was last edited; null when they never were.</param>
public sealed record IssueAcceptance(DateTimeOffset? AcceptedAt, DateTimeOffset? ChangedAt)
{
    /// <summary>The labels with which a person starts or approves work on an issue.</summary>
    public static readonly IReadOnlySet<string> StartLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        AgentLabels.Next, AgentLabels.Epic, AgentLabels.EpicApproved, AgentLabels.EpicInProgress, AgentLabels.Triage
    };

    /// <summary>
    /// Why a run may not read the issue's text, or null when it may. <paramref name="alsoAcceptedAt"/> is when a person
    /// queued the work in the app, which accepts the issue like a label does.
    /// </summary>
    public string? Refusal(DateTimeOffset? alsoAcceptedAt = null)
    {
        if (Latest(AcceptedAt, alsoAcceptedAt) is not { } accepted)
            return "The issue's author is not on the repository, and no person has approved the issue yet. Read it, then set the label again";

        return ChangedAt >= accepted
            ? "The issue's author is not on the repository, and the issue was edited after it was approved. Read it again, then set the label again"
            : null;
    }

    /// <summary>
    /// Whether <paramref name="comment"/> was there, as it is now, when a person accepted the issue. Only asked for a
    /// comment by an author outside the repository.
    /// </summary>
    public bool Covers(IssueComment comment, DateTimeOffset? alsoAcceptedAt = null)
    {
        ArgumentNullException.ThrowIfNull(comment);
        var written = comment.UpdatedAt > comment.CreatedAt ? comment.UpdatedAt.Value : comment.CreatedAt;
        return new DateTimeOffset(DateTime.SpecifyKind(written, DateTimeKind.Utc)) < Latest(AcceptedAt, alsoAcceptedAt);
    }

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b : a;
}

/// <summary>A person has to approve the issue again before a run may read it. The message says why.</summary>
public sealed class IssueNotAcceptedException(string message) : Exception(message);
