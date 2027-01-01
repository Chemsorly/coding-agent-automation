using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Leaves out the text of issues a run reads for context when somebody outside the repository wrote it and no person
/// accepted it as it is now (<see cref="IssueAcceptance"/>). The number, the state and the labels stay. A platform or a
/// tracker that cannot tell counts as not accepted: context is never needed to do the work.
/// </summary>
public static class OutsideText
{
    /// <summary>Stands in for a text that was left out.</summary>
    public const string LeftOut = "(Text left out: somebody outside the repository wrote it, and no person has approved it.)";

    /// <summary>Stands in for a title that was left out.</summary>
    public const string TitleLeftOut = "(title left out: written outside the repository, not approved)";

    /// <summary>Whether a run may read the issue's text. Asks the tracker only for an issue that may be accepted.</summary>
    public static async Task<bool> MayBeReadAsync(IIssueProvider tracker, IssueDetail issue, Serilog.ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return await MayBeReadAsync(tracker, issue.IsAuthorVerified, issue.Labels, issue.Url, logger, ct);
    }

    /// <summary>The issue, without its text when a run may not read it.</summary>
    public static async Task<IssueDetail> FilterAsync(IIssueProvider tracker, IssueDetail issue, Serilog.ILogger logger, CancellationToken ct)
    {
        if (await MayBeReadAsync(tracker, issue, logger, ct))
            return issue;

        return new IssueDetail
        {
            Identifier = issue.Identifier,
            Title = TitleLeftOut,
            Description = LeftOut,
            Labels = issue.Labels,
            Url = issue.Url,
            CreatedAt = issue.CreatedAt,
            IsAuthorVerified = false
        };
    }

    /// <summary>The listing, without the texts a run may not read.</summary>
    public static async Task<PagedResult<IssueSummary>> FilterAsync(
        IIssueProvider tracker, PagedResult<IssueSummary> page, Serilog.ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Items.All(i => i.IsAuthorVerified))
            return page;

        var items = new List<IssueSummary>(page.Items.Count);
        foreach (var issue in page.Items)
            items.Add(await MayBeReadAsync(tracker, issue.IsAuthorVerified, issue.Labels, issue.Url, logger, ct) ? issue : WithoutText(issue));
        return new PagedResult<IssueSummary> { Items = items, Page = page.Page, PageSize = page.PageSize, HasMore = page.HasMore };
    }

    /// <summary>The epic, without the titles and descriptions a run may not read.</summary>
    public static async Task<EpicScope> FilterAsync(IIssueProvider tracker, EpicScope epic, Serilog.ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(epic);

        var parts = new List<EpicPart>(epic.Parts.Count);
        foreach (var part in epic.Parts)
        {
            parts.Add(await MayBeReadAsync(tracker, part.IsAuthorVerified, labels: null, part.Url, logger, ct)
                ? part
                : part with { Title = TitleLeftOut, Description = LeftOut });
        }
        return await MayBeReadAsync(tracker, epic.IsAuthorVerified, labels: null, epic.Url, logger, ct)
            ? epic with { Parts = parts }
            : epic with { Title = TitleLeftOut, Parts = parts };
    }

    private static IssueSummary WithoutText(IssueSummary issue) => new()
    {
        Identifier = issue.Identifier,
        Title = TitleLeftOut,
        Description = LeftOut,
        Labels = issue.Labels,
        LabelColors = issue.LabelColors,
        CreatedAt = issue.CreatedAt,
        Url = issue.Url,
        ClosedAt = issue.ClosedAt,
        CloseReason = issue.CloseReason,
        IsAuthorVerified = false
    };

    /// <param name="labels">
    /// The issue's labels, or null when they are not known. Work on an accepted issue always leaves an agent label on it,
    /// so an issue without one needs no request.
    /// </param>
    private static async Task<bool> MayBeReadAsync(
        IIssueProvider tracker, bool isAuthorVerified, IReadOnlyList<string>? labels, string? url, Serilog.ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(logger);

        if (isAuthorVerified)
            return true;
        if (string.IsNullOrEmpty(url) || labels?.Any(AgentLabels.All.Contains) == false)
            return false;
        try
        {
            return await tracker.GetAcceptanceByUrlAsync(url, ct) is { } acceptance && acceptance.Refusal() is null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.Warning(ex, "The approval of {IssueUrl} could not be read; its text is left out", url);
            return false;
        }
    }
}
