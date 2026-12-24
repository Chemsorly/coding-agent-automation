using AwesomeAssertions;
using NGitLab;
using NGitLab.Mock;
using NGitLab.Mock.Config;
using NGitLab.Models;
using CodingAgent.Infrastructure.GitLab;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// <see cref="GitLabIssueProvider.UpdateCommentAsync"/> edits only a note of the given issue that the token's own user
/// wrote: an edited note keeps its author, so editing a maintainer's note would make the new text read as theirs.
/// </summary>
public class GitLabIssueProviderUpdateCommentOwnershipTests
{
    private static (GitLabServer Server, IGitLabClient PipelineClient, int ProjectId) BuildServer()
    {
        var server = new GitLabConfig()
            .WithUser("Pipeline", isDefault: true)
            .WithUser("Maintainer")
            .WithProject("TestProject", @namespace: "Pipeline", addDefaultUserAsMaintainer: true)
            .BuildServer();

        var client = server.CreateClient();
        var projectId = (int)client.Projects.Accessible.First().Id;
        var maintainer = server.Users.First(u => u.UserName == "Maintainer");
        server.AllProjects.First().Permissions.Add(new Permission(maintainer, AccessLevel.Maintainer));
        return (server, client, projectId);
    }

    private static async Task<long> CreateIssueAsync(IGitLabClient client, int projectId) =>
        (await client.Issues.CreateAsync(new IssueCreate { ProjectId = projectId, Title = "t" }, CancellationToken.None)).IssueId;

    private static long AddNote(IGitLabClient author, int projectId, long issueIid, string body) =>
        author.GetProjectIssueNoteClient(projectId).Create(new ProjectIssueNoteCreate { IssueId = issueIid, Body = body }).NoteId;

    private static string NoteBody(IGitLabClient client, int projectId, long issueIid, long noteId) =>
        client.GetProjectIssueNoteClient(projectId).ForIssue(issueIid).Single(n => n.NoteId == noteId).Body;

    [Fact]
    public async Task UpdateCommentAsync_WhenThePipelineWroteTheNoteOnThisIssue_ShouldUpdateIt()
    {
        var (_, client, projectId) = BuildServer();
        var issue = await CreateIssueAsync(client, projectId);
        var noteId = AddNote(client, projectId, issue, "## 🤖 Agent Analysis\nold");

        await new GitLabIssueProvider(client, projectId)
            .UpdateCommentAsync(issue.ToString(), noteId, "## 🤖 Agent Analysis\nnew", CancellationToken.None);

        NoteBody(client, projectId, issue, noteId).Should().Be("## 🤖 Agent Analysis\nnew");
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenAnotherAccountWroteTheNote_ShouldRefuseAndKeepTheNote()
    {
        var (server, client, projectId) = BuildServer();
        var issue = await CreateIssueAsync(client, projectId);
        var maintainer = server.CreateClient(server.Users.First(u => u.UserName == "Maintainer"));
        var noteId = AddNote(maintainer, projectId, issue, "Please keep the auth check.");

        var act = () => new GitLabIssueProvider(client, projectId)
            .UpdateCommentAsync(issue.ToString(), noteId, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not written by this pipeline's account*");
        NoteBody(client, projectId, issue, noteId).Should().Be("Please keep the auth check.");
    }

    [Fact]
    public async Task UpdateCommentAsync_WhenTheNoteIsOnAnotherIssue_ShouldRefuseAndKeepTheNote()
    {
        var (_, client, projectId) = BuildServer();
        var ownIssue = await CreateIssueAsync(client, projectId);
        var otherIssue = await CreateIssueAsync(client, projectId);
        var noteId = AddNote(client, projectId, otherIssue, "plan of another epic");

        var act = () => new GitLabIssueProvider(client, projectId)
            .UpdateCommentAsync(ownIssue.ToString(), noteId, "edited", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        NoteBody(client, projectId, otherIssue, noteId).Should().Be("plan of another epic");
    }
}
