using AwesomeAssertions;
using Moq;
using Octokit;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Pipeline.Models;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Infrastructure.UnitTests;

public class GitHubIssueProviderTests
{
    private readonly Mock<IGitHubClient> _mockClient;
    private readonly Mock<IIssuesClient> _mockIssues;
    private readonly GitHubIssueProvider _provider;

    public GitHubIssueProviderTests()
    {
        _mockClient = new Mock<IGitHubClient>();
        _mockIssues = new Mock<IIssuesClient>();
        _mockClient.Setup(c => c.Issue).Returns(_mockIssues.Object);
        _provider = new GitHubIssueProvider(new GitHubConnectionInfo("https://api.github.com", "owner", "repo"), _mockClient.Object);
    }

    [Fact]
    public async Task ListOpenIssuesAsync_InvalidPage_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _provider.ListOpenIssuesAsync(0, 10, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_InvalidPageSize_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _provider.ListOpenIssuesAsync(1, 0, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_PageSizeExceedsMax_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _provider.ListOpenIssuesAsync(1, 101, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // TODO: Add invalid-argument tests for ListClosedIssuesAsync (invalid page, invalid pageSize,
    // pageSize > 100) to match the coverage above for ListOpenIssuesAsync. A regression that removes
    // the SharedPrOperations.ValidatePaginationArgs call from ListClosedIssuesAsync would not currently
    // be caught. (Review finding [WARNING] — TestQualityReviewer, issue #3523)

    [Fact]
    public async Task GetIssueAsync_InvalidIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.GetIssueAsync("not-a-number", CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Invalid issue identifier*");
    }

    [Fact]
    public async Task PostCommentAsync_CallsOctokitCreateComment_ReturnsHtmlUrl()
    {
        var mockComments = new Mock<IIssueCommentsClient>();
        mockComments.Setup(c => c.Create("owner", "repo", 42, "Test comment body"))
            .ReturnsAsync((Octokit.IssueComment)null!);
        _mockIssues.Setup(i => i.Comment).Returns(mockComments.Object);

        var url = await _provider.PostCommentAsync("42", "Test comment body", CancellationToken.None);

        mockComments.Verify(c => c.Create("owner", "repo", 42, "Test comment body"), Times.Once);
        // Returns null when Octokit returns null (URL extraction is null-safe)
        url.Should().BeNull();
    }

    [Fact]
    public async Task PostCommentAsync_InvalidIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.PostCommentAsync("not-a-number", "body", CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Invalid issue identifier*");
    }

    // The successful update, and a comment ID above int.MaxValue reaching the API unchanged, are covered over HTTP in
    // GitHubIssueProviderUpdateCommentOwnershipTests: the update first reads the comment and the token's own login.

    [Fact]
    public async Task UpdateCommentAsync_WhenTheCommentCannotBeRead_NeverCallsOctokitUpdate()
    {
        var mockComments = new Mock<IIssueCommentsClient>();
        _mockIssues.Setup(i => i.Comment).Returns(mockComments.Object);

        var act = () => _provider.UpdateCommentAsync("42", 100L, "Updated body", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        mockComments.Verify(c => c.Update(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task UpdateCommentAsync_NullBody_ThrowsArgumentNullException()
    {
        var act = () => _provider.UpdateCommentAsync("42", 100L, null!, CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("body");
    }

    [Fact]
    public async Task UpdateCommentAsync_EmptyIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.UpdateCommentAsync(default(IssueIdentifier), 100L, "body", CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("issueIdentifier.Value");
    }

    [Fact]
    public async Task UpdateCommentAsync_NonNumericIssueIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.UpdateCommentAsync("not-a-number", 100L, "body", CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier");
    }

    [Fact]
    public async Task AddLabelsAsync_CallsOctokitAddToIssue()
    {
        var mockLabels = LabelsClient();
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var labels = new List<string> { "bug", "priority-high" }.AsReadOnly();
        await _provider.AddLabelsAsync("42", labels, CancellationToken.None);

        mockLabels.Verify(l => l.AddToIssue("owner", "repo", 42, It.Is<string[]>(a =>
            a.Length == 2 && a[0] == "bug" && a[1] == "priority-high")), Times.Once);
    }

    [Fact]
    public async Task AddLabelsAsync_NullIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.AddLabelsAsync(default, new List<string> { "bug" }.AsReadOnly(), CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier.Value");
    }

    [Fact]
    public async Task AddLabelsAsync_NullLabels_ThrowsArgumentNullException()
    {
        var act = () => _provider.AddLabelsAsync("42", null!, CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("labels");
    }

    [Fact]
    public async Task AddLabelsAsync_NonNumericIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.AddLabelsAsync("not-a-number", new List<string> { "bug" }.AsReadOnly(), CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier");
    }

    [Fact]
    public async Task CloseIssueAsync_CallsOctokitUpdateWithClosedState()
    {
        _mockIssues.Setup(i => i.Update("owner", "repo", 42, It.Is<IssueUpdate>(u => u.State == ItemState.Closed)))
            .ReturnsAsync(CreateOctokitIssue(42, "Test", body: null, labels: []));

        await _provider.CloseIssueAsync("42", CancellationToken.None);

        _mockIssues.Verify(i => i.Update("owner", "repo", 42,
            It.Is<IssueUpdate>(u => u.State == ItemState.Closed)), Times.Once);
    }

    [Fact]
    public async Task CloseIssueAsync_NullIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.CloseIssueAsync(default, CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier.Value");
    }

    [Fact]
    public async Task CloseIssueAsync_NonNumericIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.CloseIssueAsync("not-a-number", CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier");
    }

    [Fact]
    public async Task RemoveLabelAsync_CallsOctokitRemoveFromIssue()
    {
        var mockLabels = LabelsClient();
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        await _provider.RemoveLabelAsync("42", "agent:state:in-progress", CancellationToken.None);

        mockLabels.Verify(l => l.RemoveFromIssue("owner", "repo", 42, "agent:state:in-progress"), Times.Once);
    }

    [Fact]
    public async Task RemoveLabelAsync_LabelNotPresent_DoesNotThrow()
    {
        var mockLabels = LabelsClient();
        mockLabels.Setup(l => l.RemoveFromIssue("owner", "repo", 42, "agent:next"))
            .ThrowsAsync(new NotFoundException("Not found", System.Net.HttpStatusCode.NotFound));
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var act = () => _provider.RemoveLabelAsync("42", "agent:next", CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RemoveLabelAsync_NullIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.RemoveLabelAsync(default, "label", CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier.Value");
    }

    [Fact]
    public async Task RemoveLabelAsync_NonNumericIdentifier_ThrowsArgumentException()
    {
        var act = () => _provider.RemoveLabelAsync("abc", "label", CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier");
    }

    /// <summary>A label client whose repository has <paramref name="existing"/>.</summary>
    private static Mock<IIssuesLabelsClient> LabelsClient(params Label[] existing)
    {
        var labels = new Mock<IIssuesLabelsClient>();
        labels.Setup(l => l.GetAllForRepository("owner", "repo")).ReturnsAsync(existing);
        return labels;
    }

    private static Label ExistingLabel(string name, string color, string? description) => new(0, string.Empty, name, color, string.Empty, description, false);

    [Fact]
    public async Task EnsureAgentLabelsAsync_CreatesTheNamedLabels_AndNoOthers()
    {
        var mockLabels = LabelsClient();
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await _provider.EnsureAgentLabelsAsync(
            new HashSet<string> { AgentLabels.Next, AgentLabels.Done, "not-an-agent-label" }, CancellationToken.None);

        result.Should().BeTrue();
        mockLabels.Verify(l => l.Create("owner", "repo", It.Is<NewLabel>(nl =>
            nl.Name == "agent:next" && nl.Color == "0e8a16" && nl.Description.StartsWith("Add this to start"))), Times.Once);
        mockLabels.Verify(l => l.Create("owner", "repo", It.Is<NewLabel>(nl =>
            nl.Name == "agent:state:done" && nl.Color == "0075ca" && nl.Description.StartsWith("Set by the pipeline"))), Times.Once);
        mockLabels.Verify(l => l.Create("owner", "repo", It.IsAny<NewLabel>()), Times.Exactly(2));
    }

    [Fact]
    public async Task EnsureAgentLabelsAsync_WhenALabelIsCreatedMeanwhile_ReturnsTrue()
    {
        var mockLabels = LabelsClient();
        mockLabels.Setup(l => l.Create("owner", "repo", It.IsAny<NewLabel>()))
            .ThrowsAsync(new ApiValidationException());
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await _provider.EnsureAgentLabelsAsync(AgentLabels.All, CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task EnsureAgentLabelsAsync_DescribesALabelGitHubCreatedItself_AndLeavesADescribedOneAlone()
    {
        var mockLabels = LabelsClient(
            ExistingLabel(AgentLabels.Epic, "ededed", null),
            ExistingLabel(AgentLabels.Next, "ff00ff", "Our own words"));
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await _provider.EnsureAgentLabelsAsync(
            new HashSet<string> { AgentLabels.Epic, AgentLabels.Next }, CancellationToken.None);

        result.Should().BeTrue();
        mockLabels.Verify(l => l.Update("owner", "repo", AgentLabels.Epic, It.Is<LabelUpdate>(u =>
            u.Name == AgentLabels.Epic && u.Color == "7057ff" && u.Description.Length > 0)), Times.Once);
        mockLabels.Verify(l => l.Update("owner", "repo", AgentLabels.Next, It.IsAny<LabelUpdate>()), Times.Never);
        mockLabels.Verify(l => l.Create("owner", "repo", It.IsAny<NewLabel>()), Times.Never);
    }

    [Fact]
    public async Task EnsureAgentLabelsAsync_WhenAnExistingLabelCannotBeDescribed_ReturnsTrue()
    {
        var mockLabels = LabelsClient(ExistingLabel(AgentLabels.Epic, "ededed", ""));
        mockLabels.Setup(l => l.Update("owner", "repo", AgentLabels.Epic, It.IsAny<LabelUpdate>()))
            .ThrowsAsync(new NotFoundException("Not found", System.Net.HttpStatusCode.NotFound));
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await _provider.EnsureAgentLabelsAsync(new HashSet<string> { AgentLabels.Epic }, CancellationToken.None);

        result.Should().BeTrue("the label exists, which is what the pipeline needs");
    }

    [Fact]
    public async Task EnsureAgentLabelsAsync_ReturnsFalse_WhenLabelCreationFails()
    {
        var mockLabels = LabelsClient();
        // Use NotFoundException (not retried by resilience pipeline) to avoid exponential backoff delays.
        mockLabels.Setup(l => l.Create("owner", "repo", It.Is<NewLabel>(nl => nl.Name == "agent:next")))
            .ThrowsAsync(new NotFoundException("Not found", System.Net.HttpStatusCode.NotFound));
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await _provider.EnsureAgentLabelsAsync(AgentLabels.All, CancellationToken.None);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task ValidateAsync_Success_DoesNotThrow()
    {
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ReturnsAsync(CreateMockRepository());
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);

        await _provider.Invoking(p => p.ValidateAsync(CancellationToken.None)).Should().NotThrowAsync();
        mockRepos.Verify(r => r.Get("owner", "repo"), Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_AuthorizationException_ThrowsUserFriendlyMessage()
    {
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ThrowsAsync(new AuthorizationException());
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);

        var act = () => _provider.ValidateAsync(CancellationToken.None);
        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Message.Should().Contain("Authentication failed: installation token was rejected");
    }

    [Fact]
    public async Task ValidateAsync_NotFoundException_ThrowsUserFriendlyMessage()
    {
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ThrowsAsync(new NotFoundException("Not found", System.Net.HttpStatusCode.NotFound));
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);

        var act = () => _provider.ValidateAsync(CancellationToken.None);
        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Message.Should().Contain("Repository not found or app lacks access");
    }

    [Fact]
    public async Task ValidateAsync_PrivateKeyDecodeFailure_ThrowsUserFriendlyMessage()
    {
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ThrowsAsync(
            new GitHubAuthException(GitHubAuthErrorKind.PrivateKeyDecodeFailure, "Failed to decode private key from base64"));
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);

        var act = () => _provider.ValidateAsync(CancellationToken.None);
        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Message.Should().Contain("Invalid private key: could not decode from base64");
    }

    [Fact]
    public async Task ValidateAsync_TokenExchangeFailure_ThrowsUserFriendlyMessage()
    {
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ThrowsAsync(
            new GitHubAuthException(GitHubAuthErrorKind.TokenExchangeFailure, "token exchange failed", new Exception("bad credentials")));
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);

        var act = () => _provider.ValidateAsync(CancellationToken.None);
        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Message.Should().Contain("Authentication failed: bad credentials");
    }

    [Fact]
    public async Task InitializeAsync_Success_ReturnsTrue()
    {
        IIssueProvider provider = _provider;
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ReturnsAsync(CreateMockRepository());
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);
        var mockLabels = LabelsClient();
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await provider.InitializeAsync(AgentLabels.All, CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task InitializeAsync_LabelCreationFails_ReturnsFalse()
    {
        IIssueProvider provider = _provider;
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ReturnsAsync(CreateMockRepository());
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);
        var mockLabels = LabelsClient();
        // Use NotFoundException (not retried by resilience pipeline) to avoid exponential backoff delays.
        // The test verifies graceful handling of label creation failure, not retry behavior.
        mockLabels.Setup(l => l.Create("owner", "repo", It.IsAny<NewLabel>()))
            .ThrowsAsync(new NotFoundException("Label endpoint not found", System.Net.HttpStatusCode.NotFound));
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result = await provider.InitializeAsync(AgentLabels.All, CancellationToken.None);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task InitializeAsync_CredentialFailure_Throws()
    {
        IIssueProvider provider = _provider;
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ThrowsAsync(new AuthorizationException());
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);

        Func<Task> act = async () => await provider.InitializeAsync(AgentLabels.All, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Authentication failed*");
    }

    [Fact]
    public async Task InitializeAsync_IsIdempotent_SecondCallSucceeds()
    {
        IIssueProvider provider = _provider;
        var mockRepos = new Mock<IRepositoriesClient>();
        mockRepos.Setup(r => r.Get("owner", "repo")).ReturnsAsync(CreateMockRepository());
        _mockClient.Setup(c => c.Repository).Returns(mockRepos.Object);
        var mockLabels = LabelsClient();
        _mockIssues.Setup(i => i.Labels).Returns(mockLabels.Object);

        var result1 = await provider.InitializeAsync(AgentLabels.All, CancellationToken.None);
        // Second call — labels already exist (ApiValidationException)
        mockLabels.Setup(l => l.Create("owner", "repo", It.IsAny<NewLabel>()))
            .ThrowsAsync(new ApiValidationException());
        var result2 = await provider.InitializeAsync(AgentLabels.All, CancellationToken.None);

        result1.Should().BeTrue();
        result2.Should().BeTrue();
    }

    private static Repository CreateMockRepository()
    {
#pragma warning disable SYSLIB0050 // FormatterServices is obsolete — used only in tests to create uninitialized Octokit objects
        return (Repository)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Repository));
#pragma warning restore SYSLIB0050
    }

    // ── IsIssueClosedAsync ───────────────────────────────────────────────────────────

    [Fact]
    public async Task IsIssueClosedAsync_ClosedIssue_ReturnsTrue()
    {
        var closedIssue = CreateOctokitIssue(77, "Closed dep", body: null, labels: [], state: ItemState.Closed);
        _mockIssues.Setup(i => i.Get("owner", "repo", 77)).ReturnsAsync(closedIssue);

        var result = await _provider.IsIssueClosedAsync("77", CancellationToken.None);

        result.Should().BeTrue("closed issue must be reported as closed");
    }

    [Fact]
    public async Task IsIssueClosedAsync_OpenIssue_ReturnsFalse()
    {
        var openIssue = CreateOctokitIssue(78, "Open dep", body: null, labels: [], state: ItemState.Open);
        _mockIssues.Setup(i => i.Get("owner", "repo", 78)).ReturnsAsync(openIssue);

        var result = await _provider.IsIssueClosedAsync("78", CancellationToken.None);

        result.Should().BeFalse("open issue must not be reported as closed");
    }

    [Fact]
    public async Task IsIssueClosedAsync_NotFoundException_ReturnsFalse()
    {
        // Deleted or inaccessible issues should not block dependency resolution.
        // NotFoundException is not retried by the resilience pipeline, so this exercises
        // the dedicated catch branch in IsIssueClosedAsync (returns false rather than throwing).
        _mockIssues.Setup(i => i.Get("owner", "repo", 999))
            .ThrowsAsync(new NotFoundException("Issue not found", System.Net.HttpStatusCode.NotFound));

        var result = await _provider.IsIssueClosedAsync("999", CancellationToken.None);

        result.Should().BeFalse("a not-found issue is treated as unresolved (safe default)");
    }

    [Fact]
    public async Task IsIssueClosedAsync_RateLimitExceeded_WrapsAsCustomException()
    {
        // Mirrors ListOpenIssuesAsync_RateLimitException_WrapsAsCustomException pattern.
        // Use a reset time in the past so the resilience pipeline's retry delay falls through
        // to default exponential backoff (~seconds) rather than waiting minutes.
        var resetTime = DateTimeOffset.UtcNow.AddSeconds(-1);
        var resetUnix = resetTime.ToUnixTimeSeconds().ToString();
        var headers = new Dictionary<string, string>
        {
            { "X-RateLimit-Limit", "5000" },
            { "X-RateLimit-Remaining", "0" },
            { "X-RateLimit-Reset", resetUnix }
        };
        var rateLimit = new RateLimit(5000, 0, resetTime.ToUnixTimeSeconds());
        var apiInfo = new ApiInfo(new Dictionary<string, Uri>(), new List<string>(), new List<string>(),
            string.Empty, rateLimit);
        var response = new Mock<Octokit.IResponse>();
        response.Setup(r => r.StatusCode).Returns(System.Net.HttpStatusCode.Forbidden);
        response.Setup(r => r.Headers).Returns(headers);
        response.Setup(r => r.Body).Returns("");
        response.Setup(r => r.ContentType).Returns("application/json");
        response.Setup(r => r.ApiInfo).Returns(apiInfo);

        _mockIssues.Setup(i => i.Get("owner", "repo", 42))
            .ThrowsAsync(new Octokit.RateLimitExceededException(response.Object));

        var act = () => _provider.IsIssueClosedAsync("42", CancellationToken.None);

        var ex = await act.Should().ThrowAsync<CodingAgent.Pipeline.Models.RateLimitExceededException>();
        ex.Which.ResetAt.Should().BeCloseTo(resetTime, TimeSpan.FromSeconds(2));
        ex.Which.InnerException.Should().BeOfType<Octokit.RateLimitExceededException>();
    }

    // NOTE: [RES-03] Add tests for AbuseException wrapping — both RetryAfterSeconds.HasValue and fallback branches are untested (review finding #5)

    // ── ListClosedIssuesAsync pagination guards ──────────────────────────────────────

    // TODO: Add a test verifying that a non-null `since` value is correctly propagated to the
    // RepositoryIssueRequest.Since field inside ListClosedIssuesAsync. All three guard tests below
    // pass since=null, so the Since assignment (the only behavioural difference from the open path)
    // is not currently exercised. [WARNING — TestQualityReviewer]

    // TODO: Add a test for ListClosedIssuesAsync that verifies the HasMore-with-PR-filtering edge
    // case: a next page exists but the filtered count is below pageSize (mirrors
    // ListOpenIssuesAsync_HasMore_TrueDespitePrFiltering). Without it,
    // a regression in EnumerateIssuesAsync that broke only the closed path would go undetected.
    // [WARNING — TestQualityReviewer]

    [Fact]
    public async Task ListClosedIssuesAsync_InvalidPage_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _provider.ListClosedIssuesAsync(0, 10, null, null, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListClosedIssuesAsync_InvalidPageSize_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _provider.ListClosedIssuesAsync(1, 0, null, null, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListClosedIssuesAsync_PageSizeExceedsMax_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _provider.ListClosedIssuesAsync(1, 101, null, null, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private static Issue CreateOctokitIssue(int number, string title, string? body, string[] labels,
        ItemState state = ItemState.Open)
    {
        var labelObjects = labels.Select(name =>
            new Label(0, string.Empty, name, "000000", string.Empty, "description", false)).ToList();

        return new Issue(
            url: string.Empty,
            htmlUrl: string.Empty,
            commentsUrl: string.Empty,
            eventsUrl: string.Empty,
            number: number,
            state: state,
            title: title,
            body: body,
            closedBy: null,
            user: null,
            labels: labelObjects.AsReadOnly(),
            assignee: null,
            assignees: null,
            milestone: null,
            comments: 0,
            pullRequest: null,
            closedAt: null,
            createdAt: DateTimeOffset.UtcNow,
            updatedAt: null,
            id: number,
            nodeId: string.Empty,
            locked: false,
            repository: null,
            reactions: null,
            activeLockReason: null,
            stateReason: null
        );
    }
}
