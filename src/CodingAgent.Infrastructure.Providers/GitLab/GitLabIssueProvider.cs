using System.Globalization;
using System.Net;
using NGitLab;
using NGitLab.Models;
using Serilog;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using PipelineIssueComment = CodingAgent.Pipeline.Models.IssueComment;

namespace CodingAgent.Infrastructure.GitLab;

/// <summary>
/// GitLab implementation of <see cref="IIssueProvider"/> using the NGitLab library.
/// Maps GitLab issue operations (CRUD, labels, comments) to the pipeline's provider interface.
/// Uses IID-based addressing (project-scoped identifiers) for all issue operations.
/// </summary>
public class GitLabIssueProvider : GitLabProviderBase, IIssueProvider
{
    public IssueProviderType ProviderType => IssueProviderType.GitLab;

    /// <summary>
    /// Creates a provider with a static access token.
    /// </summary>
    public GitLabIssueProvider(string apiUrl, string accessToken, int projectId)
        : base(apiUrl, accessToken, projectId) { }

    /// <summary>
    /// Creates a provider with a dynamic token provider delegate (for OrchestratorProxy token refresh).
    /// </summary>
    public GitLabIssueProvider(string apiUrl, Func<CancellationToken, Task<string>> tokenProvider, int projectId)
        : base(apiUrl, tokenProvider, projectId) { }

    /// <summary>
    /// Internal constructor for testing with a mock IGitLabClient.
    /// </summary>
    internal GitLabIssueProvider(IGitLabClient client, int projectId)
        : base(client, projectId) { }

    /// <inheritdoc />
    public async Task<IssueDetail> GetIssueAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var iid = ParseIdentifier(identifier);

        try
        {
            var issue = await ExecuteWithResilienceAsync(
                client => client.Issues.GetAsync(ProjectId, iid, ct),
                "GetIssue", ct);

            return MapToIssueDetail(issue, await new AuthorVerifier(this).VerifyAsync(issue.Author?.Id, ct));
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            Log.Warning(ex, "Issue with identifier '{Identifier}' not found in project {ProjectId}", identifier, ProjectId);
            throw new InvalidOperationException(
                $"Issue with identifier '{identifier}' was not found in project {ProjectId}.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<PagedResult<IssueSummary>> ListOpenIssuesAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, CancellationToken ct)
    {
        SharedPrOperations.ValidatePaginationArgs(page, pageSize);

        var client = await GetClientAsync(ct);
        var query = new IssueQuery
        {
            State = IssueState.opened,
            PerPage = pageSize,
            Labels = labels is { Count: > 0 } ? string.Join(",", labels) : null
        };

        return await EnumerateIssuesAsync(client, query, page, pageSize, ct);
    }

    /// <inheritdoc />
    public Task<PagedResult<IssueSummary>> ListOpenIssuesAsync(int page, int pageSize, CancellationToken ct)
        => ListOpenIssuesAsync(page, pageSize, labels: null, ct);

    /// <inheritdoc />
    public Task<PagedResult<IssueSummary>> ListClosedIssuesAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since, CancellationToken ct)
        => ListClosedIssuesAsync(page, pageSize, labels, since, lookUpAuthors: true, ct);

    /// <inheritdoc />
    public async Task<PagedResult<IssueSummary>> ListClosedIssuesAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since, bool lookUpAuthors, CancellationToken ct)
    {
        SharedPrOperations.ValidatePaginationArgs(page, pageSize);

        var client = await GetClientAsync(ct);
        var query = new IssueQuery
        {
            State = IssueState.closed,
            PerPage = pageSize,
            Labels = labels is { Count: > 0 } ? string.Join(",", labels) : null,
            UpdatedAfter = since?.ToUniversalTime(),
            OrderBy = "updated_at",
            Sort = "desc"
        };

        return await EnumerateIssuesAsync(client, query, page, pageSize, ct, lookUpAuthors);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PipelineIssueComment>> ListCommentsAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var iid = ParseIdentifier(identifier);

        var notes = await ExecuteWithResilienceAsync(
            client =>
            {
                var noteClient = client.GetProjectIssueNoteClient(ProjectId);
                return Task.Run(() => noteClient.ForIssue(iid).ToList(), ct);
            },
            "ListComments", ct);

        var verifier = new AuthorVerifier(this);
        var result = new List<PipelineIssueComment>(notes.Count);
        foreach (var n in notes)
        {
            result.Add(new PipelineIssueComment
            {
                Id = n.NoteId.ToString(),
                Body = n.Body ?? string.Empty,
                Author = n.Author?.Username ?? string.Empty,
                CreatedAt = n.CreatedAt.ToUniversalTime(),
                IsVerified = await verifier.VerifyAsync(n.Author?.Id, ct)
            });
        }

        return result.AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<string?> PostCommentAsync(IssueIdentifier identifier, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        ArgumentNullException.ThrowIfNull(body);
        var iid = ParseIdentifier(identifier);

        try
        {
            var note = await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var noteClient = client.GetProjectIssueNoteClient(ProjectId);
                    return Task.Run(() => noteClient.Create(new ProjectIssueNoteCreate { IssueId = iid, Body = body }), ct);
                },
                "PostComment", ct);

            // Construct the note URL from instance base + project path + issue IID + note ID
            if (note is not null && PathWithNamespace is not null)
                return $"{ApiUrl.TrimEnd('/')}/{PathWithNamespace}/-/issues/{iid}#note_{note.NoteId}";
            return null;
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            Log.Warning(ex, "Issue with identifier '{Identifier}' not found in project {ProjectId}", identifier, ProjectId);
            throw new InvalidOperationException(
                $"Issue with identifier '{identifier}' was not found in project {ProjectId}.", ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Edits only a note of this issue that the token's own user wrote: the note is read through the issue first, so
    /// a note of another issue is not found, and a note of another author is refused. A maintainer's note keeps its
    /// author when edited, so editing it would make the new text read as that person's.
    /// </remarks>
    public async Task UpdateCommentAsync(IssueIdentifier issueIdentifier, long commentId, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(issueIdentifier.Value);
        ArgumentNullException.ThrowIfNull(body);
        var iid = ParseIdentifier(issueIdentifier);

        await EnsureOwnNoteOnIssueAsync(iid, commentId, issueIdentifier, ct);

        try
        {
            await ExecuteWriteWithResilienceAsync(
                client =>
                {
                    var noteClient = client.GetProjectIssueNoteClient(ProjectId);
                    return Task.Run(() => noteClient.Edit(new ProjectIssueNoteEdit { NoteId = commentId, IssueId = iid, Body = body }), ct);
                },
                "UpdateComment", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Could be either issue not found or note not found
            var message = ex.Message?.Contains("note", StringComparison.OrdinalIgnoreCase) == true
                ? $"Comment '{commentId}' was not found on issue '{issueIdentifier}' in project {ProjectId}."
                : $"Issue with identifier '{issueIdentifier}' was not found in project {ProjectId}.";
            Log.Error(ex, "Failed to update comment on issue '{Identifier}' in project {ProjectId}: {Message}", issueIdentifier, ProjectId, message);
            throw new InvalidOperationException(message, ex);
        }
    }

    /// <summary>
    /// Throws unless note <paramref name="noteId"/> belongs to issue <paramref name="iid"/> and was written by the
    /// token's own user.
    /// </summary>
    private async Task EnsureOwnNoteOnIssueAsync(long iid, long noteId, IssueIdentifier issueIdentifier, CancellationToken ct)
    {
        ProjectIssueNote? note;
        try
        {
            // GET /projects/:id/issues/:iid/notes/:note_id: a note of another issue answers 404.
            note = await ExecuteWithResilienceAsync(
                client =>
                {
                    var noteClient = client.GetProjectIssueNoteClient(ProjectId);
                    return Task.Run(() => noteClient.Get(iid, noteId), ct);
                },
                "GetComment", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"Comment '{noteId}' was not found on issue '{issueIdentifier}' in project {ProjectId}.", ex);
        }

        if (note is null)
            throw new InvalidOperationException($"Comment '{noteId}' was not found on issue '{issueIdentifier}' in project {ProjectId}.");

        var ownUser = await ExecuteWithResilienceAsync(client => client.Users.GetCurrentUserAsync(ct), "GetCurrentUser", ct);
        if (note.Author is null || note.Author.Id != ownUser.Id)
        {
            Log.Warning("Refused to update comment {CommentId} on issue '{Identifier}' in project {ProjectId}: another account wrote it",
                noteId, issueIdentifier, ProjectId);
            throw new InvalidOperationException(
                $"Comment '{noteId}' on issue '{issueIdentifier}' was not written by this pipeline's account; only its own comments may be updated.");
        }
    }

    /// <inheritdoc />
    public async Task AddLabelsAsync(IssueIdentifier identifier, IReadOnlyList<string> labels, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        ArgumentNullException.ThrowIfNull(labels);
        var iid = ParseIdentifier(identifier);

        // Ensure project-level labels exist before adding to issue
        await EnsureProjectLabelsExistAsync(labels, ct);

        // Get current issue labels and merge with new ones
        var issue = await ExecuteWithResilienceAsync(
            client => client.Issues.GetAsync(ProjectId, iid, ct),
            "GetIssueForLabels", ct);

        var currentLabels = issue.Labels ?? [];
        var mergedLabels = currentLabels.Union(labels, StringComparer.OrdinalIgnoreCase).ToArray();

        await ExecuteWriteWithResilienceAsync(
            client => client.Issues.EditAsync(new IssueEdit
            {
                ProjectId = ProjectId,
                IssueId = iid,
                Labels = string.Join(",", mergedLabels)
            }, ct),
            "AddLabels", ct);
    }

    /// <inheritdoc />
    public async Task RemoveLabelAsync(IssueIdentifier identifier, string label, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        ArgumentNullException.ThrowIfNull(label);
        var iid = ParseIdentifier(identifier);

        try
        {
            var issue = await ExecuteWithResilienceAsync(
                client => client.Issues.GetAsync(ProjectId, iid, ct),
                "GetIssueForRemoveLabel", ct);

            var currentLabels = issue.Labels ?? [];
            if (!currentLabels.Contains(label, StringComparer.OrdinalIgnoreCase))
                return; // Label not present — no-op

            var updatedLabels = currentLabels
                .Where(l => !l.Equals(label, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            await ExecuteWriteWithResilienceAsync(
                client => client.Issues.EditAsync(new IssueEdit
                {
                    ProjectId = ProjectId,
                    IssueId = iid,
                    Labels = string.Join(",", updatedLabels)
                }, ct),
                "RemoveLabel", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Issue not found — treat as no-op
        }
    }

    /// <inheritdoc />
    public async Task CloseIssueAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var iid = ParseIdentifier(identifier);

        try
        {
            var issue = await ExecuteWithResilienceAsync(
                client => client.Issues.GetAsync(ProjectId, iid, ct),
                "GetIssueForClose", ct);

            // No-op if already closed
            if (string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase))
                return;

            await ExecuteWriteWithResilienceAsync(
                client => client.Issues.EditAsync(new IssueEdit
                {
                    ProjectId = ProjectId,
                    IssueId = iid,
                    State = "close"
                }, ct),
                "CloseIssue", ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            Log.Warning(ex, "Issue with identifier '{Identifier}' not found in project {ProjectId}", identifier, ProjectId);
            throw new InvalidOperationException(
                $"Issue with identifier '{identifier}' was not found in project {ProjectId}.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<CreatedIssueResult> CreateIssueAsync(
        string title, string body, IReadOnlyList<string>? labels, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Issue title cannot be null or empty.", nameof(title));
        ArgumentNullException.ThrowIfNull(body);

        var issueCreate = new IssueCreate
        {
            ProjectId = ProjectId,
            Title = title,
            Description = body,
            Labels = labels is { Count: > 0 } ? string.Join(",", labels) : null
        };

        var created = await ExecuteWriteWithResilienceAsync(
            client => client.Issues.CreateAsync(issueCreate, ct),
            "CreateIssue", ct);

        return new CreatedIssueResult
        {
            Identifier = created.IssueId.ToString(),
            Url = created.WebUrl ?? string.Empty
        };
    }

    /// <inheritdoc />
    public async Task<bool> IsIssueClosedAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var iid = ParseIdentifier(identifier);

        try
        {
            var issue = await ExecuteWithResilienceAsync(
                client => client.Issues.GetAsync(ProjectId, iid, ct),
                "IsIssueClosed", ct);

            return string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            Log.Warning("Issue #{IssueIid} not found when checking state in project {ProjectId}", iid, ProjectId); // NOSONAR S6667 — expected 404; the message says so
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> OwnsIssueUrlAsync(string issueUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(issueUrl);

        // A URL on another host is never this tracker's, so no API call is made for it.
        var instance = ApiUrl.Trim().TrimEnd('/') + "/";
        if (!issueUrl.StartsWith(instance, StringComparison.OrdinalIgnoreCase))
            return false;

        // The connection holds only the numeric project ID; ValidateAsync loads and keeps the namespace path.
        if (PathWithNamespace is null)
            await ValidateAsync(ct);

        return issueUrl.StartsWith($"{instance}{PathWithNamespace}/-/", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<bool> AddSubIssueAsync(IssueIdentifier parentIdentifier, string subIssueUrl, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(parentIdentifier.Value);
        ArgumentException.ThrowIfNullOrEmpty(subIssueUrl);
        var parentIid = ParseIdentifier(parentIdentifier);

        if (!TryParseIssueWebUrl(ApiUrl, subIssueUrl, out var projectPath, out var subIid))
        {
            Log.Information("Sub-issue {SubIssueUrl} is not an issue URL of this GitLab server; not linked", subIssueUrl);
            return false;
        }

        var project = await ExecuteWithResilienceAsync(
            client => client.Projects.GetByNamespacedPathAsync(projectPath, cancellationToken: ct), "GetProjectByPath", ct);

        // NGitLab's link method catches every exception and returns false
        var linked = await ExecuteWriteWithResilienceAsync(
            client => Task.Run(() => client.Issues.CreateLinkBetweenIssues(ProjectId, parentIid, project.Id, subIid), ct),
            "CreateIssueLink", ct);
        if (!linked)
            throw new InvalidOperationException($"GitLab did not link issue {subIssueUrl} to issue #{parentIid} of project {ProjectId}.");

        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EpicPart>> ListEpicPartsAsync(IssueIdentifier epic, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(epic.Value);
        return await ToEpicPartsAsync(await ListLinkedIssuesAsync(ProjectId, ParseIdentifier(epic), ct), ct);
    }

    /// <inheritdoc />
    public async Task<EpicScope?> GetParentEpicScopeAsync(IssueIdentifier part, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(part.Value);
        var iid = ParseIdentifier(part);

        // A link has no direction: the epic is the only linked issue that the pipeline did not create
        var candidates = (await ListLinkedIssuesAsync(ProjectId, iid, ct)).Where(i => !IsGenerated(i)).ToList();
        if (candidates.Count != 1)
            return null;

        var epic = candidates[0];
        var linked = await ListLinkedIssuesAsync(epic.ProjectId, epic.IssueId, ct);
        // The run's own issue must be one of the parts, or this is just a related issue
        if (!linked.Exists(i => IsGenerated(i) && i.ProjectId == ProjectId && i.IssueId == iid))
            return null;

        return new EpicScope
        {
            Identifier = epic.IssueId.ToString(CultureInfo.InvariantCulture),
            Title = epic.Title ?? string.Empty,
            Url = epic.WebUrl,
            IsAuthorVerified = await new AuthorVerifier(this, lookUpMembers: false).VerifyAsync(epic.Author?.Id, ct),
            Parts = await ToEpicPartsAsync(linked, ct)
        };
    }

    private Task<List<Issue>> ListLinkedIssuesAsync(long projectId, long issueIid, CancellationToken ct) =>
        ExecuteWithResilienceAsync(async client =>
        {
            var issues = new List<Issue>();
            await foreach (var issue in client.Issues.LinkedToAsync(projectId, issueIid).WithCancellation(ct))
                issues.Add(issue);
            return issues;
        }, "ListLinkedIssues", ct);

    private static bool IsGenerated(Issue issue) =>
        issue.Labels?.Contains(AgentLabels.Generated, StringComparer.OrdinalIgnoreCase) == true;

    private async Task<IReadOnlyList<EpicPart>> ToEpicPartsAsync(IEnumerable<Issue> linkedIssues, CancellationToken ct)
    {
        var verifier = new AuthorVerifier(this, lookUpMembers: false);
        var parts = new List<EpicPart>();
        foreach (var issue in linkedIssues.Where(IsGenerated))
        {
            parts.Add(new EpicPart
            {
                Identifier = issue.IssueId.ToString(CultureInfo.InvariantCulture),
                Title = issue.Title ?? string.Empty,
                Url = issue.WebUrl,
                IsClosed = string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase),
                IsAuthorVerified = await verifier.VerifyAsync(issue.Author?.Id, ct),
                Description = issue.Description ?? string.Empty
            });
        }
        return parts;
    }

    /// <summary>
    /// Splits an issue URL of the server at <paramref name="apiUrl"/> into the project path and the issue's IID.
    /// Returns false for another server or another kind of page.
    /// </summary>
    internal static bool TryParseIssueWebUrl(string apiUrl, string issueUrl, out string projectPath, out int iid)
    {
        projectPath = string.Empty;
        iid = 0;
        var instance = apiUrl.Trim().TrimEnd('/');
        if (instance.EndsWith("/api/v4", StringComparison.OrdinalIgnoreCase))
            instance = instance[..^"/api/v4".Length];
        if (!issueUrl.StartsWith(instance + "/", StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = issueUrl[(instance.Length + 1)..].TrimEnd('/').Split("/-/");
        if (parts.Length != 2 || parts[0].Length == 0)
            return false;
        var page = parts[1].Split('/');
        if (page.Length != 2 || page[0] is not ("issues" or "work_items")
            || !int.TryParse(page[1], NumberStyles.None, CultureInfo.InvariantCulture, out iid) || iid <= 0)
            return false;

        projectPath = parts[0];
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListRepositoryLabelsAsync(CancellationToken ct)
    {
        var projectLabels = await ExecuteWithResilienceAsync(
            client => Task.Run(() => client.Labels.ForProject(ProjectId).ToList(), ct),
            "ListRepositoryLabels", ct);
        return projectLabels.Select(l => l.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> HasAgentLabelsAsync(CancellationToken ct)
    {
        var projectLabels = await ExecuteWithResilienceAsync(
            client => Task.Run(() => client.Labels.ForProject(ProjectId).ToList(), ct),
            "HasAgentLabels", ct);

        var labelNames = projectLabels.Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return AgentLabels.All.All(name => labelNames.Contains(name));
    }

    /// <inheritdoc />
    public async Task<bool> EnsureAgentLabelsAsync(CancellationToken ct)
    {
        var allSucceeded = true;

        foreach (var (name, color) in AgentLabels.Definitions)
        {
            try
            {
                await ExecuteWriteWithResilienceAsync(
                    client => Task.Run(
                        () => client.Labels.CreateProjectLabel(ProjectId, new ProjectLabelCreate { Name = name, Color = $"#{color}" }),
                        ct),
                    "EnsureAgentLabels", ct);
            }
            catch (GitLabException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                // Label already exists — skip (409 Conflict or 400 with "already exists" message)
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning(ex, "Failed to create agent label '{LabelName}' in project {ProjectId}", name, ProjectId);
                allSucceeded = false;
            }
        }

        return allSucceeded;
    }

    #region Private Helpers

    /// <summary>
    /// Enumerates issues from the NGitLab async enumerable using the overfetch-by-one pattern
    /// to determine HasMore without relying on page metadata (which NGitLab doesn't expose).
    /// </summary>
    private async Task<PagedResult<IssueSummary>> EnumerateIssuesAsync(
        IGitLabClient client, IssueQuery query, int page, int pageSize, CancellationToken ct, bool lookUpAuthors = true)
    {
        var allItems = new List<Issue>();
        var skipCount = (page - 1) * pageSize;

        await foreach (var issue in client.Issues.ForProjectAsync(ProjectId, query).WithCancellation(ct))
        {
            if (skipCount > 0)
            {
                skipCount--;
                continue;
            }

            allItems.Add(issue);
            if (allItems.Count > pageSize)
                break; // Got enough to determine HasMore
        }

        var hasMore = allItems.Count > pageSize;
        var verifier = new AuthorVerifier(this, lookUpAuthors);
        var items = new List<IssueSummary>();
        foreach (var issue in allItems.Take(pageSize))
            items.Add(MapToIssueSummary(issue, await verifier.VerifyAsync(issue.Author?.Id, ct)));

        return new PagedResult<IssueSummary>
        {
            Items = items.AsReadOnly(),
            Page = page,
            PageSize = pageSize,
            HasMore = hasMore
        };
    }

    /// <summary>
    /// Ensures that the specified labels exist as project-level labels.
    /// Creates any that are missing (idempotent).
    /// </summary>
    private async Task EnsureProjectLabelsExistAsync(IReadOnlyList<string> labels, CancellationToken ct)
    {
        foreach (var label in labels)
        {
            try
            {
                await ExecuteWriteWithResilienceAsync(
                    client => Task.Run(
                        () => client.Labels.CreateProjectLabel(ProjectId, new ProjectLabelCreate { Name = label, Color = "#428BCA" }),
                        ct),
                    "EnsureProjectLabel", ct);
            }
            catch (GitLabException ex) when (ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                // Label already exists — skip
            }
        }
    }

    /// <summary>
    /// Maps a GitLab <see cref="Issue"/> to an <see cref="IssueDetail"/>.
    /// </summary>
    private static IssueDetail MapToIssueDetail(Issue issue, bool isAuthorVerified)
    {
        return new IssueDetail
        {
            Identifier = issue.IssueId.ToString(),
            Title = issue.Title ?? string.Empty,
            Description = issue.Description ?? string.Empty,
            Labels = issue.Labels?.ToList().AsReadOnly()
                ?? (IReadOnlyList<string>)Array.Empty<string>(),
            Url = issue.WebUrl,
            IsAuthorVerified = isAuthorVerified
        };
    }

    /// <summary>
    /// Maps a GitLab <see cref="Issue"/> to an <see cref="IssueSummary"/>.
    /// </summary>
    private static IssueSummary MapToIssueSummary(Issue issue, bool isAuthorVerified)
    {
        return new IssueSummary
        {
            Identifier = issue.IssueId.ToString(),
            Title = issue.Title ?? string.Empty,
            Description = issue.Description,
            Labels = issue.Labels?.ToList().AsReadOnly()
                ?? (IReadOnlyList<string>)Array.Empty<string>(),
            CreatedAt = issue.CreatedAt.ToUniversalTime(),
            // NGitLab's ClosedAt is not nullable: an answer without the field reads as the default. It has no close reason.
            ClosedAt = issue.ClosedAt == default ? null : issue.ClosedAt.ToUniversalTime(),
            Url = issue.WebUrl,
            IsAuthorVerified = isAuthorVerified
        };
    }

    #endregion
}
