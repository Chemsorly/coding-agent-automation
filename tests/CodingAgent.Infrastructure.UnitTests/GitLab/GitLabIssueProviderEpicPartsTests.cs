using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Unit tests for the parts of an epic on GitLab, which GitLab keeps as issue links:
/// <see cref="GitLabIssueProvider.AddSubIssueAsync"/>, <see cref="GitLabIssueProvider.ListEpicPartsAsync"/> and
/// <see cref="GitLabIssueProvider.GetParentEpicScopeAsync"/>.
/// Uses WireMock because NGitLab.Mock implements neither link method. NGitLab appends /api/v4 to the base URL,
/// so the stubs use that path prefix.
/// </summary>
public class GitLabIssueProviderEpicPartsTests : IAsyncDisposable
{
    private const int ProjectId = 123;
    private const int OtherProjectId = 456;
    private const long TokenUserId = 1;
    private const long OtherUserId = 99;
    private const string UserPath = "/api/v4/user";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly WireMockServer _server;
    private readonly GitLabIssueProvider _sut;

    public GitLabIssueProviderEpicPartsTests()
    {
        _server = WireMockServer.Start();
        Stub(Request.Create().WithPath(UserPath).UsingGet(), new { id = TokenUserId, username = "bot" });
        _sut = new GitLabIssueProvider(_server.Url!, "token", ProjectId);
    }

    public async ValueTask DisposeAsync()
    {
        await _sut.DisposeAsync();
        _server.Stop();
        _server.Dispose();
        GC.SuppressFinalize(this);
    }

    private void Stub(IRequestBuilder request, object body, int statusCode = 200) =>
        _server.Given(request).RespondWith(Response.Create()
            .WithStatusCode(statusCode)
            .WithHeader("Content-Type", "application/json")
            .WithBody(JsonSerializer.Serialize(body, JsonOptions)));

    private static string LinksPath(int projectId, int iid) => $"/api/v4/projects/{projectId}/issues/{iid}/links";

    private void StubLinks(int projectId, int iid, params object[] linkedIssues) =>
        Stub(Request.Create().WithPath(LinksPath(projectId, iid)).UsingGet(), linkedIssues);

    private string IssueUrl(int projectId, int iid) => $"{_server.Url}/acme/project{projectId}/-/issues/{iid}";

    /// <summary>A linked issue as the links endpoint lists it. Members that are null are left out of the answer.</summary>
    private object LinkedIssue(
        int projectId, int iid, string[]? labels, string? title = null, string? description = null,
        string state = "opened", long? authorId = null) => new
        {
            id = projectId * 1000 + iid,
            iid,
            project_id = projectId,
            title,
            description,
            state,
            labels,
            web_url = IssueUrl(projectId, iid),
            author = authorId is { } id ? new { id } : null
        };

    /// <summary>A linked issue that a decomposition created.</summary>
    private object Part(int projectId, int iid) =>
        LinkedIssue(projectId, iid, [AgentLabels.Generated], $"Part {iid}", $"Body {iid}", authorId: TokenUserId);

    private EpicPart ExpectedPart(int projectId, int iid) => new()
    {
        Identifier = iid.ToString(),
        Title = $"Part {iid}",
        Description = $"Body {iid}",
        Url = IssueUrl(projectId, iid),
        IsAuthorVerified = true
    };

    private List<string> RequestedPaths() =>
        _server.LogEntries.Select(e => e.RequestMessage?.Path ?? string.Empty).ToList();

    // ─── ListEpicPartsAsync ───────────────────────────────────────────────────

    [Fact]
    public async Task ListEpicPartsAsync_ReturnsOnlyLinkedIssuesWithTheGeneratedLabel()
    {
        StubLinks(ProjectId, 7,
            LinkedIssue(ProjectId, 2, [], "No label", authorId: TokenUserId),
            LinkedIssue(ProjectId, 3, labels: null, "No labels member", authorId: TokenUserId),
            LinkedIssue(ProjectId, 4, ["bug", AgentLabels.Next], "Other labels", authorId: TokenUserId),
            LinkedIssue(ProjectId, 5, [AgentLabels.Next, AgentLabels.Generated], "Open part", "Body 5",
                authorId: TokenUserId),
            LinkedIssue(OtherProjectId, 6, ["Agent:Generated"], "Closed part", "Body 6", state: "closed",
                authorId: OtherUserId),
            // No title, description or author
            LinkedIssue(ProjectId, 9, [AgentLabels.Generated]));

        IIssueProvider provider = _sut;
        var parts = await provider.ListEpicPartsAsync("7", CancellationToken.None);

        parts.Should().Equal(
            new EpicPart
            {
                Identifier = "5",
                Title = "Open part",
                Description = "Body 5",
                Url = IssueUrl(ProjectId, 5),
                IsClosed = false,
                IsAuthorVerified = true
            },
            new EpicPart
            {
                Identifier = "6",
                Title = "Closed part",
                Description = "Body 6",
                Url = IssueUrl(OtherProjectId, 6),
                IsClosed = true,
                IsAuthorVerified = false
            },
            new EpicPart { Identifier = "9", Title = "", Description = "", Url = IssueUrl(ProjectId, 9) });
        // The token's user is read once, and no author is looked up among the project members
        RequestedPaths().Should().Equal(LinksPath(ProjectId, 7), UserPath);
    }

    [Fact]
    public async Task ListEpicPartsAsync_EmptyIdentifier_Throws()
    {
        var act = () => _sut.ListEpicPartsAsync("", CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("epic.Value");
        _server.LogEntries.Should().BeEmpty();
    }

    // ─── GetParentEpicScopeAsync ──────────────────────────────────────────────

    [Theory]
    [InlineData(TokenUserId, true)]
    [InlineData(OtherUserId, false)]
    public async Task GetParentEpicScopeAsync_OneLinkedIssueWithoutTheLabel_IsTheEpic(
        long epicAuthorId, bool expectedVerified)
    {
        var epic = LinkedIssue(OtherProjectId, 7, [AgentLabels.Epic], "Epic title", authorId: epicAuthorId);
        StubLinks(ProjectId, 5, Part(ProjectId, 6), epic);
        StubLinks(OtherProjectId, 7,
            Part(ProjectId, 6),
            Part(ProjectId, 5),
            LinkedIssue(OtherProjectId, 8, [], "Related issue", authorId: OtherUserId));

        IIssueProvider provider = _sut;
        var scope = await provider.GetParentEpicScopeAsync("5", CancellationToken.None);

        scope.Should().NotBeNull();
        scope!.Identifier.Should().Be("7");
        scope.Title.Should().Be("Epic title");
        scope.Url.Should().Be(IssueUrl(OtherProjectId, 7));
        scope.IsAuthorVerified.Should().Be(expectedVerified);
        scope.Parts.Should().Equal(ExpectedPart(ProjectId, 6), ExpectedPart(ProjectId, 5));
        RequestedPaths().Should().NotContain(path => path.Contains("/members/"));
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_TwoLinkedIssuesWithoutTheLabel_ReturnsNull()
    {
        StubLinks(ProjectId, 5,
            LinkedIssue(OtherProjectId, 7, [AgentLabels.Epic]),
            LinkedIssue(OtherProjectId, 8, []));
        // Either of them lists the issue as a part, so picking one of them would find an epic
        StubLinks(OtherProjectId, 7, Part(ProjectId, 5));
        StubLinks(OtherProjectId, 8, Part(ProjectId, 5));

        var scope = await _sut.GetParentEpicScopeAsync("5", CancellationToken.None);

        scope.Should().BeNull();
        RequestedPaths().Should().Equal(LinksPath(ProjectId, 5));
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_NoLinkedIssueWithoutTheLabel_ReturnsNull()
    {
        StubLinks(ProjectId, 5, Part(ProjectId, 6));

        var scope = await _sut.GetParentEpicScopeAsync("5", CancellationToken.None);

        scope.Should().BeNull();
        RequestedPaths().Should().NotContain(LinksPath(ProjectId, 6));
        RequestedPaths().Should().Contain(LinksPath(ProjectId, 5));
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_TheLinkedIssueDoesNotListTheIssueAsAPart_ReturnsNull()
    {
        StubLinks(ProjectId, 5, LinkedIssue(OtherProjectId, 7, [AgentLabels.Epic]));
        StubLinks(OtherProjectId, 7,
            // The issue itself, but without the label
            LinkedIssue(ProjectId, 5, []),
            // A part with the same IID in another project, and another part of the same project
            Part(OtherProjectId, 5),
            Part(ProjectId, 6));

        var scope = await _sut.GetParentEpicScopeAsync("5", CancellationToken.None);

        scope.Should().BeNull();
        RequestedPaths().Should().Contain(LinksPath(OtherProjectId, 7));
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_EmptyIdentifier_Throws()
    {
        var act = () => _sut.GetParentEpicScopeAsync("", CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("part.Value");
        _server.LogEntries.Should().BeEmpty();
    }

    // ─── AddSubIssueAsync ─────────────────────────────────────────────────────

    private const string SubProjectPath = "/api/v4/projects/acme/web";

    private void StubSubProject() =>
        Stub(Request.Create().WithPath(SubProjectPath).UsingGet(),
            new { id = OtherProjectId, path_with_namespace = "acme/web" });

    private string SubIssueUrl => $"{_server.Url}/acme/web/-/issues/9";

    [Fact]
    public async Task AddSubIssueAsync_LinksTheIssueInItsOwnProject()
    {
        StubSubProject();
        Stub(Request.Create().WithPath(LinksPath(ProjectId, 7)).UsingPost(), new { link_type = "relates_to" }, 201);

        IIssueProvider provider = _sut;
        var linked = await provider.AddSubIssueAsync("7", SubIssueUrl, CancellationToken.None);

        linked.Should().BeTrue();
        RequestedPaths().Should().Equal(SubProjectPath, LinksPath(ProjectId, 7));
        var post = _server.LogEntries.Single(e => e.RequestMessage?.Method == "POST").RequestMessage!;
        post.RawQuery!.TrimStart('?').Should().Be("target_project_id=456&target_issue_iid=9");
    }

    [Fact]
    public async Task AddSubIssueAsync_LinkRefused_Throws()
    {
        StubSubProject();
        Stub(Request.Create().WithPath(LinksPath(ProjectId, 7)).UsingPost(), new { message = "403 Forbidden" }, 403);

        var act = () => _sut.AddSubIssueAsync("7", SubIssueUrl, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(SubIssueUrl);
        RequestedPaths().Should().Equal(SubProjectPath, LinksPath(ProjectId, 7));
    }

    [Fact]
    public async Task AddSubIssueAsync_UrlOfAnotherServer_ReturnsFalse()
    {
        var linked = await _sut.AddSubIssueAsync(
            "7", "https://gitlab.com/acme/web/-/issues/9", CancellationToken.None);

        linked.Should().BeFalse();
        _server.LogEntries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("", "https://gitlab.com/acme/web/-/issues/9", "parentIdentifier.Value")]
    [InlineData("7", "", "subIssueUrl")]
    public async Task AddSubIssueAsync_EmptyArgument_Throws(string parent, string subIssueUrl, string paramName)
    {
        var act = () => _sut.AddSubIssueAsync(parent, subIssueUrl, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be(paramName);
        _server.LogEntries.Should().BeEmpty();
    }

    // ─── TryParseIssueWebUrl ──────────────────────────────────────────────────

    [Theory]
    [InlineData("https://host", "https://host/group/project/-/issues/5", "group/project")]
    [InlineData("https://host", "https://host/group/sub/project/-/issues/5", "group/sub/project")]
    [InlineData("https://host", "https://host/group/project/-/work_items/5", "group/project")]
    [InlineData("https://host/", "https://host/group/project/-/issues/5/", "group/project")]
    [InlineData("https://HOST", "https://host/group/project/-/issues/5", "group/project")]
    [InlineData(" https://host ", "https://host/group/project/-/issues/5", "group/project")]
    [InlineData("https://host/api/v4", "https://host/group/project/-/issues/5", "group/project")]
    [InlineData("https://host/api/v4/", "https://host/group/project/-/issues/5", "group/project")]
    [InlineData("https://host/gitlab", "https://host/gitlab/group/project/-/issues/5", "group/project")]
    [InlineData("https://host/gitlab/api/v4", "https://host/gitlab/group/project/-/issues/5", "group/project")]
    [InlineData("https://host", "https://host/group/project/-/merge_requests/5", null)]
    [InlineData("https://host", "https://other/group/project/-/issues/5", null)]
    [InlineData("https://host", "https://host.example.com/group/project/-/issues/5", null)]
    [InlineData("https://host/gitlab", "https://host/group/project/-/issues/5", null)]
    [InlineData("https://host", "https://host/group/project/issues/5", null)]
    [InlineData("https://host", "https://host//-/issues/5", null)]
    [InlineData("https://host", "https://host/group/project/-/issues/5/designs", null)]
    [InlineData("https://host", "https://host/group/project/-/issues/5/-/x", null)]
    [InlineData("https://host", "https://host/group/project/-/issues/0", null)]
    [InlineData("https://host", "https://host/group/project/-/issues/new", null)]
    public void TryParseIssueWebUrl_ParsesOnlyIssueUrlsOfTheServer(
        string apiUrl, string issueUrl, string? expectedProjectPath)
    {
        var parsed = GitLabIssueProvider.TryParseIssueWebUrl(apiUrl, issueUrl, out var projectPath, out var iid);

        parsed.Should().Be(expectedProjectPath is not null);
        if (expectedProjectPath is not null)
        {
            projectPath.Should().Be(expectedProjectPath);
            iid.Should().Be(5);
        }
    }
}
