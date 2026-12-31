using AwesomeAssertions;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;
using NGitLab;
using NGitLab.Mock;
using NGitLab.Mock.Config;
using NGitLab.Models;
using System.Net;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Unit tests for GitLabRepositoryProvider merge request review operations.
/// Covers: SubmitPullRequestReviewAsync, DismissPreviousReviewAsync,
/// FindExistingReviewCommentAsync, UpdateReviewCommentAsync, CreatePullRequestAsync (409),
/// UpdatePullRequestAsync (404), ExtractLinkedIssuesAsync edge cases.
/// </summary>
public class GitLabRepositoryProviderMergeRequestTests
{
    private static (IGitLabClient Client, int ProjectId) CreateServerWithProject()
    {
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main")
            .BuildServer();

        var client = server.CreateClient();
        var projects = client.Projects.Accessible.ToList();
        var projectId = (int)projects.First().Id;
        return (client, projectId);
    }

    private static (IGitLabClient Client, int ProjectId) CreateServerWithBranch(string branchName)
    {
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithCommit("Branch commit", sourceBranch: branchName, configure: commit =>
                    {
                        commit.WithFile("test.txt", "content");
                    });
                })
            .BuildServer();

        var client = server.CreateClient();
        var projects = client.Projects.Accessible.ToList();
        var projectId = (int)projects.First().Id;
        return (client, projectId);
    }

    private static (IGitLabClient Client, int ProjectId) CreateServerWithMergeRequest(
        string title, string description, string sourceBranch, string targetBranch)
    {
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: sourceBranch, title: title,
                        targetBranch: targetBranch, description: description);
                })
            .BuildServer();

        var client = server.CreateClient();
        var projects = client.Projects.Accessible.ToList();
        var projectId = (int)projects.First().Id;
        return (client, projectId);
    }

    #region CreatePullRequestAsync

    [Fact]
    public async Task CreatePullRequestAsync_Success_ReturnsUrl()
    {
        var (client, projectId) = CreateServerWithBranch("feature/new");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var prInfo = new PullRequestInfo
        {
            Title = "New MR",
            Body = "body",
            BranchName = "feature/new",
            BaseBranch = "main",
            IsDraft = false
        };

        var url = await provider.CreatePullRequestAsync(prInfo, CancellationToken.None);

        url.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CreatePullRequestAsync_NullPrInfo_ThrowsArgumentNullException()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.CreatePullRequestAsync(null!, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    #endregion

    #region UpdatePullRequestAsync — 404

    [Fact]
    public async Task UpdatePullRequestAsync_NonExistentMr_ThrowsInvalidOperationException()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.UpdatePullRequestAsync(99999, "body", markReady: true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task UpdatePullRequestAsync_BodyOnly_UpdatesDescription()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "old description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        await provider.UpdatePullRequestAsync((int)mr.Iid, "new description", markReady: null, CancellationToken.None);

        var updated = mrClient[(int)mr.Iid];
        updated.Description.Should().Be("new description");
        updated.Title.Should().Be("Test MR", "markReady=null is a body-only update and must not add a Draft: prefix");
    }

    [Fact]
    public async Task UpdatePullRequestAsync_MarkReadyFalse_PrIsReadyForReview_AddsDraftPrefix()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "My MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        await provider.UpdatePullRequestAsync((int)mr.Iid, "body", markReady: false, CancellationToken.None);

        var updated = mrClient[(int)mr.Iid];
        updated.Title.Should().Be("Draft: My MR");
        updated.Description.Should().Be("body");
    }

    [Fact]
    public async Task UpdatePullRequestAsync_MarkReadyFalse_PrIsAlreadyDraft_NoDoubleDraftPrefix()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Draft: My MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        await provider.UpdatePullRequestAsync((int)mr.Iid, "body", markReady: false, CancellationToken.None);

        var updated = mrClient[(int)mr.Iid];
        updated.Title.Should().Be("Draft: My MR", "title must not double-prefix with 'Draft: Draft: '");
        updated.Description.Should().Be("body");
    }

    [Fact]
    public async Task UpdatePullRequestAsync_NullBody_DoesNotUpdateDescriptionAndDoesNotThrow()
    {
        // Null body is now a valid input meaning "state-change only — do not modify the PR body".
        // The provider must not throw and must not overwrite the existing description.
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "original description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var act = () => provider.UpdatePullRequestAsync((int)mr.Iid, null, markReady: false, CancellationToken.None);

        await act.Should().NotThrowAsync();

        var updated = mrClient[(int)mr.Iid];
        updated.Description.Should().Be("original description", "null body must not overwrite the existing description");
    }

    #endregion

    #region ExtractLinkedIssuesAsync — edge cases

    [Fact]
    public async Task ExtractLinkedIssuesAsync_MixedCaseKeywords_ExtractsAll()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Closes #1", "FIXES #2\nresolves #3", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var result = await provider.ExtractLinkedIssuesAsync((int)mr.Iid, CancellationToken.None);

        result.Should().BeEquivalentTo(new[] { "1", "2", "3" });
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_DuplicateIssueNumbers_ReturnsDistinct()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Closes #5", "Fixes #5\nResolves #5", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var result = await provider.ExtractLinkedIssuesAsync((int)mr.Iid, CancellationToken.None);

        result.Should().ContainSingle().Which.Should().Be("5");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_NoKeywords_ReturnsEmpty()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Add feature", "No closing keywords here", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var result = await provider.ExtractLinkedIssuesAsync((int)mr.Iid, CancellationToken.None);

        result.Should().BeEmpty();
    }

    #endregion

    #region SubmitPullRequestReviewAsync — body-only

    [Fact]
    public async Task SubmitPullRequestReviewAsync_BodyOnly_CreatesNote()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        await provider.SubmitPullRequestReviewAsync(
            (int)mr.Iid, "Review body text", PullRequestReviewType.Comment, CancellationToken.None);

        // Verify note was created
        var comments = mrClient.Comments((int)mr.Iid).All.ToList();
        comments.Should().Contain(c => c.Body == "Review body text");
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_BodyOnly_NonExistentMr_Throws()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.SubmitPullRequestReviewAsync(
            99999, "body", PullRequestReviewType.Comment, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    #endregion

    #region SubmitPullRequestReviewAsync — with ReviewSubmission

    [Fact]
    public async Task SubmitPullRequestReviewAsync_EmptyComments_DelegatesToBodyOnly()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var submission = new ReviewSubmission
        {
            Body = "Summary body",
            Type = PullRequestReviewType.Comment,
            Comments = Array.Empty<ReviewComment>()
        };

        await provider.SubmitPullRequestReviewAsync((int)mr.Iid, submission, CancellationToken.None);

        var comments = mrClient.Comments((int)mr.Iid).All.ToList();
        comments.Should().Contain(c => c.Body == "Summary body");
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_WithComments_FallsBackToNotes()
    {
        // NGitLab.Mock returns no versions for this merge request, so the comment is posted
        // as a note without a position
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var submission = new ReviewSubmission
        {
            Body = "Summary",
            Type = PullRequestReviewType.RequestChanges,
            Comments = new[]
            {
                new ReviewComment { Path = "src/file.cs", Line = 10, Body = "Issue here" }
            }
        };

        await provider.SubmitPullRequestReviewAsync((int)mr.Iid, submission, CancellationToken.None);

        // The summary note should be posted
        var comments = mrClient.Comments((int)mr.Iid).All.ToList();
        comments.Should().Contain(c => c.Body == "Summary");

        // The inline comment should fall back to a discussion note with path:line in body
        var discussions = mrClient.Discussions((int)mr.Iid).All.ToList();
        var fallbackNote = discussions
            .SelectMany(d => d.Notes ?? Array.Empty<NGitLab.Models.MergeRequestComment>())
            .FirstOrDefault(n => n.Body != null && n.Body.Contains("src/file.cs:10"));

        fallbackNote.Should().NotBeNull();
    }

    #endregion

    #region SubmitPullRequestReviewAsync — inline discussions

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // with the newest version listed first, taking the first one without sorting would pass too
    public async Task SubmitPullRequestReviewAsync_TwoVersions_PostsBothCommentsInlineAtTheNewestOne(bool newestFirst)
    {
        var review = CreateProviderWithMockedMergeRequest(
            newestFirst ? [NewerVersion, OlderVersion] : [OlderVersion, NewerVersion]);

        await review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        review.Notes.Should().Equal("Review summary");
        review.Discussions.Should().HaveCount(2);
        AssertInlineDiscussion(review.Discussions[0], NewerVersion, "src/A.cs", 10, "First finding");
        AssertInlineDiscussion(review.Discussions[1], NewerVersion, "src/B.cs", 27, "Second finding");
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_RejectedPosition_PostsThatCommentAsNoteAndTheNextOneInline()
    {
        var review = CreateProviderWithMockedMergeRequest([NewerVersion, OlderVersion], discussion =>
        {
            if (discussion is { Body: "First finding", Position: not null })
                throw GitLabError(HttpStatusCode.BadRequest);
        });

        await review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        review.Discussions.Should().HaveCount(3);
        AssertInlineDiscussion(review.Discussions[0], NewerVersion, "src/A.cs", 10, "First finding");
        review.Discussions[1].Position.Should().BeNull();
        review.Discussions[1].Body.Should().Be("**src/A.cs:10**\n\nFirst finding");
        AssertInlineDiscussion(review.Discussions[2], NewerVersion, "src/B.cs", 27, "Second finding");
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_FallbackNoteFailsToo_DoesNotThrowAndPostsTheNextComment()
    {
        // The first comment is rejected both with a position and as a note
        var review = CreateProviderWithMockedMergeRequest([NewerVersion], discussion =>
        {
            if (discussion.Body.Contains("First finding", StringComparison.Ordinal))
                throw GitLabError(HttpStatusCode.BadRequest);
        });

        var act = () => review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        review.Discussions.Should().HaveCount(3);
        review.Discussions[1].Position.Should().BeNull("the second attempt at the first comment is the note");
        AssertInlineDiscussion(review.Discussions[2], NewerVersion, "src/B.cs", 27, "Second finding");
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_SummaryNoteNotFound_ThrowsAndCreatesNoDiscussion()
    {
        var review = CreateProviderWithMockedMergeRequest(
            [NewerVersion], onNote: () => throw GitLabError(HttpStatusCode.NotFound));

        var act = () => review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Merge request !42 not found in project 1.");
        thrown.Which.InnerException.Should().BeOfType<GitLabException>();
        review.Notes.Should().Equal("Review summary");
        review.Discussions.Should().BeEmpty();
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_SummaryNoteForbidden_PropagatesTheGitLabException()
    {
        var review = CreateProviderWithMockedMergeRequest(
            [NewerVersion], onNote: () => throw GitLabError(HttpStatusCode.Forbidden));

        var act = () => review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        (await act.Should().ThrowAsync<GitLabException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        review.Discussions.Should().BeEmpty();
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_VersionsCannotBeRead_PostsEveryCommentAsNote()
    {
        var review = CreateProviderWithMockedMergeRequest([]);
        review.MergeRequests.Setup(m => m.GetVersionsAsync(ReviewMrIid))
            .Throws(GitLabError(HttpStatusCode.Forbidden));

        await review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        review.Notes.Should().Equal("Review summary");
        review.Discussions.Select(d => d.Body).Should().Equal(
            "**src/A.cs:10**\n\nFirst finding",
            "**src/B.cs:27**\n\nSecond finding");
        review.Discussions.Should().AllSatisfy(d => d.Position.Should().BeNull());
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_VersionReadCancelled_PropagatesAndPostsNothing()
    {
        // The caller's token stays live, so only the provider's exception filter lets the cancellation through
        var review = CreateProviderWithMockedMergeRequest([]);
        review.MergeRequests.Setup(m => m.GetVersionsAsync(ReviewMrIid)).Throws(new OperationCanceledException());

        var act = () => review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        review.Notes.Should().BeEmpty();
        review.Discussions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 1)]  // the discussion with the position is cancelled
    [InlineData(false, 2)] // the position is rejected, then the note is cancelled
    public async Task SubmitPullRequestReviewAsync_CommentCancelled_PropagatesAndPostsNothingMore(
        bool cancelInline, int expectedAttempts)
    {
        var review = CreateProviderWithMockedMergeRequest([NewerVersion], discussion =>
        {
            if (!cancelInline && discussion.Position is not null)
                throw GitLabError(HttpStatusCode.BadRequest);
            throw new OperationCanceledException();
        });

        var act = () => review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, TwoCommentReview(), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        review.Discussions.Should().HaveCount(expectedAttempts);
    }

    [Fact]
    public async Task SubmitPullRequestReviewAsync_NoComments_PostsOnlyTheBodyWithoutReadingVersions()
    {
        var review = CreateProviderWithMockedMergeRequest([NewerVersion]);
        var submission = new ReviewSubmission
        {
            Body = "Review summary",
            Type = PullRequestReviewType.Comment,
            Comments = []
        };

        await review.Provider.SubmitPullRequestReviewAsync(ReviewMrIid, submission, CancellationToken.None);

        review.Notes.Should().Equal("Review summary");
        review.Discussions.Should().BeEmpty();
        review.MergeRequests.Verify(m => m.GetVersionsAsync(It.IsAny<long>()), Times.Never);
    }

    private const int ReviewMrIid = 42;

    private static readonly NGitLab.Models.MergeRequestVersion OlderVersion = new()
    {
        CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        BaseCommitSha = new string('1', 40),
        HeadCommitSha = new string('2', 40),
        StartCommitSha = new string('3', 40)
    };

    private static readonly NGitLab.Models.MergeRequestVersion NewerVersion = new()
    {
        CreatedAt = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
        BaseCommitSha = new string('a', 40),
        HeadCommitSha = new string('b', 40),
        StartCommitSha = new string('c', 40)
    };

    private static ReviewSubmission TwoCommentReview() => new()
    {
        Body = "Review summary",
        Type = PullRequestReviewType.Comment,
        Comments =
        [
            new ReviewComment { Path = "src/A.cs", Line = 10, Body = "First finding" },
            new ReviewComment { Path = "src/B.cs", Line = 27, Body = "Second finding" }
        ]
    };

    private static GitLabException GitLabError(HttpStatusCode status) =>
        new($"GitLab answered {(int)status}") { StatusCode = status };

    private sealed record MockedMergeRequest(
        GitLabRepositoryProvider Provider,
        Mock<IMergeRequestClient> MergeRequests,
        List<string> Notes,
        List<NGitLab.Models.MergeRequestDiscussionCreate> Discussions);

    /// <summary>
    /// Builds a provider for project 1 over a Moq IGitLabClient whose merge request !42 has the given diff versions.
    /// Every note and discussion is recorded before <paramref name="onNote"/> or <paramref name="onDiscussion"/> runs,
    /// so a call that throws is recorded too. NGitLab.Mock cannot reject a single discussion, so these tests use Moq.
    /// </summary>
    private static MockedMergeRequest CreateProviderWithMockedMergeRequest(
        NGitLab.Models.MergeRequestVersion[] versions,
        Action<NGitLab.Models.MergeRequestDiscussionCreate>? onDiscussion = null,
        Action? onNote = null)
    {
        var notes = new List<string>();
        var noteClient = new Mock<IMergeRequestCommentClient>();
        noteClient
            .Setup(c => c.Add(It.IsAny<MergeRequestCommentCreate>()))
            .Returns((MergeRequestCommentCreate note) =>
            {
                notes.Add(note.Body);
                onNote?.Invoke();
                return new NGitLab.Models.MergeRequestComment();
            });

        var discussions = new List<NGitLab.Models.MergeRequestDiscussionCreate>();
        var discussionClient = new Mock<IMergeRequestDiscussionClient>();
        discussionClient
            .Setup(d => d.Add(It.IsAny<NGitLab.Models.MergeRequestDiscussionCreate>()))
            .Returns((NGitLab.Models.MergeRequestDiscussionCreate discussion) =>
            {
                discussions.Add(discussion);
                onDiscussion?.Invoke(discussion);
                return new NGitLab.Models.MergeRequestDiscussion();
            });

        var mergeRequestClient = new Mock<IMergeRequestClient>();
        mergeRequestClient.Setup(m => m.GetVersionsAsync(ReviewMrIid))
            .Returns(new FakeGitLabCollectionResponse<NGitLab.Models.MergeRequestVersion>(versions));
        mergeRequestClient.Setup(m => m.Comments(ReviewMrIid)).Returns(noteClient.Object);
        mergeRequestClient.Setup(m => m.Discussions(ReviewMrIid)).Returns(discussionClient.Object);

        var client = new Mock<IGitLabClient>();
        client.Setup(c => c.GetMergeRequest((NGitLab.Models.ProjectId)1L)).Returns(mergeRequestClient.Object);

        var provider = new GitLabRepositoryProvider(client.Object, 1, "main");
        return new MockedMergeRequest(provider, mergeRequestClient, notes, discussions);
    }

    private static void AssertInlineDiscussion(
        NGitLab.Models.MergeRequestDiscussionCreate discussion,
        NGitLab.Models.MergeRequestVersion version,
        string path,
        int line,
        string body)
    {
        discussion.Body.Should().Be(body);
        var position = discussion.Position;
        position.Should().NotBeNull();
        position.BaseSha.Should().Be(new Sha1(version.BaseCommitSha));
        position.HeadSha.Should().Be(new Sha1(version.HeadCommitSha));
        position.StartSha.Should().Be(new Sha1(version.StartCommitSha));
        position.PositionType.EnumValue.Should().Be(NGitLab.Models.PositionType.Text);
        position.OldPath.Should().Be(path);
        position.NewPath.Should().Be(path);
        position.NewLine.Should().Be(line);
        position.OldLine.Should().BeNull();
    }

    #endregion

    #region ClosePullRequestAsync

    [Fact]
    public async Task ClosePullRequestAsync_UpdatesThatMergeRequestWithStateClose()
    {
        var review = CreateProviderWithMockedMergeRequest([]);
        var updates = new List<(long Iid, string State)>();
        review.MergeRequests
            .Setup(m => m.Update(It.IsAny<long>(), It.IsAny<MergeRequestUpdate>()))
            .Returns((long iid, MergeRequestUpdate update) =>
            {
                updates.Add((iid, update.NewState));
                return new NGitLab.Models.MergeRequest();
            });

        await review.Provider.ClosePullRequestAsync(ReviewMrIid, CancellationToken.None);

        updates.Should().Equal((ReviewMrIid, "close"));
    }

    #endregion

    #region DismissPreviousReviewAsync

    [Fact]
    public async Task DismissPreviousReviewAsync_NoMatchingThreads_IsNoOp()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        // Should not throw
        await provider.DismissPreviousReviewAsync(
            (int)mr.Iid, "<!-- marker -->", "Superseded", CancellationToken.None);

        Assert.True(true, "no exception thrown — DismissPreviousReviewAsync is a no-op when no matching threads exist");
    }

    [Fact]
    public async Task DismissPreviousReviewAsync_MatchingThreads_ResolvesThemAll()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        // Create a discussion with the marker
        var discussionClient = mrClient.Discussions((int)mr.Iid);
        discussionClient.Add(new MergeRequestDiscussionCreate
        {
            Body = "<!-- agent:review --> Review findings here"
        });

        // Act
        await provider.DismissPreviousReviewAsync(
            (int)mr.Iid, "<!-- agent:review -->", "New review supersedes", CancellationToken.None);

        // Assert: the matching thread must have been resolved (Resolved = true on all notes)
        var matchingThreads = mrClient.Discussions((int)mr.Iid).All
            .Where(d => d.Notes?.Any(n => n.Body?.Contains("<!-- agent:review -->") == true) == true)
            .ToList();
        matchingThreads.Should().NotBeEmpty("the discussion with the marker must still exist");
        matchingThreads.Should().AllSatisfy(d =>
            d.Notes.Should().Contain(n => n.Resolved == true,
                "all notes in a matching thread must be resolved"));
    }

    [Fact]
    public async Task DismissPreviousReviewAsync_IndividualResolveFailure_LogsAndContinues()
    {
        var resolvedIds = new List<string>();
        var provider = CreateProviderWithMockedDiscussions(
            [MarkedDiscussion("thread-1"), MarkedDiscussion("thread-2")],
            resolve =>
            {
                resolvedIds.Add(resolve.Id);
                if (resolve.Id == "thread-1")
                    throw new GitLabException("403 Forbidden") { StatusCode = HttpStatusCode.Forbidden };
            });

        await provider.DismissPreviousReviewAsync(42, ReviewMarker, "Superseded", CancellationToken.None);

        resolvedIds.Should().Equal(new[] { "thread-1", "thread-2" },
            "a thread that fails to resolve is logged and skipped, and the next thread is still resolved");
    }

    [Fact]
    public async Task DismissPreviousReviewAsync_ResolveCancelled_PropagatesAndSkipsRemainingThreads()
    {
        using var cts = new CancellationTokenSource();
        var resolvedIds = new List<string>();
        var provider = CreateProviderWithMockedDiscussions(
            [MarkedDiscussion("thread-1"), MarkedDiscussion("thread-2")],
            resolve =>
            {
                resolvedIds.Add(resolve.Id);
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            });

        var act = () => provider.DismissPreviousReviewAsync(42, ReviewMarker, "Superseded", cts.Token);

        // TODO [WARNING]: This assertion verifies that *some* OperationCanceledException escapes
        // DismissPreviousReviewAsync, but does not verify that it propagates unmodified through
        // the write resilience pipeline (_writePipeline). The OperationCanceledException is thrown
        // inside the Moq Resolve callback (via cts.Token.ThrowIfCancellationRequested()) and travels
        // through Task.Run → ExecuteWriteWithResilienceAsync → RunDismissLoopAsync's catch filter.
        // If a future change to the resilience pipeline wraps the cancellation differently (e.g.
        // as a Polly-decorated TaskCanceledException), this test would still pass while the
        // propagation path has changed. Consider adding a direct RunDismissLoopAsync test or
        // verifying the exception's source if the resilience pipeline is ever restructured.
        await act.Should().ThrowAsync<OperationCanceledException>(
            "a cancelled dismissal must propagate, not be logged and skipped like a failed one");
        resolvedIds.Should().Equal(new[] { "thread-1" }, "no thread is resolved after the cancellation");
    }

    [Fact]
    public async Task DismissPreviousReviewAsync_NonMemberThreadWithMarker_IsNotResolved()
    {
        var (server, client, projectId, iid, outsider) = CreateServerWithOutsiderAndMergeRequest();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        // Someone outside the project copies the marker into a thread of their own, ahead of the pipeline's real thread
        var planted = server.CreateClient(outsider).GetMergeRequest(projectId).Discussions(iid)
            .Add(new MergeRequestDiscussionCreate { Body = $"{ReviewMarker} planted" });
        var real = client.GetMergeRequest(projectId).Discussions(iid)
            .Add(new MergeRequestDiscussionCreate { Body = $"{ReviewMarker} real" });

        await provider.DismissPreviousReviewAsync(iid, ReviewMarker, "Superseded", CancellationToken.None);

        var threads = client.GetMergeRequest(projectId).Discussions(iid).All.ToList();
        // The positive control shows that resolving works on this fixture, so the negative assertion below is not vacuous
        threads.Single(d => d.Id == real.Id).Notes.Should().Contain(n => n.Resolved == true,
            "a thread by a project member is resolved");
        threads.Single(d => d.Id == planted.Id).Notes.Should().NotContain(n => n.Resolved == true,
            "a thread by someone outside the project must not be resolved");
    }

    [Fact]
    public async Task DismissPreviousReviewAsync_MarkerOnlyInNonMemberReply_IsNotResolved()
    {
        var resolvedIds = new List<string>();
        var members = new Mock<IMembersClient>();
        members
            .Setup(m => m.GetMemberOfProjectAsync(It.IsAny<NGitLab.Models.ProjectId>(), 2L, true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitLabException("404 Not Found") { StatusCode = HttpStatusCode.NotFound });

        // The member's thread carries no marker; a non-member replied to it with the marker
        var thread = new NGitLab.Models.MergeRequestDiscussion
        {
            Id = "thread-1",
            Notes =
            [
                new NGitLab.Models.MergeRequestComment { Author = new NGitLab.Models.User { Id = 1 }, Body = "Review findings" },
                new NGitLab.Models.MergeRequestComment { Author = new NGitLab.Models.User { Id = 2 }, Body = $"{ReviewMarker} planted" }
            ]
        };
        var provider = CreateProviderWithMockedDiscussions([thread], resolve => resolvedIds.Add(resolve.Id), members.Object);

        await provider.DismissPreviousReviewAsync(42, ReviewMarker, "Superseded", CancellationToken.None);

        resolvedIds.Should().BeEmpty("the marker is only in a reply by someone outside the project");
        members.Verify(
            m => m.GetMemberOfProjectAsync(It.IsAny<NGitLab.Models.ProjectId>(), 2L, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    private const string ReviewMarker = "<!-- agent:review -->";

    /// <summary>
    /// Builds a provider over a Moq IGitLabClient whose MR discussion client returns
    /// <paramref name="discussions"/> and runs <paramref name="onResolve"/> for every Resolve call.
    /// NGitLab.Mock cannot fail or cancel a single Resolve, so the dismiss-loop error tests use Moq.
    /// </summary>
    private static GitLabRepositoryProvider CreateProviderWithMockedDiscussions(
        IReadOnlyList<NGitLab.Models.MergeRequestDiscussion> discussions,
        Action<NGitLab.Models.MergeRequestDiscussionResolve> onResolve,
        IMembersClient? members = null)
    {
        var discussionClient = new Mock<IMergeRequestDiscussionClient>();
        discussionClient.Setup(d => d.All).Returns(discussions);
        discussionClient
            .Setup(d => d.Resolve(It.IsAny<NGitLab.Models.MergeRequestDiscussionResolve>()))
            .Returns((NGitLab.Models.MergeRequestDiscussionResolve resolve) =>
            {
                onResolve(resolve);
                return new NGitLab.Models.MergeRequestDiscussion { Id = resolve.Id, Notes = [] };
            });

        var mergeRequestClient = new Mock<IMergeRequestClient>();
        mergeRequestClient.Setup(m => m.Discussions(It.IsAny<long>())).Returns(discussionClient.Object);

        var client = new Mock<IGitLabClient>();
        var users = new Mock<IUserClient>();
        users.Setup(u => u.GetCurrentUserAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new NGitLab.Models.Session { Id = 1 });
        client.Setup(c => c.Users).Returns(users.Object);
        if (members is not null)
            client.Setup(c => c.Members).Returns(members);
        client.Setup(c => c.GetMergeRequest(It.IsAny<NGitLab.Models.ProjectId>())).Returns(mergeRequestClient.Object);

        return new GitLabRepositoryProvider(client.Object, 1, "main");
    }

    private static NGitLab.Models.MergeRequestDiscussion MarkedDiscussion(string id) => new()
    {
        Id = id,
        Notes = [new NGitLab.Models.MergeRequestComment { Author = new NGitLab.Models.User { Id = 1 }, Body = $"{ReviewMarker} {id}" }]
    };

    /// <summary>
    /// A public project whose default user is a maintainer, with an open merge request and a user outside the project.
    /// </summary>
    private static (GitLabServer Server, IGitLabClient Client, int ProjectId, int MergeRequestIid, NGitLab.Mock.User Outsider)
        CreateServerWithOutsiderAndMergeRequest()
    {
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithUser("Outsider")
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: "branch", title: "Test MR",
                        targetBranch: "main", description: "description");
                })
            .BuildServer();
        server.AllProjects.First().Visibility = VisibilityLevel.Public; // so non-members can comment

        var client = server.CreateClient();
        var projectId = (int)client.Projects.Accessible.First().Id;
        var mr = client.GetMergeRequest(projectId).Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();
        return (server, client, projectId, (int)mr.Iid, server.Users.First(u => u.UserName == "Outsider"));
    }

    #endregion

    #region FindExistingReviewCommentAsync

    [Fact]
    public async Task FindExistingReviewCommentAsync_FindsNoteByMarker()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        // Create a note with a marker
        var commentClient = mrClient.Comments((int)mr.Iid);
        var note = commentClient.Add(new MergeRequestCommentCreate
        {
            Body = "<!-- decomposition-plan --> Plan content here"
        });

        var result = await provider.FindExistingReviewCommentAsync(
            (int)mr.Iid, "<!-- decomposition-plan -->", CancellationToken.None);

        result.Should().Be(note.Id);
    }

    [Fact]
    public async Task FindExistingReviewCommentAsync_NoMatch_ReturnsNull()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var result = await provider.FindExistingReviewCommentAsync(
            (int)mr.Iid, "<!-- nonexistent -->", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task FindExistingReviewCommentAsync_NonMemberNoteFirst_ReturnsTheMembersNote()
    {
        var (server, client, projectId, iid, outsider) = CreateServerWithOutsiderAndMergeRequest();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var planted = server.CreateClient(outsider).GetMergeRequest(projectId).Comments(iid)
            .Add(new MergeRequestCommentCreate { Body = $"{ReviewMarker} planted" });
        var real = client.GetMergeRequest(projectId).Comments(iid)
            .Add(new MergeRequestCommentCreate { Body = $"{ReviewMarker} real" });

        // The outsider's note must really come first, or the test would not exercise the skip
        var order = client.GetMergeRequest(projectId).Comments(iid).All.Select(n => n.Id).ToList();
        order.IndexOf(planted.Id).Should().BeLessThan(order.IndexOf(real.Id));

        var result = await provider.FindExistingReviewCommentAsync(iid, ReviewMarker, CancellationToken.None);

        result.Should().Be(real.Id, "a note by someone outside the project does not count, even if it comes first");
    }

    #endregion

    #region UpdateReviewCommentAsync

    [Fact]
    public async Task UpdateReviewCommentAsync_Success_UpdatesBody()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var commentClient = mrClient.Comments((int)mr.Iid);
        var note = commentClient.Add(new MergeRequestCommentCreate { Body = "Original" });

        await provider.UpdateReviewCommentAsync(
            (int)mr.Iid, note.Id, "Updated body", CancellationToken.None);

        var updated = commentClient.All.First(n => n.Id == note.Id);
        updated.Body.Should().Be("Updated body");
    }

    [Fact]
    public async Task UpdateReviewCommentAsync_NonExistentNote_Throws()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        var act = () => provider.UpdateReviewCommentAsync(
            (int)mr.Iid, 999999, "body", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    #endregion

    #region AddPrLabelAsync / RemovePrLabelAsync

    [Fact]
    public async Task AddPrLabelAsync_Success_AddsLabel()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        await provider.AddPrLabelAsync((int)mr.Iid, "agent:state:in-progress", CancellationToken.None);

        var updated = mrClient[(int)mr.Iid];
        updated.Labels.Should().Contain("agent:state:in-progress");
    }

    [Fact]
    public async Task RemovePrLabelAsync_Success_RemovesLabel()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Test MR", "description", "branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mrClient = client.GetMergeRequest(projectId);
        var mr = mrClient.Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();

        // Add a label first
        await provider.AddPrLabelAsync((int)mr.Iid, "agent:next", CancellationToken.None);

        // Remove it
        await provider.RemovePrLabelAsync((int)mr.Iid, "agent:next", CancellationToken.None);

        var updated = mrClient[(int)mr.Iid];
        updated.Labels.Should().NotContain("agent:next");
    }

    [Fact]
    public async Task RemovePrLabelAsync_NullLabel_ThrowsArgumentNullException()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.RemovePrLabelAsync(1, null!, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    #endregion

    #region ListOpenPullRequestsAsync

    [Fact]
    public async Task ListOpenPullRequestsAsync_ReturnsPagedResults()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "MR One", "desc", "branch-1", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        result.Items.Should().NotBeEmpty();
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(10);
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_MapsFieldsCorrectly()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "My Title", "My Description", "src-branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        var item = result.Items.First();
        item.Title.Should().Be("My Title");
        item.Description.Should().Be("My Description");
        item.BranchName.Should().Be("src-branch");
        item.TargetBranch.Should().Be("main");
        item.IsFromFork.Should().BeFalse("the merge request's source branch is in the project itself");
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_InvalidPage_Throws()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.ListOpenPullRequestsAsync(0, 10, null, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_InvalidPageSize_Throws()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.ListOpenPullRequestsAsync(1, 0, null, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_PageSizeTooLarge_Throws()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var act = () => provider.ListOpenPullRequestsAsync(1, 101, null, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_HasMore_WhenMoreThanPageSizeReturned()
    {
        // Create 3 MRs, request page 1 with pageSize=2 → HasMore must be true
        // Note: use pageSize=1 so the overfetch query (Take(2)) reliably returns 2 items
        // from NGitLab.Mock even when PerPage=1 might limit the enumerable.
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: "branch-1", title: "MR 1",
                        targetBranch: "main", description: "desc");
                    project.WithMergeRequest(sourceBranch: "branch-2", title: "MR 2",
                        targetBranch: "main", description: "desc");
                })
            .BuildServer();

        var client = server.CreateClient();
        var projectId = (int)client.Projects.Accessible.First().Id;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        // pageSize=1: overfetch uses Take(2), 2 MRs exist → HasMore must be true
        var result = await provider.ListOpenPullRequestsAsync(1, 1, null, CancellationToken.None);

        result.Items.Should().HaveCount(1, "page size is 1");
        result.HasMore.Should().BeTrue("2 MRs exist but only 1 was requested — HasMore must be true");
    }

    #endregion

    #region GetOpenPullRequestAsync

    [Fact]
    public async Task GetOpenPullRequestAsync_OpenMr_ReturnsItsSummary()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Review me", "Closes #3", "src-branch", "main");
        var iid = (int)client.GetMergeRequest(projectId).All.Single().Iid;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetOpenPullRequestAsync(iid, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Number.Should().Be(iid);
        result.Title.Should().Be("Review me");
        result.Description.Should().Be("Closes #3");
        result.BranchName.Should().Be("src-branch");
        result.TargetBranch.Should().Be("main");
    }

    [Fact]
    public async Task GetOpenPullRequestAsync_TokensOwnUser_SetsTheFlag()
    {
        // The mock opens the merge request as the default user, who is also the token's own user.
        var (client, projectId) = CreateServerWithMergeRequest(
            "Review me", "Closes #3", "src-branch", "main");
        var iid = (int)client.GetMergeRequest(projectId).All.Single().Iid;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetOpenPullRequestAsync(iid, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Author.Should().Be("TestUser");
        result.IsAuthorVerified.Should().BeTrue("the author is the token's own user");
    }

    [Fact]
    public async Task GetOpenPullRequestAsync_ClosedMr_ReturnsNull()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Done", "desc", "src-branch", "main");
        var mergeRequests = client.GetMergeRequest(projectId);
        var iid = mergeRequests.All.Single().Iid;
        mergeRequests.Close(iid);
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetOpenPullRequestAsync((int)iid, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetOpenPullRequestAsync_UnknownMr_ReturnsNull()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetOpenPullRequestAsync(999, CancellationToken.None);

        result.Should().BeNull();
    }

    #endregion

    #region GetAgentPullRequestsAsync

    [Fact]
    public async Task GetAgentPullRequestsAsync_NoMatchingMrs_ReturnsEmpty()
    {
        var (client, projectId) = CreateServerWithMergeRequest(
            "Unrelated MR", "desc", "unrelated-branch", "main");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetAgentPullRequestsAsync("999", CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_MatchingBranch_ReturnsMr()
    {
        // The branch prefix is "feature/auto-{issueId}-"
        var config = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: "feature/auto-42-impl",
                        title: "Agent MR", description: "Auto", targetBranch: "main");
                });

        var server = config.BuildServer();
        var client = server.CreateClient();
        var projects = client.Projects.Accessible.ToList();
        var projectId = (int)projects.First().Id;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetAgentPullRequestsAsync("42", CancellationToken.None);

        result.Should().ContainSingle();
        result[0].BranchName.Should().Be("feature/auto-42-impl");
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_MatchingBranch_IncludesDraftStatus()
    {
        var config = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: "feature/auto-7-fix",
                        title: "Draft: Agent MR", description: "Auto", targetBranch: "main");
                });

        var server = config.BuildServer();
        var client = server.CreateClient();
        var projects = client.Projects.Accessible.ToList();
        var projectId = (int)projects.First().Id;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetAgentPullRequestsAsync("7", CancellationToken.None);

        result.Should().ContainSingle();
        result[0].IsDraft.Should().BeTrue();
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_DefaultIdentifier_ReturnsEmpty()
    {
        // IssueIdentifier is a non-nullable struct; default(IssueIdentifier) has Value = null.
        // The null guard in GetAgentPullRequestsAsync returns early without querying the server.
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var result = await provider.GetAgentPullRequestsAsync(default, CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_PipelineGeneratedComments_AreFiltered()
    {
        // Verifies acceptance criterion 3: IsPipelineGeneratedComment filter must be applied
        // via shared code and verified by tests.
        var config = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: "feature/auto-55-fix",
                        title: "Agent MR", description: "Auto", targetBranch: "main");
                });

        var server = config.BuildServer();
        var client = server.CreateClient();
        var projectId = (int)client.Projects.Accessible.First().Id;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mr = client.GetMergeRequest(projectId)
            .Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();
        var mrIid = (int)mr.Iid;

        var discussionClient = client.GetMergeRequest(projectId).Discussions(mrIid);
        // Pipeline-generated comment (must be filtered)
        discussionClient.Add(new MergeRequestDiscussionCreate
        {
            Body = "## 🤖 Pipeline generated review\nSome findings..."
        });
        // Another pipeline-generated comment via agent: prefix
        discussionClient.Add(new MergeRequestDiscussionCreate
        {
            Body = "<!-- agent:pr-review --> review body"
        });
        // Human review comment (must be included)
        discussionClient.Add(new MergeRequestDiscussionCreate
        {
            Body = "Real human review comment"
        });

        var result = await provider.GetAgentPullRequestsAsync("55", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].ReviewComments.Should().ContainSingle("only the non-pipeline-generated comment should remain");
        result[0].ReviewComments[0].Body.Should().Be("Real human review comment");
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_ReviewCommentsCappedAt50_GitLab()
    {
        // Verifies acceptance criterion 3: Take(50) cap must be applied via shared code.
        // Create an MR and add 51 non-pipeline-generated discussion notes.
        var config = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: "feature/auto-56-fix",
                        title: "Agent MR 56", description: "Auto", targetBranch: "main");
                });

        var server = config.BuildServer();
        var client = server.CreateClient();
        var projectId = (int)client.Projects.Accessible.First().Id;
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        var mr = client.GetMergeRequest(projectId)
            .Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();
        var mrIid = (int)mr.Iid;

        var discussionClient = client.GetMergeRequest(projectId).Discussions(mrIid);
        // Add 51 normal (non-pipeline-generated) comments
        for (var i = 1; i <= 51; i++)
        {
            discussionClient.Add(new MergeRequestDiscussionCreate
            {
                Body = $"Review comment {i}"
            });
        }

        var result = await provider.GetAgentPullRequestsAsync("56", CancellationToken.None);

        result.Should().HaveCount(1);
        // TODO [WARNING]: This assertion uses BeLessThanOrEqualTo(50) which would also pass if
        // the cap were accidentally removed and 51 comments returned (it would fail), but would
        // also pass if all comments were silently dropped (count = 0). Use Be(50) to assert the
        // exact expected count when exactly 51 non-pipeline comments are added.
        result[0].ReviewComments.Count.Should().BeLessThanOrEqualTo(50,
            "GetAgentPullRequestsAsync must cap review comments at 50");
    }

    [Fact]
    public async Task GetAgentPullRequestsAsync_ReporterNote_IsDropped_GitLab()
    {
        var (server, client, projectId, mrIid, rep) = CreateServerWithReporterAndAgentMergeRequest("feature/auto-57-fix");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        server.CreateClient(rep).GetMergeRequest(projectId).Discussions(mrIid)
            .Add(new MergeRequestDiscussionCreate { Body = "From a reporter" });
        client.GetMergeRequest(projectId).Discussions(mrIid)
            .Add(new MergeRequestDiscussionCreate { Body = "From the token's user" });

        var result = await provider.GetAgentPullRequestsAsync("57", CancellationToken.None);

        result.Should().ContainSingle();
        result[0].ReviewComments.Should().ContainSingle()
            .Which.Body.Should().Be("From the token's user");
    }

    /// <summary>
    /// A project whose default user (the token's own user) is a maintainer and whose user "Rep" is a Reporter: on the
    /// project, and not verified. Has one open agent merge request.
    /// </summary>
    private static (GitLabServer Server, IGitLabClient Client, int ProjectId, int MergeRequestIid, NGitLab.Mock.User Reporter)
        CreateServerWithReporterAndAgentMergeRequest(string sourceBranch)
    {
        var server = new GitLabConfig()
            .WithUser("TestUser", isDefault: true)
            .WithUser("Rep")
            .WithProject("TestProject", @namespace: "TestUser", addDefaultUserAsMaintainer: true,
                initialCommit: true, defaultBranch: "main", configure: project =>
                {
                    project.WithMergeRequest(sourceBranch: sourceBranch, title: "Agent MR",
                        targetBranch: "main", description: "Auto");
                })
            .BuildServer();

        var client = server.CreateClient();
        var projectId = (int)client.Projects.Accessible.First().Id;
        var mr = client.GetMergeRequest(projectId).Get(new MergeRequestQuery { State = MergeRequestState.opened }).First();
        var rep = server.Users.First(u => u.UserName == "Rep");
        server.AllProjects.First().Permissions.Add(new NGitLab.Mock.Permission(rep, AccessLevel.Reporter));
        return (server, client, projectId, (int)mr.Iid, rep);
    }

    #endregion

    #region ListPullRequestCommentsAsync — verification

    [Fact]
    public async Task ListPullRequestCommentsAsync_ReporterNote_IsUnverified_GitLab()
    {
        var (server, client, projectId, mrIid, rep) = CreateServerWithReporterAndAgentMergeRequest("feature/auto-58-fix");
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        server.CreateClient(rep).GetMergeRequest(projectId).Discussions(mrIid)
            .Add(new MergeRequestDiscussionCreate { Body = "From a reporter" });
        client.GetMergeRequest(projectId).Discussions(mrIid)
            .Add(new MergeRequestDiscussionCreate { Body = "From the token's user" });

        var result = await provider.ListPullRequestCommentsAsync(mrIid, "TestUser", CancellationToken.None);

        result.Should().HaveCount(2, "the conversation file keeps all comments");
        result.Single(c => c.Body == "From a reporter").IsVerified.Should().BeFalse();
        result.Single(c => c.Body == "From the token's user").IsVerified.Should().BeTrue();
    }

    #endregion

    #region Provider properties

    [Fact]
    public void SupportsInlineReviewComments_ReturnsTrue()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        provider.SupportsInlineReviewComments.Should().BeTrue();
    }

    [Fact]
    public void ProviderType_ReturnsGitLab()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        provider.ProviderType.Should().Be(RepositoryProviderType.GitLab);
    }

    [Fact]
    public void BaseBranch_ReturnsConfiguredBranch()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "develop");

        provider.BaseBranch.Should().Be("develop");
    }

    [Fact]
    public async Task ValidateAsync_WithMockServer_CachesProjectMetadata()
    {
        var (client, projectId) = CreateServerWithProject();
        var provider = new GitLabRepositoryProvider(client, projectId, "main");

        await provider.ValidateAsync(CancellationToken.None);

        // After validation, RepositoryFullName should reflect the project path
        provider.RepositoryFullName.Should().Contain("TestUser");
    }

    [Fact]
    public void Constructor_NullBaseBranch_Throws()
    {
        var (client, projectId) = CreateServerWithProject();

        var act = () => new GitLabRepositoryProvider(client, projectId, null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_StaticToken_InvalidApiUrl_Throws()
    {
        var act = () => new GitLabRepositoryProvider("", "token", 1, "main");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_StaticToken_InvalidScheme_Throws()
    {
        var act = () => new GitLabRepositoryProvider("ftp://gitlab.com", "token", 1, "main");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_StaticToken_EmptyToken_Throws()
    {
        var act = () => new GitLabRepositoryProvider("https://gitlab.com", "", 1, "main");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_DynamicToken_InvalidApiUrl_Throws()
    {
        Func<CancellationToken, Task<string>> tokenProvider = _ => Task.FromResult("token");

        var act = () => new GitLabRepositoryProvider("", tokenProvider, 1, "main");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_DynamicToken_NullTokenProvider_Throws()
    {
        var act = () => new GitLabRepositoryProvider("https://gitlab.com", (Func<CancellationToken, Task<string>>)null!, 1, "main");

        act.Should().Throw<ArgumentNullException>();
    }

    #endregion
}
