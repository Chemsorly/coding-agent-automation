using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using Microsoft.AspNetCore.Components.Web;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>The two dispatch buttons of the pull request drawer: "Start Review" and "Start Rework".</summary>
public class PrDispatchDrawerTests : BunitContext
{
    private const string ReworkButton = "[data-testid='dispatch-pr-rework-btn']";
    private const string ReviewButton = "[data-testid='dispatch-pr-btn']";
    private const string Hint =
        "Review: agents comment on the changes. Rework: an agent makes the changes that the comments ask for and pushes them.";
    private const string ForkHint = "This PR comes from a fork, so an agent cannot push changes to it.";

    private readonly List<PullRequestSummary> _reviews = [];
    private readonly List<PullRequestSummary> _reworks = [];

    private static PullRequestSummary Pr(int number, bool fromFork = false) => new()
    {
        Number = number,
        Identifier = $"{number}",
        Title = $"PR {number}",
        Description = "",
        Labels = [],
        BranchName = $"feat/{number}",
        TargetBranch = "main",
        Url = $"https://example.test/pull/{number}",
        IsDraft = false,
        IsFromFork = fromFork
    };

    private IRenderedComponent<PrDispatchDrawer> RenderDrawer(
        IReadOnlyList<PullRequestSummary> prs, bool canDispatch = true, bool implementationEnabled = true, bool isDispatching = false) =>
        Render<PrDispatchDrawer>(p => p
            .Add(c => c.IsOpen, true)
            .Add(c => c.Template, new PipelineJobTemplate
            {
                Id = "t",
                Name = "T",
                IssueProviderId = "i",
                RepoProviderId = "r",
                ImplementationEnabled = implementationEnabled
            })
            .Add(c => c.PullRequests, prs)
            .Add(c => c.IsLoading, false)
            .Add(c => c.IsDispatching, isDispatching)
            .Add(c => c.HasMore, false)
            .Add(c => c.Page, 1)
            .Add(c => c.GetProcessingStatus, _ => null)
            .Add(c => c.CanDispatch, canDispatch)
            .Add(c => c.OnDispatch, (PullRequestSummary pr) => _reviews.Add(pr))
            .Add(c => c.OnDispatchRework, (PullRequestSummary pr) => _reworks.Add(pr)));

    private static void Select(IRenderedComponent<PrDispatchDrawer> cut, int number) =>
        cut.Find($"[data-testid='pr-row-{number}']").Click();

    private static IEnumerable<string> Paragraphs(IRenderedComponent<PrDispatchDrawer> cut) =>
        cut.FindAll("p").Select(p => p.TextContent.Trim());

    [Fact]
    public void SelectedPr_HasASecondaryReworkButton_AndTheHint()
    {
        var cut = RenderDrawer([Pr(4), Pr(5)]);

        Select(cut, 5);

        var button = cut.Find(ReworkButton);
        button.TextContent.Trim().Should().Be("Start Rework on PR #5");
        button.ClassName.Should().Be("btn-edit");
        button.HasAttribute("disabled").Should().BeFalse();
        cut.Find(ReviewButton).TextContent.Trim().Should().Be("Start Review on PR #5");
        Paragraphs(cut).Should().Equal(Hint);
    }

    [Fact]
    public void ReworkButton_CallsOnlyTheReworkCallback_AndClosesTheSelection()
    {
        var selected = Pr(5);
        var cut = RenderDrawer([Pr(4), selected]);
        Select(cut, 5);

        cut.Find(ReworkButton).Click();

        _reworks.Should().ContainSingle().Which.Should().BeSameAs(selected);
        _reviews.Should().BeEmpty();
        cut.FindAll(ReworkButton).Should().BeEmpty("the selection is cleared, as after a review");
    }

    [Fact]
    public void ReviewButton_CallsOnlyTheReviewCallback()
    {
        var selected = Pr(5);
        var cut = RenderDrawer([Pr(4), selected]);
        Select(cut, 5);

        cut.Find(ReviewButton).Click();

        _reviews.Should().ContainSingle().Which.Should().BeSameAs(selected);
        _reworks.Should().BeEmpty();
    }

    [Fact]
    public void TemplateWithoutImplementation_HasNoReworkButtonAndNoHint()
    {
        var cut = RenderDrawer([Pr(5)], implementationEnabled: false);

        Select(cut, 5);

        cut.FindAll(ReworkButton).Should().BeEmpty();
        cut.FindAll(ReviewButton).Should().ContainSingle();
        Paragraphs(cut).Should().BeEmpty();
    }

    [Fact]
    public void UserWhoCannotDispatch_HasNoButtonAndNoHint()
    {
        var cut = RenderDrawer([Pr(5)], canDispatch: false);

        Select(cut, 5);

        cut.FindAll(ReworkButton).Should().BeEmpty();
        cut.FindAll(ReviewButton).Should().BeEmpty();
        Paragraphs(cut).Should().BeEmpty();
    }

    [Fact]
    public void PrFromAFork_HasADisabledReworkButton_AndSaysWhy()
    {
        var cut = RenderDrawer([Pr(5, fromFork: true)]);

        Select(cut, 5);

        cut.Find(ReworkButton).HasAttribute("disabled").Should().BeTrue();
        cut.Find(ReviewButton).HasAttribute("disabled").Should().BeFalse("a fork can still be reviewed");
        Paragraphs(cut).Should().Equal(ForkHint);
    }

    [Fact]
    public void WhileDispatching_TheReworkButtonIsDisabled()
    {
        var cut = RenderDrawer([Pr(5)], isDispatching: true);

        Select(cut, 5);

        cut.Find(ReworkButton).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void EnterInTheList_StillStartsAReview()
    {
        var cut = RenderDrawer([Pr(5)]);

        cut.Find(".agent-history-list").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        cut.Find(".agent-history-list").KeyDown(new KeyboardEventArgs { Key = "Enter" });

        _reviews.Should().ContainSingle().Which.Number.Should().Be(5);
        _reworks.Should().BeEmpty();
    }
}
