using System.Diagnostics.Metrics;
using AwesomeAssertions;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Web.UnitTests;

/// <summary>
/// Review dispatch with closing references that name their repository (<c>owner/repo#N</c> or an issue URL):
/// the pull request body uses them when the issue tracker is another repository than the code repository (#4985).
/// The run's tracker is <c>acme/issues</c>.
/// </summary>
public partial class DispatchOrchestrationServiceTests
{
    private const string TrackerIssueUrl = "https://github.com/acme/issues/issues/";

    private static readonly AsyncLocal<object?> LinkedIssueMetricFlow = new();

    [Theory]
    [InlineData("My PR", "Closes acme/issues#12", TrackerIssueUrl + "12")]
    [InlineData("My PR", "Closes https://github.com/acme/issues/issues/12", TrackerIssueUrl + "12")]
    [InlineData("My PR", "Closes https://gitlab.com/acme/issues/-/issues/12", "https://gitlab.com/acme/issues/-/work_items/12")]
    [InlineData("My PR", "Closes https://gitlab.com/acme/issues/-/work_items/12", "https://gitlab.com/acme/issues/-/issues/12")]
    [InlineData("feat: thing, closes acme/issues#12", "No reference here", TrackerIssueUrl + "12")]
    public async Task ReviewDispatch_QualifiedReferenceToTheTracker_LinksTheIssue(
        string prTitle, string prDescription, string issueUrl)
    {
        var issues = TrackerWithIssues(_ => issueUrl);

        var request = await DispatchReviewAsync(issues, prDescription, prTitle);

        request.LinkedIssueContexts.Should().ContainSingle().Which.Identifier.Should().Be("12");
    }

    [Fact]
    public async Task ReviewDispatch_ForeignRepositoryReference_LinksNothing()
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);

        var request = await DispatchReviewAsync(issues, "Closes other/repo#12");

        request.LinkedIssueContexts.Should().BeNull();
        issues.Verify(p => p.GetIssueAsync("12", It.IsAny<CancellationToken>()), Times.Once,
            "the tracker issue with that number is loaded and compared, not skipped");
    }

    [Fact]
    public async Task ReviewDispatch_TrackerIssueWithoutUrl_QualifiedReferenceLinksNothing()
    {
        var issues = TrackerWithIssues(_ => null);

        var request = await DispatchReviewAsync(issues, "Closes acme/issues#12");

        request.LinkedIssueContexts.Should().BeNull();
        issues.Verify(p => p.GetIssueAsync("12", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Closes other/repo#12\nCloses #12")]
    [InlineData("Closes https://github.com/other/repo/issues/12")]
    public async Task ReviewDispatch_NumberAlsoLinkedByAnExistingForm_StaysLinked(string prDescription)
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);

        var request = await DispatchReviewAsync(issues, prDescription);

        request.LinkedIssueContexts.Should().ContainSingle().Which.Identifier.Should().Be("12");
    }

    [Theory]
    // The first linked issue is the review's primary issue, so a mentioned URL must not move ahead.
    [InlineData("See https://github.com/acme/issues/issues/3\nCloses acme/issues#12", new[] { "12", "3" })]
    // A foreign "fixes <URL>" is still linked as a URL mention, behind the tracker's closing reference.
    [InlineData("Fixes https://github.com/other/repo/issues/99\nCloses acme/issues#12", new[] { "12", "99" })]
    // Bare references keep their rank before qualified ones.
    [InlineData("Closes acme/issues#12\nCloses #7", new[] { "7", "12" })]
    // Five mentioned URLs don't push the closing reference out of the five linked issues.
    [InlineData("""
        See https://github.com/acme/issues/issues/1 https://github.com/acme/issues/issues/2
        https://github.com/acme/issues/issues/3 https://github.com/acme/issues/issues/4
        https://github.com/acme/issues/issues/5
        Closes acme/issues#12
        """, new[] { "12", "1", "2", "3", "4" })]
    public async Task ReviewDispatch_ClosingReferences_ComeFirst(string prDescription, string[] expected)
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);

        var request = await DispatchReviewAsync(issues, prDescription);

        request.LinkedIssueContexts!.Select(i => i.Identifier).Should().Equal(expected);
    }

    [Theory]
    [InlineData("See https://github.com/acme/issues/issues/7", new[] { "7" })]
    [InlineData("Closes acme/issues#12\nSee https://github.com/acme/issues/issues/3", new[] { "12", "3" })]
    public async Task ReviewDispatch_ForeignReferences_TakeNoSlotOfTheFiveLinkedIssues(
        string trackerReferences, string[] expected)
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);

        var request = await DispatchReviewAsync(issues, ForeignReferences(5) + trackerReferences);

        request.LinkedIssueContexts!.Select(i => i.Identifier).Should().Equal(expected);
    }

    [Fact]
    public async Task ReviewDispatch_FiveIssuesLinked_LooksUpNoMore()
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);

        var request = await DispatchReviewAsync(issues, string.Join('\n',
            Enumerable.Range(1, 6).Select(number => $"Closes acme/issues#{number}")));

        request.LinkedIssueContexts!.Select(i => i.Identifier).Should().Equal("1", "2", "3", "4", "5");
        issues.Verify(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Exactly(5));
    }

    [Theory]
    [InlineData(14, true)]
    [InlineData(15, false)]
    public async Task ReviewDispatch_ReferencesThatLinkNothing_LookupsStayBounded(int foreignCount, bool linked)
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);

        var request = await DispatchReviewAsync(issues, ForeignReferences(foreignCount) + "Closes acme/issues#12");

        (request.LinkedIssueContexts is not null).Should().Be(linked);
        issues.Verify(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Exactly(15));
    }

    [Fact]
    public async Task ReviewDispatch_QualifiedReferenceToTheTracker_CountsAsClosingKeyword()
    {
        var issues = TrackerWithIssues(number => TrackerIssueUrl + number);
        var marker = new object();
        LinkedIssueMetricFlow.Value = marker;
        var sources = new List<string?>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "pipeline.dispatch.linked_issues_resolved")
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            // Other tests emit the same process-wide counter in parallel.
            if (!ReferenceEquals(LinkedIssueMetricFlow.Value, marker))
                return;
            foreach (var tag in tags)
            {
                for (var i = 0; tag.Key == "source" && i < value; i++)
                    sources.Add(tag.Value as string);
            }
        });
        listener.Start();

        // #12 is a closing reference that the issue URL parser finds too; #3 is only mentioned.
        await DispatchReviewAsync(issues,
            "See https://github.com/acme/issues/issues/3\nCloses https://github.com/acme/issues/issues/12");

        sources.Should().BeEquivalentTo("closing_keyword", "issue_url");
    }

    /// <summary>Closing references to other/lib#101 and up, one per line.</summary>
    private static string ForeignReferences(int count) =>
        string.Concat(Enumerable.Range(101, count).Select(number => $"Fixes other/lib#{number}\n"));

    private static Mock<IIssueProvider> TrackerWithIssues(Func<string, string?> issueUrl)
    {
        var issues = new Mock<IIssueProvider>();
        issues.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IssueIdentifier id, CancellationToken _) => new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = id.Value,
                Title = $"Issue {id}",
                Description = "## Requirements\nDo the thing",
                Labels = [],
                Url = issueUrl(id.Value)
            });
        return issues;
    }

    private async Task<JobDistributionRequest> DispatchReviewAsync(
        Mock<IIssueProvider> issues, string prDescription, string prTitle = "My PR")
    {
        SetupStandardMocks();
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(issues.Object);
        DispatchOrchestrationService service = CreateService();

        var request = await service.PrepareReviewDistributionRequestAsync(
            new ReviewDispatchRequest
            {
                PrIdentifier = "42",
                PrNumber = 42,
                PrBranchName = "feature/my-pr",
                PrTitle = prTitle,
                PrDescription = prDescription,
                PrAuthor = "dev-user",
                PrUrl = "https://github.com/acme/app/pull/42",
                PrTargetBranch = "main",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                InitiatedBy = "review-loop"
            },
            TestProject, CancellationToken.None);

        return request.Should().NotBeNull().And.Subject.As<JobDistributionRequest>();
    }
}
