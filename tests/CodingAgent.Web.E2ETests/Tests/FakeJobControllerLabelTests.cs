using CodingAgent.Pipeline.Models;
using CodingAgent.Web.E2ETests.Fakes;
using CodingAgent.Web.E2ETests.Infrastructure;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Headless tests of the in-progress label <see cref="FakeJobController"/> sets when it dispatches a Pending item. The
/// item goes to an agent that only the registry knows, so no hub pickup writes the same label.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class FakeJobControllerLabelTests : HeadlessE2ETestBase
{
    private const string Selector = "kiro,dotnet";

    public FakeJobControllerLabelTests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task IssueItem_WhenRemovingTheOldLabelFails_GetsInProgressAddedOnceAndStillRemovesTheOtherOldLabel()
    {
        const string issueIdentifier = "900";
        Fixture.IssueProvider.Issues.Add(new IssueDetail
        {
            Identifier = issueIdentifier,
            Title = "Label swap with a failing remove",
            Description = string.Empty,
            Labels = [AgentLabels.Next, AgentLabels.Error],
            IsAuthorVerified = true
        });
        // All three attempts at the first old label fail. A strict swap would stop there, and a caller that
        // repeated the swap would add the label again.
        Fixture.IssueProvider.Faults.FailNext(nameof(InMemoryIssueProvider.RemoveLabelAsync), times: 3);
        RegisterIdleAgentWithoutConnection();

        var workItemId = await InsertPendingWorkItemAsync(issueIdentifier, Selector);
        await Fixture.JobController.WaitForFullPassAsync();

        Assert.Equal([workItemId], Fixture.JobController.ClaimedWorkItemIds.ToList());
        Assert.Equal(
            [(issueIdentifier, AgentLabels.InProgress, true)],
            Fixture.IssueProvider.LabelChanges.Where(c => c.Added));
        var labels = Fixture.IssueProvider.Issues.Single(i => i.Identifier == issueIdentifier).Labels;
        Assert.Equal(2, labels.Count);
        Assert.Contains(AgentLabels.InProgress, labels);
        Assert.Single(labels, l => l == AgentLabels.Next || l == AgentLabels.Error);
        Assert.Empty(Fixture.RepositoryProvider.PrLabelChanges);
    }

    [Fact]
    public async Task ReviewItem_GetsInProgressOnItsPullRequestOnly()
    {
        const int prNumber = 77;
        RegisterIdleAgentWithoutConnection();

        var workItemId = await InsertPendingWorkItemAsync("77", Selector, taskType: WorkItemTaskType.Review);
        await Fixture.JobController.WaitForFullPassAsync();

        Assert.Equal([workItemId], Fixture.JobController.ClaimedWorkItemIds.ToList());
        Assert.Equal(
            [("Add", prNumber, AgentLabels.InProgress)],
            Fixture.RepositoryProvider.PrLabelChanges.Where(c => c.Action == "Add"));
        Assert.Empty(Fixture.IssueProvider.LabelChanges);
    }

    /// <summary>An idle agent with no <see cref="FakeAgentClient"/>: the controller dispatches to it, and nothing picks the item up.</summary>
    private void RegisterIdleAgentWithoutConnection() =>
        Fixture.AgentRegistry.Register(
            new AgentRegistrationMessage
            {
                AgentId = "registry-only-label-agent",
                Hostname = "registry-only",
                Labels = Selector.Split(',')
            },
            "no-connection");
}
