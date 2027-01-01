using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Octokit;
using Serilog;
using CodingAgent.Infrastructure.Git;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using PipelineIssueComment = CodingAgent.Pipeline.Models.IssueComment;

namespace CodingAgent.Infrastructure.GitHub;

/// <summary>
/// Fetches issues from GitHub using the Octokit.NET library.
/// Supports both static token authentication (backward compatible) and
/// dynamic token provider delegate (for GitHub App auth).
/// </summary>
public class GitHubIssueProvider : GitHubProviderBase, IIssueProvider
{
    private const string GitHubJsonMediaType = "application/vnd.github+json";

    public IssueProviderType ProviderType => IssueProviderType.GitHub;

    /// <summary>
    /// Creates a provider with a static token (backward compatible).
    /// </summary>
    public GitHubIssueProvider(GitHubConnectionInfo connection, string token)
        : base(connection, token) { }

    /// <summary>
    /// Creates a provider with a token provider delegate (for GitHub App auth).
    /// The delegate is called before each API call to obtain a fresh token.
    /// </summary>
    public GitHubIssueProvider(GitHubConnectionInfo connection, Func<CancellationToken, Task<string>> tokenProvider)
        : base(connection, tokenProvider) { }

    /// <summary>
    /// Internal constructor for testing with a mock IGitHubClient.
    /// </summary>
    internal GitHubIssueProvider(GitHubConnectionInfo connection, IGitHubClient client)
        : base(connection, client) { }

    public async Task<IssueDetail> GetIssueAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var issueNumber = ParseIdentifier(identifier);

        var issue = await ExecuteWithResilienceAsync(
            async client =>
            {
                var uri = new Uri(client.Connection.BaseAddress, $"repos/{Owner}/{Repo}/issues/{issueNumber}");
                var response = await client.Connection.Get<GitHubIssueDto>(uri, null, GitHubJsonMediaType, ct);
                return response.Body;
            },
            "GetIssue", ct);
        return MapToIssueDetail(issue, await IsAuthorVerifiedAsync(issue, ct));
    }

    /// <inheritdoc />
    public async Task<IssueDetail?> GetParentIssueAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);

        var parent = await GetParentDtoAsync(ParseIdentifier(identifier), ct);
        return parent is null ? null : MapToIssueDetail(parent, await IsAuthorVerifiedAsync(parent, ct));
    }

    /// <summary>The parent of the issue as GitHub answers it, or null when the issue has none.</summary>
    private async Task<GitHubIssueDto?> GetParentDtoAsync(int issueNumber, CancellationToken ct)
    {
        try
        {
            return await ExecuteWithResilienceAsync(
                async client =>
                {
                    var uri = new Uri(client.Connection.BaseAddress, $"repos/{Owner}/{Repo}/issues/{issueNumber}/parent");
                    var response = await client.Connection.Get<GitHubIssueDto>(uri, null, GitHubJsonMediaType, ct);
                    return response.Body;
                },
                "GetParentIssue", ct);
        }
        catch (NotFoundException)
        {
            // GitHub answers 404 when the issue has no parent, and when the issue does not exist.
            return null;
        }
    }

    public async Task<PagedResult<IssueSummary>> ListOpenIssuesAsync(int page, int pageSize,
        IReadOnlyList<string>? labels, CancellationToken ct)
    {
        SharedPrOperations.ValidatePaginationArgs(page, pageSize);

        var request = new RepositoryIssueRequest { State = ItemStateFilter.Open };
        if (labels is { Count: > 0 })
            foreach (var label in labels)
                request.Labels.Add(label);

        return await EnumerateIssuesAsync(request, page, pageSize, "ListOpenIssues", ct);
    }

    public Task<PagedResult<IssueSummary>> ListOpenIssuesAsync(int page, int pageSize, CancellationToken ct)
        => ListOpenIssuesAsync(page, pageSize, labels: null, ct);

    public Task<PagedResult<IssueSummary>> ListClosedIssuesAsync(int page, int pageSize,
        IReadOnlyList<string>? labels, DateTime? since, CancellationToken ct)
        => ListClosedIssuesAsync(page, pageSize, labels, since, lookUpAuthors: true, ct);

    public async Task<PagedResult<IssueSummary>> ListClosedIssuesAsync(int page, int pageSize,
        IReadOnlyList<string>? labels, DateTime? since, bool lookUpAuthors, CancellationToken ct)
    {
        SharedPrOperations.ValidatePaginationArgs(page, pageSize);

        var request = new RepositoryIssueRequest
        {
            State = ItemStateFilter.Closed,
            Since = since?.ToUniversalTime(),
            SortProperty = IssueSort.Updated,
            SortDirection = SortDirection.Descending
        };
        if (labels is { Count: > 0 })
            foreach (var label in labels)
                request.Labels.Add(label);

        return await EnumerateIssuesAsync(request, page, pageSize, "ListClosedIssues", ct, lookUpAuthors);
    }

    private static IssueDetail MapToIssueDetail(GitHubIssueDto issue, bool isAuthorVerified)
    {
        return new IssueDetail
        {
            Identifier = issue.Number.ToString(),
            Title = issue.Title ?? string.Empty,
            Description = issue.Body ?? string.Empty,
            Labels = issue.Labels?.Select(l => l.Name ?? string.Empty).ToList().AsReadOnly()
                ?? (IReadOnlyList<string>)Array.Empty<string>(),
            Url = issue.HtmlUrl,
            IsAuthorVerified = isAuthorVerified
        };
    }

    public async Task<string?> PostCommentAsync(IssueIdentifier identifier, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        ArgumentNullException.ThrowIfNull(body);
        var issueNumber = ParseIdentifier(identifier);

        var comment = await ExecuteWithResilienceAsync(
            client => client.Issue.Comment.Create(Owner, Repo, issueNumber, body),
            "PostComment", ct);
        return comment?.HtmlUrl?.ToString();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Edits only a comment on this issue (or pull request) that the token's own account wrote. A comment id is
    /// repository-wide, and an edited comment keeps its author, so editing a maintainer's comment would make the new
    /// text read as theirs.
    /// </remarks>
    public async Task UpdateCommentAsync(IssueIdentifier issueIdentifier, long commentId, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(issueIdentifier.Value);
        ArgumentNullException.ThrowIfNull(body);
        var issueNumber = ParseIdentifier(issueIdentifier);

        await EnsureOwnCommentOnIssueAsync(issueNumber, commentId, ct);

        // GitHub comment IDs exceed int.MaxValue; Octokit's Update takes the ID as long, so pass it through.
        await ExecuteWithResilienceAsync(
            client => client.Issue.Comment.Update(Owner, Repo, commentId, body),
            "UpdateComment", ct);
    }

    /// <summary>
    /// Throws unless comment <paramref name="commentId"/> is on issue or pull request <paramref name="issueNumber"/> and
    /// its author is the token's own account (<see cref="GetOwnLoginAsync"/>).
    /// </summary>
    private async Task EnsureOwnCommentOnIssueAsync(int issueNumber, long commentId, CancellationToken ct)
    {
        Octokit.IssueComment comment;
        try
        {
            comment = await ExecuteWithResilienceAsync(
                client => client.Issue.Comment.Get(Owner, Repo, commentId),
                "GetComment", ct);
        }
        catch (NotFoundException ex)
        {
            throw new InvalidOperationException($"Comment {commentId} was not found in {Owner}/{Repo}.", ex);
        }

        if (CommentIssueNumber(comment?.HtmlUrl) != issueNumber)
        {
            Log.Warning("Refused to update comment {CommentId} in {Owner}/{Repo}: it is not on issue #{IssueNumber}",
                commentId, Owner, Repo, issueNumber);
            throw new InvalidOperationException(
                $"Comment {commentId} is not on issue #{issueNumber}; only comments on the run's own issue may be updated.");
        }

        var ownLogin = await GetOwnLoginAsync(ct);
        if (!string.Equals(comment!.User?.Login, ownLogin, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("Refused to update comment {CommentId} on issue #{IssueNumber} in {Owner}/{Repo}: another account wrote it",
                commentId, issueNumber, Owner, Repo);
            throw new InvalidOperationException(
                $"Comment {commentId} on issue #{issueNumber} was not written by this pipeline's account; only its own comments may be updated.");
        }
    }

    /// <summary>
    /// The issue or pull request number in a comment's web URL (<c>…/issues/42#issuecomment-1</c> or
    /// <c>…/pull/42#issuecomment-1</c>), or null when the URL has neither form.
    /// </summary>
    internal static int? CommentIssueNumber(string? htmlUrl)
    {
        if (!Uri.TryCreate(htmlUrl, UriKind.Absolute, out var uri))
            return null;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2
            && segments[^2] is "issues" or "pull"
            && int.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
    }

    private string? _ownLogin;

    /// <summary>
    /// The login of the token's own account, read once per provider instance from GraphQL <c>viewer</c>. REST
    /// <c>GET /user</c> refuses GitHub App installation tokens; <c>viewer</c> answers with the app's bot login
    /// (<c>&lt;app-slug&gt;[bot]</c>) for those and with the user's login for a personal token. Throws when the login
    /// cannot be read, so an unknown account never counts as the pipeline's own.
    /// </summary>
    private async Task<string> GetOwnLoginAsync(CancellationToken ct)
    {
        if (_ownLogin is not null)
            return _ownLogin;

        var rawBody = await ExecuteWithResilienceAsync(
            async client =>
            {
                var response = await client.Connection.Post<object>(
                    DeriveGraphQlUri(), ViewerLoginQuery, "application/json", "application/json", cancellationToken: ct);
                return response.HttpResponse.Body;
            },
            "GetViewerLogin", ct, isGraphQL: true);

        return _ownLogin = ReadViewerLogin(rawBody)
            ?? throw new InvalidOperationException(
                "The account of this provider's token could not be read, so the comment's author cannot be checked; comment not updated.");
    }

    private const string ViewerLoginQuery = """{"query":"query { viewer { login } }"}""";

    /// <summary>The <c>data.viewer.login</c> of a GraphQL answer, or null when the answer has none.</summary>
    internal static string? ReadViewerLogin(object? rawBody)
    {
        if (rawBody is not string body || string.IsNullOrEmpty(body))
            return null;

        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("viewer", out var viewer) && viewer.ValueKind == JsonValueKind.Object
                && viewer.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(login.GetString())
                    ? login.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<PipelineIssueComment>> ListCommentsAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var issueNumber = ParseIdentifier(identifier);

        var comments = await ExecuteWithResilienceAsync(
            client => client.Issue.Comment.GetAllForIssue(Owner, Repo, issueNumber,
                new ApiOptions { PageSize = PipelineConstants.DefaultPageSize, PageCount = PipelineConstants.MaxCommentPages }),
            "ListComments", ct);

        var result = new List<PipelineIssueComment>(comments.Count);
        foreach (var c in comments)
        {
            result.Add(new PipelineIssueComment
            {
                Id = c.Id.ToString(),
                Body = c.Body ?? string.Empty,
                Author = c.User?.Login ?? string.Empty,
                CreatedAt = c.CreatedAt.UtcDateTime,
                UpdatedAt = c.UpdatedAt?.UtcDateTime,
                IsVerified = await IsVerifiedAuthorAsync(
                    c.AuthorAssociation.StringValue, c.User?.Type == AccountType.Bot, c.User?.Login, ct)
            });
        }

        return result.AsReadOnly();
    }

    /// <summary>
    /// The label and title events are read newest first, and at most 100 of them: an author who renames the issue that
    /// often pushes the approval out of the list, and the issue then counts as not accepted.
    /// </summary>
    private const string AcceptanceQuery = """
        query($owner: String!, $repo: String!, $number: Int!) {
          repository(owner: $owner, name: $repo) {
            issue(number: $number) {
              lastEditedAt
              author { login }
              timelineItems(last: 100, itemTypes: [LABELED_EVENT, RENAMED_TITLE_EVENT]) {
                nodes {
                  __typename
                  ... on LabeledEvent { createdAt actor { __typename login } label { name } }
                  ... on RenamedTitleEvent { createdAt }
                }
              }
            }
          }
        }
        """;

    /// <inheritdoc />
    public async Task<IssueAcceptance?> GetAcceptanceAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        return await ReadAcceptanceAsync(Repo, ParseIdentifier(identifier), ct);
    }

    /// <inheritdoc />
    public async Task<IssueAcceptance?> GetAcceptanceByUrlAsync(string issueUrl, CancellationToken ct)
    {
        // Somebody else's repository has its own people, whose labels approve nothing here.
        return TryParseIssueHtmlUrl(issueUrl, out var owner, out var repo, out var number)
            && string.Equals(owner, Owner, StringComparison.OrdinalIgnoreCase)
                ? await ReadAcceptanceAsync(repo, number, ct)
                : null;
    }

    private async Task<IssueAcceptance> ReadAcceptanceAsync(string repo, int number, CancellationToken ct)
    {
        var query = JsonSerializer.Serialize(new
        {
            query = AcceptanceQuery,
            variables = new { owner = Owner, repo, number }
        });
        var rawBody = await ExecuteWithResilienceAsync(
            async client =>
            {
                var response = await client.Connection.Post<object>(
                    DeriveGraphQlUri(), query, "application/json", "application/json", cancellationToken: ct);
                return response.HttpResponse.Body;
            },
            "GetIssueAcceptance", ct, isGraphQL: true);

        return ReadAcceptance(rawBody)
            ?? throw new InvalidOperationException(
                $"The approval of issue #{number} in {Owner}/{repo} could not be read.");
    }

    /// <summary>The acceptance in a GraphQL answer, or null when the answer does not hold the issue.</summary>
    internal static IssueAcceptance? ReadAcceptance(object? rawBody)
    {
        if (rawBody is not string body || string.IsNullOrEmpty(body))
            return null;

        using var document = JsonDocument.Parse(body);
        if (Child(Child(Child(document.RootElement, "data"), "repository"), "issue") is not { } issue)
            return null;
        if (Child(Child(issue, "timelineItems"), "nodes") is not { ValueKind: JsonValueKind.Array } events)
            return null;

        var author = Text(Child(issue, "author"), "login");
        DateTimeOffset? acceptedAt = null;
        var changedAt = Time(issue, "lastEditedAt");
        foreach (var item in events.EnumerateArray())
        {
            if (Time(item, "createdAt") is not { } at)
                continue;
            if (Text(item, "__typename") == "RenamedTitleEvent")
                changedAt = Later(changedAt, at);
            else if (IsAcceptance(item, author))
                acceptedAt = Later(acceptedAt, at);
        }
        return new IssueAcceptance(acceptedAt, changedAt);
    }

    /// <summary>A label that starts work, set by a person other than the issue's author.</summary>
    private static bool IsAcceptance(JsonElement labeled, string? author)
    {
        var actor = Child(labeled, "actor");
        return Text(actor, "__typename") == "User"
            && !string.Equals(Text(actor, "login"), author, StringComparison.OrdinalIgnoreCase)
            && Text(Child(labeled, "label"), "name") is { } label
            && IssueAcceptance.StartLabels.Contains(label);
    }

    private static DateTimeOffset Later(DateTimeOffset? known, DateTimeOffset other) => known > other ? known.Value : other;

    private static JsonElement? Child(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var child)
            && child.ValueKind != JsonValueKind.Null
                ? child
                : null;

    private static string? Text(JsonElement? parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.String } child ? child.GetString() : null;

    private static DateTimeOffset? Time(JsonElement? parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.String } child && child.TryGetDateTimeOffset(out var at) ? at : null;

    /// <inheritdoc />
    public async Task AddLabelsAsync(IssueIdentifier identifier, IReadOnlyList<string> labels, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        ArgumentNullException.ThrowIfNull(labels);
        var issueNumber = ParseIdentifier(identifier);

        await ExecuteWithResilienceAsync(
            client => client.Issue.Labels.AddToIssue(Owner, Repo, issueNumber, labels.ToArray()),
            "AddLabels", ct);
    }

    /// <inheritdoc />
    public async Task RemoveLabelAsync(IssueIdentifier identifier, string label, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        ArgumentNullException.ThrowIfNull(label);
        var issueNumber = ParseIdentifier(identifier);

        try
        {
            await ExecuteWithResilienceAsync(
                async client => { await client.Issue.Labels.RemoveFromIssue(Owner, Repo, issueNumber, label); return true; },
                "RemoveLabel", ct);
        }
        catch (NotFoundException)
        {
            // Label not present on issue — no-op
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListRepositoryLabelsAsync(CancellationToken ct)
    {
        var repoLabels = await ExecuteWithResilienceAsync(
            client => client.Issue.Labels.GetAllForRepository(Owner, Repo),
            "ListRepositoryLabels", ct);
        return repoLabels.Select(l => l.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> HasAgentLabelsAsync(IReadOnlySet<string> labels, CancellationToken ct)
    {
        var repoLabels = await ExecuteWithResilienceAsync(
            client => client.Issue.Labels.GetAllForRepository(Owner, Repo),
            "HasAgentLabels", ct);
        var repoLabelNames = repoLabels.Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return labels.All(repoLabelNames.Contains);
    }

    /// <inheritdoc />
    public override async Task ValidateAsync(CancellationToken ct)
    {
        try
        {
            await base.ValidateAsync(ct);
        }
        catch (GitHubAuthException ex) when (ex.ErrorKind == GitHubAuthErrorKind.PrivateKeyDecodeFailure)
        {
            Log.Error(ex, "Invalid private key: could not decode from base64 for {Owner}/{Repo}", Owner, Repo);
            throw new InvalidOperationException("Invalid private key: could not decode from base64", ex);
        }
        catch (GitHubAuthException ex) when (ex.ErrorKind == GitHubAuthErrorKind.TokenExchangeFailure)
        {
            Log.Error(ex, "Authentication failed during token exchange for {Owner}/{Repo}: {Reason}", Owner, Repo, ex.InnerException?.Message ?? ex.Message);
            throw new InvalidOperationException($"Authentication failed: {ex.InnerException?.Message ?? ex.Message}", ex);
        }
        catch (AuthorizationException ex)
        {
            Log.Error(ex, "Authentication failed: installation token was rejected for {Owner}/{Repo}", Owner, Repo);
            throw new InvalidOperationException("Authentication failed: installation token was rejected", ex);
        }
        catch (NotFoundException ex)
        {
            Log.Error(ex, "Repository not found or app lacks access: {Owner}/{Repo}", Owner, Repo);
            throw new InvalidOperationException("Repository not found or app lacks access", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsIssueClosedAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var issueNumber = ParseIdentifier(identifier);

        try
        {
            var issue = await ExecuteWithResilienceAsync(
                client => client.Issue.Get(Owner, Repo, issueNumber),
                "IsIssueClosed", ct);
            return issue.State.Value == ItemState.Closed;
        }
        catch (NotFoundException)
        {
            Log.Warning("Issue #{IssueNumber} not found when checking dependency state", issueNumber); // NOSONAR S6667 — expected 404; the message says so
            return false;
        }
    }

    /// <inheritdoc />
    public async Task CloseIssueAsync(IssueIdentifier identifier, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(identifier.Value);
        var issueNumber = ParseIdentifier(identifier);

        await ExecuteWithResilienceAsync(
            client => client.Issue.Update(Owner, Repo, issueNumber, new IssueUpdate { State = ItemState.Closed }),
            "CloseIssue", ct);
    }

    /// <inheritdoc />
    public async Task<CreatedIssueResult> CreateIssueAsync(
        string title, string body, IReadOnlyList<string>? labels, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);

        var newIssue = new NewIssue(title) { Body = body };

        if (labels is { Count: > 0 })
        {
            foreach (var label in labels)
                newIssue.Labels.Add(label);
        }

        var created = await ExecuteWithResilienceAsync(
            client => client.Issue.Create(Owner, Repo, newIssue),
            "CreateIssue", ct);

        return new CreatedIssueResult
        {
            Identifier = created.Number.ToString(),
            Url = created.HtmlUrl?.ToString() ?? string.Empty
        };
    }

    /// <inheritdoc />
    public async Task<bool> AddSubIssueAsync(IssueIdentifier parentIdentifier, string subIssueUrl, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(parentIdentifier.Value);
        ArgumentException.ThrowIfNullOrEmpty(subIssueUrl);
        var parentNumber = ParseIdentifier(parentIdentifier);

        if (!TryParseIssueHtmlUrl(subIssueUrl, out var subOwner, out var subRepo, out var subNumber))
        {
            Log.Information("Sub-issue {SubIssueUrl} is not a GitHub issue URL (https://<host>/<owner>/<repo>/issues/<number>); not linked", subIssueUrl);
            return false;
        }

        var subIssue = await ExecuteWithResilienceAsync(
            async client =>
            {
                var uri = new Uri(client.Connection.BaseAddress, $"repos/{subOwner}/{subRepo}/issues/{subNumber}");
                var response = await client.Connection.Get<GitHubIssueDto>(uri, null, GitHubJsonMediaType, ct);
                return response.Body;
            },
            "GetIssue", ct);

        var payload = new Dictionary<string, object?> { ["sub_issue_id"] = subIssue.Id };
        await ExecuteWithResilienceAsync(
            async client =>
            {
                var uri = new Uri($"repos/{Owner}/{Repo}/issues/{parentNumber}/sub_issues", UriKind.Relative);
                await client.Connection.Post<object>(uri, payload, "application/json", null); // NOSONAR S8949 — Octokit IConnection.Post has no CancellationToken overload
                return true;
            },
            "AddSubIssue", ct);

        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EpicPart>> ListEpicPartsAsync(IssueIdentifier epic, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(epic.Value);
        return await ListSubIssuesAsync(Owner, Repo, ParseIdentifier(epic), ct);
    }

    /// <inheritdoc />
    public async Task<EpicScope?> GetParentEpicScopeAsync(IssueIdentifier part, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(part.Value);

        // The parent can live in another repository: its owner and repository come from its web URL.
        if (await GetParentDtoAsync(ParseIdentifier(part), ct) is not { HtmlUrl: { } url } parent
            || !TryParseIssueHtmlUrl(url, out var owner, out var repo, out var number))
            return null;

        return new EpicScope
        {
            Identifier = number.ToString(CultureInfo.InvariantCulture),
            Title = parent.Title ?? string.Empty,
            Url = url,
            IsAuthorVerified = IsVerifiedByListing(parent.AuthorAssociation, IsBotAuthor(parent)),
            Parts = await ListSubIssuesAsync(owner, repo, number, ct)
        };
    }

    /// <summary>GitHub allows at most 100 sub-issues per issue, so one page holds them all.</summary>
    private async Task<IReadOnlyList<EpicPart>> ListSubIssuesAsync(string owner, string repo, int number, CancellationToken ct)
    {
        var parameters = new Dictionary<string, string> { ["per_page"] = "100" };
        var issues = await ExecuteWithResilienceAsync(
            async client =>
            {
                var uri = new Uri(client.Connection.BaseAddress, $"repos/{owner}/{repo}/issues/{number}/sub_issues");
                var response = await client.Connection.Get<List<GitHubIssueDto>>(uri, parameters, GitHubJsonMediaType, ct);
                return response.Body;
            },
            "ListSubIssues", ct);

        return issues.Select(i => new EpicPart
        {
            Identifier = i.Number.ToString(CultureInfo.InvariantCulture),
            Title = i.Title ?? string.Empty,
            Url = i.HtmlUrl,
            IsClosed = i.ClosedAt is not null,
            // An open issue can carry the reason "reopened"
            CloseReason = i.ClosedAt is null ? null : i.StateReason,
            IsAuthorVerified = IsVerifiedByListing(i.AuthorAssociation, IsBotAuthor(i)),
            Description = i.Body ?? string.Empty
        }).ToList();
    }

    /// <summary>
    /// Parses an issue web URL of the form <c>https://&lt;host&gt;/&lt;owner&gt;/&lt;repo&gt;/issues/&lt;number&gt;</c>
    /// (github.com and GitHub Enterprise Server). Returns false for anything else.
    /// </summary>
    internal static bool TryParseIssueHtmlUrl(string url, out string owner, out string repo, out int number)
    {
        owner = string.Empty;
        repo = string.Empty;
        number = 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 4 || !string.Equals(segments[2], "issues", StringComparison.Ordinal))
            return false;
        if (!int.TryParse(segments[3], NumberStyles.None, CultureInfo.InvariantCulture, out number) || number <= 0)
            return false;

        owner = segments[0];
        repo = segments[1];
        return true;
    }

    #region Private Helpers

    /// <summary>
    /// Fetches a single page of issues, filters out pull requests and assembles the <see cref="PagedResult{T}"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="request"/> must already have State (and optionally Since/Labels) set by the caller.
    /// <c>HasMore</c> comes from the <c>rel="next"</c> link of GitHub's Link header. Asking for one extra item does not
    /// work here: GitHub caps <c>per_page</c> at 100, and the extra item would be missing from the next page.
    /// A page can hold fewer items than <paramref name="pageSize"/>, or none, and still have a next page, because the
    /// Issues API lists pull requests too.
    /// </remarks>
    private async Task<PagedResult<IssueSummary>> EnumerateIssuesAsync(
        RepositoryIssueRequest request, int page, int pageSize, string resilienceLabel, CancellationToken ct,
        bool lookUpAuthors = true)
    {
        var parameters = request.ToParametersDictionary();
        parameters["per_page"] = pageSize.ToString();
        parameters["page"] = page.ToString();

        var (issues, hasMore) = await ExecuteWithResilienceAsync(
            async client =>
            {
                var uri = new Uri(client.Connection.BaseAddress, $"repos/{Owner}/{Repo}/issues");
                var response = await client.Connection.Get<List<GitHubIssueDto>>(uri, parameters, GitHubJsonMediaType, ct);
                return (response.Body, response.HttpResponse.ApiInfo.Links.ContainsKey("next"));
            },
            resilienceLabel, ct);

        var items = new List<IssueSummary>();
        foreach (var issue in issues.Where(i => i.PullRequest == null))
            items.Add(MapToIssueSummary(issue, lookUpAuthors
                ? await IsAuthorVerifiedAsync(issue, ct)
                : IsVerifiedByListing(issue.AuthorAssociation, IsBotAuthor(issue))));

        return new PagedResult<IssueSummary>
        {
            Items = items.AsReadOnly(),
            Page = page,
            PageSize = pageSize,
            HasMore = hasMore
        };
    }

    private static IssueSummary MapToIssueSummary(GitHubIssueDto issue, bool isAuthorVerified)
    {
        var labels = issue.Labels?.ToList() ?? [];
        return new IssueSummary
        {
            Identifier = issue.Number.ToString(),
            Title = issue.Title ?? string.Empty,
            Description = issue.Body,
            Labels = labels.Select(l => l.Name ?? string.Empty).ToList().AsReadOnly(),
            LabelColors = labels.Count > 0
                ? labels
                    .Where(l => !string.IsNullOrEmpty(l.Color))
                    .ToDictionary(l => l.Name ?? string.Empty, l => l.Color!, StringComparer.OrdinalIgnoreCase)
                : null,
            CreatedAt = issue.CreatedAt.UtcDateTime,
            Url = issue.HtmlUrl,
            ClosedAt = issue.ClosedAt?.UtcDateTime,
            // An open issue can carry the reason "reopened"
            CloseReason = issue.ClosedAt is null ? null : issue.StateReason,
            IsAuthorVerified = isAuthorVerified
        };
    }

    private Task<bool> IsAuthorVerifiedAsync(GitHubIssueDto issue, CancellationToken ct) =>
        IsVerifiedAuthorAsync(issue.AuthorAssociation, IsBotAuthor(issue), issue.User?.Login, ct);

    private static bool IsBotAuthor(GitHubIssueDto issue) =>
        string.Equals(issue.User?.Type, "Bot", StringComparison.OrdinalIgnoreCase);

    #endregion

#pragma warning disable S1144 // Setters are called by Octokit's SimpleJsonSerializer via reflection; Sonar's S1144 ignores [DynamicallyAccessedMembers].
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubIssueDto
    {
        public long Id { get; set; }
        public int Number { get; set; }
        public string? Title { get; set; }
        public string? Body { get; set; }
        public string? HtmlUrl { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? StateReason { get; set; }
        public string? AuthorAssociation { get; set; }
        /// <summary>Non-null when the Issues API returned a pull request.</summary>
        public object? PullRequest { get; set; }
        public GitHubIssueUserDto? User { get; set; }
        public GitHubIssueLabelDto[]? Labels { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubIssueUserDto
    {
        public string? Login { get; set; }
        public string? Type { get; set; }
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    private sealed class GitHubIssueLabelDto
    {
        public string? Name { get; set; }
        public string? Color { get; set; }
    }
#pragma warning restore S1144
}
