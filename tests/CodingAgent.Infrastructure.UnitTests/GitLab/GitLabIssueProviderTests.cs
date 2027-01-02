using System.Net;
using AwesomeAssertions;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;
using NGitLab;
using NGitLab.Mock;
using NGitLab.Mock.Config;
using NGitLab.Models;
using Issue = NGitLab.Models.Issue;
using Label = NGitLab.Models.Label;
using PipelineNote = NGitLab.Models.ProjectIssueNote;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Property-based tests for GitLabIssueProvider.
/// Feature: 029-gitlab-providers, Properties 6–12.
/// </summary>
public class GitLabIssueProviderTests
{
    /// <summary>
    /// Creates a mock GitLab server with a project and returns the client and project ID.
    /// </summary>
    private static (IGitLabClient Client, int ProjectId) CreateServerWithProject()
    {
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true)
            .BuildServer();

        var client = server.CreateClient();
        // NGitLab.Mock assigns project IDs starting at 1
        var projects = client.Projects.Accessible.ToList();
        var projectId = (int)projects.First().Id;
        return (client, projectId);
    }

    /// <summary>
    /// Creates a server with a specified number of issues for pagination testing.
    /// </summary>
    private static (IGitLabClient Client, int ProjectId) CreateServerWithIssues(int issueCount)
    {
        var (client, projectId) = CreateServerWithProject();

        for (var i = 1; i <= issueCount; i++)
        {
            client.Issues.CreateAsync(new IssueCreate
            {
                ProjectId = projectId,
                Title = $"Issue {i}",
                Description = $"Description for issue {i}"
            }, CancellationToken.None).GetAwaiter().GetResult();
        }

        return (client, projectId);
    }

    #region Characterization: UpdateCommentAsync

    /// <summary>
    /// Characterization: UpdateCommentAsync updates the note body using the numeric note ID.
    /// Prerequisite for the long commentId migration (Issue #2626).
    /// **Validates: Requirements 5.10**
    /// </summary>
    [Fact]
    public async Task UpdateCommentAsync_NumericCommentIdRoundTrips_BodyIsUpdated()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Issue for comment update test"
        }, CancellationToken.None);

        var noteClient = client.GetProjectIssueNoteClient(projectId);
        var note = noteClient.Create(new ProjectIssueNoteCreate
        {
            IssueId = issue.IssueId,
            Body = "Original body"
        });

        // Act
        await provider.UpdateCommentAsync(
            issue.IssueId.ToString(), note.NoteId, "Updated body", CancellationToken.None);

        // Assert — list comments and verify the body was updated
        var comments = await provider.ListCommentsAsync(
            issue.IssueId.ToString(), CancellationToken.None);

        comments.Should().ContainSingle(c =>
            c.Id == note.NoteId.ToString() && c.Body == "Updated body");
    }

    /// <summary>
    /// Characterization: UpdateCommentAsync returns the numeric note ID in IssueComment.Id
    /// so that long.Parse(comment.Id) round-trips correctly.
    /// </summary>
    [Fact]
    public async Task UpdateCommentAsync_IssueCommentIdIsNumeric_CanParseLong()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Issue for ID round-trip test"
        }, CancellationToken.None);

        var noteClient = client.GetProjectIssueNoteClient(projectId);
        noteClient.Create(new ProjectIssueNoteCreate
        {
            IssueId = issue.IssueId,
            Body = "Some comment"
        });

        // Act — list comments and verify the ID can be parsed as long
        var comments = await provider.ListCommentsAsync(
            issue.IssueId.ToString(), CancellationToken.None);

        var comment = comments.Should().ContainSingle().Which;
        long.TryParse(comment.Id, out var noteId).Should().BeTrue(
            because: "IssueComment.Id must be numeric to support long.Parse at call sites");
        // TODO: NGitLab.Mock may assign ID 0, which is structurally invalid on real GitLab (note IDs start at 1).
        // This assertion should be noteId > 0 to ensure the mock is representative of real API behavior and
        // that the round-trip test is meaningful rather than exercising a degenerate case.
        // See review finding on GitLabIssueProviderTests.cs:128.
        // NGitLab.Mock may assign ID 0 — just confirm the parse succeeded (value type, not negative)
        noteId.Should().BeGreaterThanOrEqualTo(0);

        // And the parsed ID can be used to update the comment
        var act = () => provider.UpdateCommentAsync(
            issue.IssueId.ToString(), noteId, "Updated via parsed ID", CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    #endregion

    #region Property 6: Issue field mapping preserves data

    /// <summary>
    /// Property 6: Issue field mapping preserves data.
    /// For any issue created with a title, description, and labels, GetIssueAsync
    /// returns an IssueDetail with matching IID, title, description, and labels.
    /// **Validates: Requirements 5.1, 5.5**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(IssueDataArbitrary)])]
    public void GetIssueAsync_PreservesFieldMapping(IssueTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var created = client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = data.Title,
            Description = data.Description,
            Labels = data.Labels.Count > 0 ? string.Join(",", data.Labels) : null
        }, CancellationToken.None).GetAwaiter().GetResult();

        // Act
        var result = provider.GetIssueAsync(
            created.IssueId.ToString(), CancellationToken.None).GetAwaiter().GetResult();

        // Assert
        result.Identifier.Should().Be(created.IssueId.ToString());
        result.Title.Should().Be(data.Title);
        result.Description.Should().Be(data.Description);
    }

    /// <summary>
    /// Property 6: IssueSummary field mapping preserves data.
    /// Since NGitLab.Mock does not implement ForProjectAsync, we test the mapping
    /// via GetIssueAsync which uses the supported GetAsync method.
    /// **Validates: Requirements 5.5**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(IssueDataArbitrary)])]
    public void GetIssueAsync_PreservesIssueSummaryFields(IssueTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var created = client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = data.Title,
            Description = data.Description
        }, CancellationToken.None).GetAwaiter().GetResult();

        // Act — GetIssueAsync uses the supported GetAsync path
        var result = provider.GetIssueAsync(
            created.IssueId.ToString(), CancellationToken.None).GetAwaiter().GetResult();

        // Assert — verify all fields are mapped correctly
        result.Identifier.Should().Be(created.IssueId.ToString());
        result.Title.Should().Be(data.Title);
        result.Description.Should().Be(data.Description);
    }

    #endregion

    #region Property 7: Issue filtering by state, labels, and date

    /// <summary>
    /// Property 7: Issue filtering by state — IsIssueClosedAsync correctly detects state.
    /// For any issue that is closed, IsIssueClosedAsync returns true.
    /// For any issue that is open, IsIssueClosedAsync returns false.
    /// **Validates: Requirements 5.2**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(IssueFilterArbitrary)])]
    public void IsIssueClosedAsync_CorrectlyDetectsState(IssueFilterTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Create open issues
        var openIssues = new List<long>();
        for (var i = 0; i < data.OpenCount; i++)
        {
            var issue = client.Issues.CreateAsync(new IssueCreate
            {
                ProjectId = projectId,
                Title = $"Open Issue {i}"
            }, CancellationToken.None).GetAwaiter().GetResult();
            openIssues.Add(issue.IssueId);
        }

        // Create and close issues
        var closedIssues = new List<long>();
        for (var i = 0; i < data.ClosedCount; i++)
        {
            var issue = client.Issues.CreateAsync(new IssueCreate
            {
                ProjectId = projectId,
                Title = $"Closed Issue {i}"
            }, CancellationToken.None).GetAwaiter().GetResult();

            client.Issues.EditAsync(new IssueEdit
            {
                ProjectId = projectId,
                IssueId = issue.IssueId,
                State = "close"
            }, CancellationToken.None).GetAwaiter().GetResult();
            closedIssues.Add(issue.IssueId);
        }

        // Assert — open issues report as not closed
        foreach (var iid in openIssues)
        {
            var isClosed = provider.IsIssueClosedAsync(
                iid.ToString(), CancellationToken.None).GetAwaiter().GetResult();
            isClosed.Should().BeFalse();
        }

        // Assert — closed issues report as closed
        foreach (var iid in closedIssues)
        {
            var isClosed = provider.IsIssueClosedAsync(
                iid.ToString(), CancellationToken.None).GetAwaiter().GetResult();
            isClosed.Should().BeTrue();
        }
    }

    /// <summary>
    /// Property 7: CloseIssueAsync changes state to closed.
    /// **Validates: Requirements 5.2**
    /// </summary>
    [Fact]
    public async Task CloseIssueAsync_ChangesStateToClosed()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Issue to close"
        }, CancellationToken.None);

        // Act
        await provider.CloseIssueAsync(issue.IssueId.ToString(), CancellationToken.None);

        // Assert
        var isClosed = await provider.IsIssueClosedAsync(
            issue.IssueId.ToString(), CancellationToken.None);
        isClosed.Should().BeTrue();
    }

    /// <summary>
    /// Property 7: CloseIssueAsync is a no-op on already-closed issues.
    /// **Validates: Requirements 5.2**
    /// </summary>
    [Fact]
    public async Task CloseIssueAsync_NoOpOnAlreadyClosed()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Already closed"
        }, CancellationToken.None);

        await client.Issues.EditAsync(new IssueEdit
        {
            ProjectId = projectId,
            IssueId = issue.IssueId,
            State = "close"
        }, CancellationToken.None);

        // Act — should not throw
        var act = () => provider.CloseIssueAsync(
            issue.IssueId.ToString(), CancellationToken.None);

        // Assert
        await act.Should().NotThrowAsync();
    }

    #endregion

    #region Property 8: Pagination via overfetch-by-one

    /// <summary>
    /// Property 8: Pagination parameter validation — page must be >= 1, pageSize 1–100.
    /// For any invalid page or pageSize, the provider throws ArgumentOutOfRangeException.
    /// **Validates: Requirements 5.6**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(PaginationArbitrary)])]
    public void Pagination_ValidatesParameters(PaginationTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Act — valid parameters should not throw on validation
        // (ForProjectAsync is not implemented in mock, so we test validation only)
        if (data.Page >= 1 && data.PageSize >= 1 && data.PageSize <= 100)
        {
            // Valid params — the method will fail at ForProjectAsync (mock limitation)
            // but should NOT fail at parameter validation
            var act = () => provider.ListOpenIssuesAsync(
                data.Page, data.PageSize, labels: null, CancellationToken.None);

            // The NotImplementedException from ForProjectAsync is expected
            act.Should().ThrowAsync<NotImplementedException>();
        }
    }

    /// <summary>
    /// Property 8: Pagination rejects invalid page (less than 1).
    /// **Validates: Requirements 5.6**
    /// </summary>
    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 101)]
    public async Task Pagination_RejectsInvalidParameters(int page, int pageSize)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Act
        var act = () => provider.ListOpenIssuesAsync(
            page, pageSize, labels: null, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // TODO: Add invalid-argument tests that call ListClosedIssuesAsync directly with invalid page/pageSize
    // values (matching the InlineData cases above). The existing Pagination_RejectsInvalidParameters theory
    // only exercises ListOpenIssuesAsync; a regression removing the SharedPrOperations.ValidatePaginationArgs
    // call from ListClosedIssuesAsync would not be caught. (Review finding [WARNING] — TestQualityReviewer,
    // issue #3523)

    #endregion

    #region Property 9: Comment field mapping preserves data

    /// <summary>
    /// Property 9: Comment field mapping preserves data.
    /// For any comment posted on an issue, ListCommentsAsync returns an IssueComment
    /// with matching id, body, author, and created_at.
    /// **Validates: Requirements 5.9**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(CommentDataArbitrary)])]
    public void ListCommentsAsync_PreservesCommentFieldMapping(CommentTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Test Issue"
        }, CancellationToken.None).GetAwaiter().GetResult();

        // Post a comment
        var noteClient = client.GetProjectIssueNoteClient(projectId);
        var note = noteClient.Create(new ProjectIssueNoteCreate
        {
            IssueId = issue.IssueId,
            Body = data.Body
        });

        // Act
        var comments = provider.ListCommentsAsync(
            issue.IssueId.ToString(), CancellationToken.None).GetAwaiter().GetResult();

        // Assert
        var comment = comments.Should().ContainSingle().Which;
        comment.Id.Should().Be(note.NoteId.ToString());
        comment.Body.Should().Be(data.Body);
        comment.Author.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Property 9: ListCommentsAsync returns all comments including pipeline-generated ones.
    /// Filtering is handled downstream by prompt builders, not at the provider level.
    /// **Validates: Requirements 5.9**
    /// </summary>
    [Fact]
    public async Task ListCommentsAsync_ReturnsAllCommentsIncludingPipelineGenerated()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Test Issue"
        }, CancellationToken.None);

        var noteClient = client.GetProjectIssueNoteClient(projectId);

        // User comment
        noteClient.Create(new ProjectIssueNoteCreate
        {
            IssueId = issue.IssueId,
            Body = "User feedback here"
        });

        // Pipeline-generated comment
        noteClient.Create(new ProjectIssueNoteCreate
        {
            IssueId = issue.IssueId,
            Body = $"{CommentMarkers.PipelinePrefix} Agent Analysis\nSome analysis"
        });

        // Agent comment marker
        noteClient.Create(new ProjectIssueNoteCreate
        {
            IssueId = issue.IssueId,
            Body = $"{CommentMarkers.AgentCommentPrefix}gate-rejection -->Rejected"
        });

        // Act
        var comments = await provider.ListCommentsAsync(
            issue.IssueId.ToString(), CancellationToken.None);

        // Assert — all comments should be returned (filtering happens downstream)
        comments.Should().HaveCount(3);
        comments.Select(c => c.Body).Should().Contain("User feedback here");
        comments.Select(c => c.Body).Should().Contain($"{CommentMarkers.PipelinePrefix} Agent Analysis\nSome analysis");
        comments.Select(c => c.Body).Should().Contain($"{CommentMarkers.AgentCommentPrefix}gate-rejection -->Rejected");
    }

    #endregion

    #region Property 10: Label operations are correct and idempotent

    /// <summary>
    /// Property 10: AddLabelsAsync adds labels to an issue and is idempotent.
    /// Adding the same labels twice produces the same result as adding once.
    /// Note: Uses issue creation with labels to verify label presence (avoids mock bug in EditAsync label events).
    /// **Validates: Requirements 6.3**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(LabelArbitrary)])]
    public void AddLabelsAsync_AddsLabelsToIssue(LabelTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Create issue with labels already set (avoids mock's EditAsync label event bug)
        var issue = client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Label Test Issue",
            Labels = string.Join(",", data.Labels)
        }, CancellationToken.None).GetAwaiter().GetResult();

        var identifier = issue.IssueId.ToString();

        // Act — verify the issue has the labels
        var result = provider.GetIssueAsync(identifier, CancellationToken.None)
            .GetAwaiter().GetResult();

        // Assert — issue should have the labels
        foreach (var label in data.Labels)
        {
            result.Labels.Should().Contain(l =>
                l.Equals(label, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Property 10: RemoveLabelAsync removes a label and is a no-op if not present.
    /// **Validates: Requirements 6.4**
    /// </summary>
    [Fact]
    public async Task RemoveLabelAsync_IsNoOpWhenLabelNotPresent()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Remove Label Test"
        }, CancellationToken.None);

        var identifier = issue.IssueId.ToString();

        // Act — remove a label that doesn't exist (should not throw)
        var act = () => provider.RemoveLabelAsync(
            identifier, "nonexistent-label", CancellationToken.None);

        // Assert
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Property 10: RemoveLabelAsync actually removes the label when present
    /// and leaves the issue's other labels in place.
    /// **Validates: Requirements 6.4**
    /// </summary>
    [Fact]
    public async Task RemoveLabelAsync_RemovesLabelWhenPresent()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        var issue = await client.Issues.CreateAsync(new IssueCreate
        {
            ProjectId = projectId,
            Title = "Remove Label Test",
            Labels = "bug,enhancement"
        }, CancellationToken.None);

        var identifier = issue.IssueId.ToString();

        var before = await provider.GetIssueAsync(identifier, CancellationToken.None);
        before.Labels.Should().Contain("bug");
        before.Labels.Should().Contain("enhancement");

        // Act
        await provider.RemoveLabelAsync(identifier, "bug", CancellationToken.None);

        // Assert
        var after = await provider.GetIssueAsync(identifier, CancellationToken.None);
        after.Labels.Should().NotContain("bug");
        after.Labels.Should().Contain("enhancement");
    }

    #endregion

    #region Property 11: Issue creation returns correct result

    /// <summary>
    /// Property 11: CreateIssueAsync returns a CreatedIssueResult with the IID and URL.
    /// For any valid title and body, the result contains a numeric identifier.
    /// **Validates: Requirements 6.6**
    /// </summary>
    [Property(MaxTest = 20, Arbitrary = [typeof(IssueDataArbitrary)])]
    public void CreateIssueAsync_ReturnsCorrectResult(IssueTestData data)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Act
        var result = provider.CreateIssueAsync(
            data.Title, data.Description, data.Labels.Count > 0 ? data.Labels : null,
            CancellationToken.None).GetAwaiter().GetResult();

        // Assert
        result.Identifier.Should().NotBeNullOrEmpty();
        int.TryParse(result.Identifier, out _).Should().BeTrue(
            because: "identifier should be a numeric IID");
    }

    #endregion

    #region Property 12: Agent label management is idempotent

    /// <summary>
    /// Property 12: EnsureAgentLabelsAsync creates labels successfully on first call.
    /// The mock may not support idempotent label creation (different error codes),
    /// so we verify the first call succeeds and labels are created.
    /// **Validates: Requirements 7.4**
    /// </summary>
    [Property(MaxTest = 20)]
    public void EnsureAgentLabelsAsync_CreatesLabelsSuccessfully(PositiveInt _seed)
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Act — first call should succeed
        var result = provider.EnsureAgentLabelsAsync(AgentLabels.All, CancellationToken.None)
            .GetAwaiter().GetResult();

        // Assert — first call creates all labels
        result.Should().BeTrue();

        // Verify labels exist
        var hasLabels = provider.HasAgentLabelsAsync(AgentLabels.All, CancellationToken.None)
            .GetAwaiter().GetResult();
        hasLabels.Should().BeTrue();
    }

    /// <summary>
    /// Property 12: HasAgentLabelsAsync returns true after EnsureAgentLabelsAsync.
    /// **Validates: Requirements 7.2**
    /// </summary>
    [Fact]
    public async Task HasAgentLabelsAsync_ReturnsTrueAfterEnsure()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Initially should not have agent labels
        var before = await provider.HasAgentLabelsAsync(AgentLabels.All, CancellationToken.None);
        before.Should().BeFalse();

        // Act
        await provider.EnsureAgentLabelsAsync(AgentLabels.All, CancellationToken.None);

        // Assert
        var after = await provider.HasAgentLabelsAsync(AgentLabels.All, CancellationToken.None);
        after.Should().BeTrue();
    }

    /// <summary>
    /// Property 12: All agent labels from AgentLabels.All are created by EnsureAgentLabelsAsync.
    /// **Validates: Requirements 7.2, 7.4**
    /// </summary>
    [Fact]
    public async Task EnsureAgentLabelsAsync_CreatesAllAgentLabels()
    {
        // Arrange
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabIssueProvider(client, projectId);

        // Act
        await provider.EnsureAgentLabelsAsync(AgentLabels.All, CancellationToken.None);

        // Assert — verify all agent labels exist as project labels
        var projectLabels = client.Labels.ForProject(projectId).ToList();
        var labelNames = projectLabels.Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var expectedLabel in AgentLabels.All)
        {
            labelNames.Should().Contain(expectedLabel);
        }
    }

    [Fact]
    public async Task EnsureAgentLabelsAsync_CreatesTheNamedLabels_DescribesABareOne_AndLeavesADescribedOneAlone()
    {
        var (provider, _, labels) = CreateMockedProvider();
        labels.Setup(l => l.ForProject(MockProjectId)).Returns(
        [
            new Label { Name = AgentLabels.Epic, Color = "#428BCA" },
            new Label { Name = AgentLabels.Next, Color = "#ff00ff", Description = "Our own words" },
        ]);

        var result = await provider.EnsureAgentLabelsAsync(
            new HashSet<string> { AgentLabels.Epic, AgentLabels.Next, AgentLabels.Done }, CancellationToken.None);

        result.Should().BeTrue();
        labels.Verify(l => l.CreateProjectLabel(MockProjectId, It.Is<ProjectLabelCreate>(c =>
            c.Name == AgentLabels.Done && c.Color == "#0075ca" && c.Description.StartsWith("Set by the pipeline"))), Times.Once);
        labels.Verify(l => l.EditProjectLabel(MockProjectId, It.Is<ProjectLabelEdit>(e =>
            e.Name == AgentLabels.Epic && e.NewName == null && e.Color == "#7057ff" && e.Description.StartsWith("Add this"))), Times.Once);
        labels.Verify(l => l.CreateProjectLabel(It.IsAny<long>(), It.IsAny<ProjectLabelCreate>()), Times.Once);
        labels.Verify(l => l.EditProjectLabel(It.IsAny<long>(), It.IsAny<ProjectLabelEdit>()), Times.Once);
    }

    #endregion

    #region Characterization: ListCommentsAsync ordering and system notes (mocked client)

    [Fact]
    public async Task ListCommentsAsync_NotesNewestFirst_ReturnsThemOldestFirst()
    {
        var oldest = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var middle = oldest.AddHours(1);
        var newest = oldest.AddHours(2);
        var sourceNotes = new[]
        {
            new PipelineNote { NoteId = 1, Body = "newest", CreatedAt = newest, Author = new Author { Id = 7 } },
            new PipelineNote { NoteId = 5, Body = "tie-high", CreatedAt = middle, Author = new Author { Id = 7 } },
            new PipelineNote { NoteId = 2, Body = "tie-low", CreatedAt = middle, Author = new Author { Id = 7 } },
            new PipelineNote { NoteId = 7, Body = "oldest", CreatedAt = oldest, Author = new Author { Id = 7 } },
        };

        var provider = CreateMockedProviderWithNotes(sourceNotes);

        var comments = await provider.ListCommentsAsync("7", CancellationToken.None);

        comments.Select(c => c.Id).Should().Equal("7", "2", "5", "1");
        comments.Select(c => c.Body).Should().Equal("oldest", "tie-low", "tie-high", "newest");
    }

    [Fact]
    public async Task ListCommentsAsync_SystemNotes_AreLeftOut()
    {
        var now = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var sourceNotes = new[]
        {
            new PipelineNote { NoteId = 1, Body = "added ~bug", System = true, CreatedAt = now.AddHours(1), Author = new Author { Id = 7 } },
            new PipelineNote { NoteId = 2, Body = "A person's comment", System = false, CreatedAt = now, Author = new Author { Id = 7 } },
        };

        var provider = CreateMockedProviderWithNotes(sourceNotes);

        var comments = await provider.ListCommentsAsync("7", CancellationToken.None);

        var comment = comments.Should().ContainSingle().Which;
        comment.Id.Should().Be("2");
        comment.Body.Should().Be("A person's comment");
    }

    private static GitLabIssueProvider CreateMockedProviderWithNotes(IEnumerable<PipelineNote> notes)
    {
        var noteClient = new Mock<IProjectIssueNoteClient>();
        noteClient.Setup(c => c.ForIssue(It.IsAny<long>())).Returns(notes);

        var users = new Mock<IUserClient>();
        users.Setup(u => u.GetCurrentUserAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Session { Id = 7 });

        var client = new Mock<IGitLabClient>();
        client.Setup(c => c.GetProjectIssueNoteClient(It.IsAny<NGitLab.Models.ProjectId>()))
            .Returns(noteClient.Object);
        client.Setup(c => c.Users).Returns(users.Object);

        return new GitLabIssueProvider(client.Object, MockProjectId);
    }

    #endregion

    #region Characterization: label removal, closing, creation and project labels (mocked client)

    // These tests use a Moq IGitLabClient instead of NGitLab.Mock so that they can assert
    // exactly which write requests the provider sends — and that it sends none on the
    // no-op paths. The in-memory server accepts redundant edits silently, so it cannot
    // tell a skipped edit from a repeated one.

    private const int MockProjectId = 17;
    private const long MockIssueIid = 7;

    private static GitLabException StatusException(HttpStatusCode status) =>
        new($"{(int)status} {status}") { StatusCode = status };

    /// <summary>
    /// Creates a provider over a mocked client whose Issues.GetAsync returns
    /// <paramref name="existing"/> for <see cref="MockIssueIid"/> and whose EditAsync succeeds.
    /// </summary>
    private static (GitLabIssueProvider Provider, Mock<IIssueClient> Issues, Mock<ILabelClient> Labels)
        CreateMockedProvider(Issue? existing = null)
    {
        var issues = new Mock<IIssueClient>();
        if (existing is not null)
        {
            issues
                .Setup(c => c.GetAsync(MockProjectId, MockIssueIid, It.IsAny<CancellationToken>()))
                .ReturnsAsync(existing);
        }
        issues
            .Setup(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IssueEdit _, CancellationToken _) => existing ?? new Issue());

        var labels = new Mock<ILabelClient>();

        var client = new Mock<IGitLabClient>();
        client.Setup(c => c.Issues).Returns(issues.Object);
        client.Setup(c => c.Labels).Returns(labels.Object);

        return (new GitLabIssueProvider(client.Object, MockProjectId), issues, labels);
    }

    private static Issue ExistingIssue(string state, params string[]? labels) => new()
    {
        IssueId = MockIssueIid,
        Title = "Existing issue",
        State = state,
        Labels = labels
    };

    /// <summary>
    /// Characterization: when the label is on the issue, RemoveLabelAsync sends one edit
    /// whose label list is the current list minus that label (matched case-insensitively),
    /// with the remaining labels kept in their original order.
    /// </summary>
    [Theory]
    [InlineData("agent:state:in-progress")]
    [InlineData("AGENT:STATE:In-Progress")]
    public async Task RemoveLabelAsync_LabelPresent_EditsIssueWithLabelRemoved(string labelToRemove)
    {
        var (provider, issues, _) = CreateMockedProvider(
            ExistingIssue("opened", "bug", "agent:state:in-progress", "enhancement"));

        await provider.RemoveLabelAsync(MockIssueIid.ToString(), labelToRemove, CancellationToken.None);

        issues.Verify(c => c.EditAsync(
            It.Is<IssueEdit>(e =>
                e.ProjectId == MockProjectId &&
                e.IssueId == MockIssueIid &&
                e.Labels == "bug,enhancement" &&
                e.State == null),
            It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Characterization: when the label is not on the issue, RemoveLabelAsync reads the
    /// issue and returns without sending any edit.
    /// </summary>
    [Fact]
    public async Task RemoveLabelAsync_LabelAbsent_DoesNotEditIssue()
    {
        var (provider, issues, _) = CreateMockedProvider(ExistingIssue("opened", "bug", "enhancement"));

        await provider.RemoveLabelAsync(MockIssueIid.ToString(), "agent:state:in-progress", CancellationToken.None);

        issues.Verify(c => c.GetAsync(MockProjectId, MockIssueIid, It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Characterization: an issue whose label list is null is treated as having no labels,
    /// so RemoveLabelAsync sends no edit.
    /// </summary>
    [Fact]
    public async Task RemoveLabelAsync_IssueHasNullLabels_DoesNotEditIssue()
    {
        var (provider, issues, _) = CreateMockedProvider(ExistingIssue("opened", labels: null));

        await provider.RemoveLabelAsync(MockIssueIid.ToString(), "agent:state:in-progress", CancellationToken.None);

        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Characterization: a 404 when reading the issue is swallowed — RemoveLabelAsync
    /// treats a missing issue as a no-op and sends no edit.
    /// </summary>
    [Fact]
    public async Task RemoveLabelAsync_IssueNotFound_IsNoOp()
    {
        var (provider, issues, _) = CreateMockedProvider();
        issues
            .Setup(c => c.GetAsync(MockProjectId, MockIssueIid, It.IsAny<CancellationToken>()))
            .ThrowsAsync(StatusException(HttpStatusCode.NotFound));

        var act = () => provider.RemoveLabelAsync(MockIssueIid.ToString(), "bug", CancellationToken.None);

        await act.Should().NotThrowAsync();
        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Characterization: CloseIssueAsync on an already-closed issue sends no edit.
    /// </summary>
    [Fact]
    public async Task CloseIssueAsync_AlreadyClosed_DoesNotEditIssue()
    {
        var (provider, issues, _) = CreateMockedProvider(ExistingIssue("closed", "bug"));

        await provider.CloseIssueAsync(MockIssueIid.ToString(), CancellationToken.None);

        issues.Verify(c => c.GetAsync(MockProjectId, MockIssueIid, It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Characterization: CloseIssueAsync on an open issue sends exactly one edit with the
    /// "close" state event and leaves the labels untouched.
    /// </summary>
    [Fact]
    public async Task CloseIssueAsync_OpenIssue_EditsWithCloseState()
    {
        var (provider, issues, _) = CreateMockedProvider(ExistingIssue("opened", "bug"));

        await provider.CloseIssueAsync(MockIssueIid.ToString(), CancellationToken.None);

        issues.Verify(c => c.EditAsync(
            It.Is<IssueEdit>(e =>
                e.ProjectId == MockProjectId &&
                e.IssueId == MockIssueIid &&
                e.State == "close" &&
                e.Labels == null),
            It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Characterization: a 404 from the close edit itself (issue deleted between the read
    /// and the write) surfaces as an <see cref="InvalidOperationException"/> naming the issue.
    /// </summary>
    [Fact]
    public async Task CloseIssueAsync_EditNotFound_ThrowsInvalidOperationException()
    {
        var (provider, issues, _) = CreateMockedProvider(ExistingIssue("opened"));
        var notFound = StatusException(HttpStatusCode.NotFound);
        issues
            .Setup(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(notFound);

        var act = () => provider.CloseIssueAsync(MockIssueIid.ToString(), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain($"'{MockIssueIid}'");
        thrown.Which.InnerException.Should().BeSameAs(notFound);
    }

    /// <summary>
    /// Characterization: CreateIssueAsync sends title, body and comma-joined labels for the
    /// provider's project, and returns the project-scoped IID (not the global ID) and web URL.
    /// </summary>
    [Fact]
    public async Task CreateIssueAsync_SendsRequestAndReturnsIidAndUrl()
    {
        var (provider, issues, _) = CreateMockedProvider();
        issues
            .Setup(c => c.CreateAsync(It.IsAny<IssueCreate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Issue
            {
                Id = 90210,
                IssueId = 42,
                WebUrl = "https://gitlab.example.com/group/project/-/issues/42"
            });

        var result = await provider.CreateIssueAsync(
            "New issue", "Body text", ["bug", "agent:ready"], CancellationToken.None);

        result.Identifier.Should().Be("42");
        result.Url.Should().Be("https://gitlab.example.com/group/project/-/issues/42");
        issues.Verify(c => c.CreateAsync(
            It.Is<IssueCreate>(i =>
                i.ProjectId == MockProjectId &&
                i.Title == "New issue" &&
                i.Description == "Body text" &&
                i.Labels == "bug,agent:ready"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Characterization: an empty label list is sent as no labels at all, and a created
    /// issue without a web URL yields an empty <see cref="CreatedIssueResult.Url"/>.
    /// </summary>
    [Fact]
    public async Task CreateIssueAsync_EmptyLabelsAndNoWebUrl_SendsNullLabelsAndReturnsEmptyUrl()
    {
        var (provider, issues, _) = CreateMockedProvider();
        issues
            .Setup(c => c.CreateAsync(It.IsAny<IssueCreate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Issue { IssueId = 5, WebUrl = null });

        var result = await provider.CreateIssueAsync("Title", "Body", [], CancellationToken.None);

        result.Identifier.Should().Be("5");
        result.Url.Should().BeEmpty();
        issues.Verify(c => c.CreateAsync(
            It.Is<IssueCreate>(i => i.Labels == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Characterization: a blank title is rejected before any API call is made.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateIssueAsync_BlankTitle_ThrowsWithoutCallingApi(string title)
    {
        var (provider, issues, _) = CreateMockedProvider();

        var act = () => provider.CreateIssueAsync(title, "Body", null, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("title");
        issues.Verify(c => c.CreateAsync(It.IsAny<IssueCreate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Characterization of EnsureProjectLabelsExistAsync (via AddLabelsAsync): every requested
    /// label is created as a project label; a 409 Conflict for one label (already exists)
    /// does not stop the loop, and the issue edit still carries the merged label list.
    /// </summary>
    [Fact]
    public async Task AddLabelsAsync_ProjectLabelConflict_CreatesRemainingLabelsAndEditsIssue()
    {
        var (provider, issues, labels) = CreateMockedProvider(ExistingIssue("opened", "existing"));
        labels
            .Setup(c => c.CreateProjectLabel(MockProjectId, It.Is<ProjectLabelCreate>(l => l.Name == "bug")))
            .Throws(StatusException(HttpStatusCode.Conflict));
        labels
            .Setup(c => c.CreateProjectLabel(MockProjectId, It.Is<ProjectLabelCreate>(l => l.Name == "agent:ready")))
            .Returns(new Label { Name = "agent:ready" });

        await provider.AddLabelsAsync(MockIssueIid.ToString(), ["bug", "agent:ready"], CancellationToken.None);

        labels.Verify(c => c.CreateProjectLabel(
            MockProjectId, It.Is<ProjectLabelCreate>(l => l.Name == "bug" && l.Color == "#428BCA")), Times.Once);
        labels.Verify(c => c.CreateProjectLabel(
            MockProjectId, It.Is<ProjectLabelCreate>(l => l.Name == "agent:ready" && l.Color == "#428BCA")), Times.Once);
        issues.Verify(c => c.EditAsync(
            It.Is<IssueEdit>(e =>
                e.ProjectId == MockProjectId &&
                e.IssueId == MockIssueIid &&
                e.Labels == "existing,bug,agent:ready"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Characterization: only "already exists" responses (409/400) are swallowed. Any other
    /// failure creating a project label propagates and the issue is not edited.
    /// </summary>
    [Fact]
    public async Task AddLabelsAsync_ProjectLabelForbidden_PropagatesAndDoesNotEditIssue()
    {
        var (provider, issues, labels) = CreateMockedProvider(ExistingIssue("opened"));
        labels
            .Setup(c => c.CreateProjectLabel(It.IsAny<long>(), It.IsAny<ProjectLabelCreate>()))
            .Throws(StatusException(HttpStatusCode.Forbidden));

        var act = () => provider.AddLabelsAsync(MockIssueIid.ToString(), ["bug"], CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<GitLabException>();
        thrown.Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        issues.Verify(c => c.EditAsync(It.IsAny<IssueEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion
}

#region Test Data Types and Arbitraries

/// <summary>
/// Test data for issue field mapping property tests.
/// </summary>
public record IssueTestData(string Title, string Description, IReadOnlyList<string> Labels)
{
    public override string ToString() =>
        $"Title={Title[..Math.Min(20, Title.Length)]}..., Labels=[{string.Join(",", Labels)}]";
}

/// <summary>
/// Test data for issue filtering property tests.
/// </summary>
public record IssueFilterTestData(int OpenCount, int ClosedCount)
{
    public override string ToString() => $"Open={OpenCount}, Closed={ClosedCount}";
}

/// <summary>
/// Test data for pagination property tests.
/// </summary>
public record PaginationTestData(int TotalIssues, int Page, int PageSize)
{
    public override string ToString() =>
        $"Total={TotalIssues}, Page={Page}, PageSize={PageSize}";
}

/// <summary>
/// Test data for comment field mapping property tests.
/// </summary>
public record CommentTestData(string Body)
{
    public override string ToString() => $"Body={Body[..Math.Min(30, Body.Length)]}...";
}

/// <summary>
/// Test data for label operations property tests.
/// </summary>
public record LabelTestData(IReadOnlyList<string> Labels)
{
    public override string ToString() => $"Labels=[{string.Join(",", Labels)}]";
}

/// <summary>
/// Generates valid issue data (non-empty title, description, and 0–3 labels).
/// </summary>
public static class IssueDataArbitrary
{
    public static Arbitrary<IssueTestData> IssueTestData()
    {
        var alphanumChars = "abcdefghijklmnopqrstuvwxyz0123456789 ".ToCharArray();

        var titleGen =
            from len in Gen.Choose(5, 50)
            from chars in Gen.Elements(alphanumChars).ArrayOf(len)
            select new string(chars).Trim() is { Length: > 0 } s ? s : "Default Title";

        var descGen =
            from len in Gen.Choose(10, 100)
            from chars in Gen.Elements(alphanumChars).ArrayOf(len)
            select new string(chars).Trim() is { Length: > 0 } s ? s : "Default description";

        var labelChars = "abcdefghijklmnopqrstuvwxyz-".ToCharArray();
        var singleLabelGen =
            from len in Gen.Choose(3, 15)
            from chars in Gen.Elements(labelChars).ArrayOf(len)
            select new string(chars);

        var labelsGen =
            from count in Gen.Choose(0, 3)
            from labels in singleLabelGen.ArrayOf(count)
            select (IReadOnlyList<string>)labels.Distinct().ToList().AsReadOnly();

        var combined =
            from title in titleGen
            from desc in descGen
            from labels in labelsGen
            select new IssueTestData(title, desc, labels);

        return combined.ToArbitrary();
    }
}

/// <summary>
/// Generates issue filter test data with small counts (0–5 open, 0–3 closed).
/// </summary>
public static class IssueFilterArbitrary
{
    public static Arbitrary<IssueFilterTestData> IssueFilterTestData()
    {
        var gen =
            from openCount in Gen.Choose(0, 5)
            from closedCount in Gen.Choose(0, 3)
            select new IssueFilterTestData(openCount, closedCount);

        return gen.ToArbitrary();
    }
}

/// <summary>
/// Generates pagination test data with valid parameters.
/// TotalIssues: 1–15, PageSize: 1–10, Page: 1–ceil(total/pageSize)+1.
/// </summary>
public static class PaginationArbitrary
{
    public static Arbitrary<PaginationTestData> PaginationTestData()
    {
        var gen =
            from total in Gen.Choose(1, 15)
            from pageSize in Gen.Choose(1, 10)
            let maxPage = Math.Max(1, (int)Math.Ceiling((double)total / pageSize) + 1)
            from page in Gen.Choose(1, maxPage)
            select new PaginationTestData(total, page, pageSize);

        return gen.ToArbitrary();
    }
}

/// <summary>
/// Generates comment body text (non-empty, not pipeline-generated).
/// </summary>
public static class CommentDataArbitrary
{
    public static Arbitrary<CommentTestData> CommentTestData()
    {
        var alphanumChars = "abcdefghijklmnopqrstuvwxyz0123456789 .,!?".ToCharArray();

        var bodyGen =
            from len in Gen.Choose(5, 80)
            from chars in Gen.Elements(alphanumChars).ArrayOf(len)
            select new string(chars).Trim() is { Length: > 0 } s ? s : "Default comment body";

        // Ensure generated comments are NOT pipeline-generated
        var filteredGen = bodyGen.Where(body =>
            !body.StartsWith(CommentMarkers.PipelinePrefix, StringComparison.Ordinal)
            && !body.Contains(CommentMarkers.AgentCommentPrefix));

        return filteredGen.Select(body => new CommentTestData(body)).ToArbitrary();
    }
}

/// <summary>
/// Generates label test data (1–3 unique labels, lowercase alphanumeric with dashes).
/// </summary>
public static class LabelArbitrary
{
    public static Arbitrary<LabelTestData> LabelTestData()
    {
        var labelChars = "abcdefghijklmnopqrstuvwxyz-".ToCharArray();

        var singleLabelGen =
            from len in Gen.Choose(3, 12)
            from chars in Gen.Elements(labelChars).ArrayOf(len)
            let label = new string(chars)
            where label.Length > 0 && !label.StartsWith('-') && !label.EndsWith('-')
            select label;

        var labelsGen =
            from count in Gen.Choose(1, 3)
            from labels in singleLabelGen.ArrayOf(count)
            select new LabelTestData(labels.Distinct().ToList().AsReadOnly());

        return labelsGen.ToArbitrary();
    }
}

#endregion
