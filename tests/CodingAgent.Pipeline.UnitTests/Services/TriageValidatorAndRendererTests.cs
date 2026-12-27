using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="TriageResultValidator"/> and <see cref="TriageCommentRenderer"/>.</summary>
public sealed class TriageValidatorAndRendererTests
{
    private static readonly string[] Repositories = ["checkout-api", "storefront-web"];

    // ── Validator ────────────────────────────────────────────────────────────

    [Fact]
    public void Validate_CauseFoundWithoutInvestigatedChecks_Fails()
    {
        var outcome = TriageResultValidator.Validate(Result(TriageVerdict.CauseFound) with { Investigated = [] }, Repositories, "checkout-api");

        outcome.Result.Should().BeNull();
        outcome.Error.Should().Contain("investigated");
    }

    [Fact]
    public void Validate_NoSummary_Fails()
    {
        TriageResultValidator.Validate(Result(TriageVerdict.NotABug) with { Summary = " " }, Repositories, "checkout-api")
            .Error.Should().Contain("summary");
    }

    [Fact]
    public void Validate_MoreThanTheMaximumDrafts_KeepsTheFirst()
    {
        var drafts = Enumerable.Range(1, TriageConstants.MaxDrafts + 2).Select(i => Draft($"Fix {i}")).ToList();

        var outcome = TriageResultValidator.Validate(Result(TriageVerdict.CauseFound) with { Drafts = drafts }, Repositories, "checkout-api");

        outcome.Result!.Drafts.Should().HaveCount(TriageConstants.MaxDrafts);
        outcome.Result.Drafts[0].Title.Should().Be("Fix 1");
        outcome.Warnings.Should().Contain(w => w.Contains("beyond the first"));
    }

    [Fact]
    public void Validate_DropsDraftsWithoutTitleOrBody_AndRenumbersTheRest()
    {
        var drafts = new[] { Draft("") , Draft("Keep") , Draft("No body") with { Body = "" } };

        var outcome = TriageResultValidator.Validate(Result(TriageVerdict.CauseFound) with { Drafts = drafts }, Repositories, "checkout-api");

        outcome.Result!.Drafts.Should().ContainSingle().Which.Should().Match<TriageDraft>(d => d.Title == "Keep" && d.Id == "d1");
        outcome.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public void Validate_UnknownRepository_GoesToTheExecutor_WithAWarningOnTheDraft()
    {
        var outcome = TriageResultValidator.Validate(
            Result(TriageVerdict.CauseFound) with { Drafts = [Draft("Fix") with { TargetRepository = "billing" }] },
            Repositories, "checkout-api");

        var draft = outcome.Result!.Drafts.Single();
        draft.TargetRepository.Should().Be("checkout-api");
        draft.Warning.Should().Contain("billing");
    }

    [Fact]
    public void Validate_RepositoryNameInOtherCase_IsCanonicalised()
    {
        var outcome = TriageResultValidator.Validate(
            Result(TriageVerdict.CauseFound) with { Drafts = [Draft("Fix") with { TargetRepository = "STOREFRONT-web" }] },
            Repositories, "checkout-api");

        outcome.Result!.Drafts.Single().Should().Match<TriageDraft>(d => d.TargetRepository == "storefront-web" && d.Warning == null);
    }

    [Fact]
    public void Validate_InconclusiveWithoutQuestions_AddsAGenericQuestion()
    {
        var outcome = TriageResultValidator.Validate(Result(TriageVerdict.Inconclusive), Repositories, "checkout-api");

        outcome.Result!.Questions.Should().ContainSingle().Which.Question.Should().Be(TriageResultValidator.GenericQuestion);
    }

    [Fact]
    public void Validate_CutsLongFieldsAndLongLists()
    {
        var result = Result(TriageVerdict.CauseFound) with
        {
            Summary = new string('s', TriageResultValidator.MaxSummaryChars + 50),
            Investigated = Enumerable.Range(1, TriageResultValidator.MaxListItems + 5)
                .Select(i => new TriageCheck { Check = $"c{i}", Where = "w", Result = "r" }).ToList(),
            Drafts = [Draft("Fix") with { Body = new string('b', TriageConstants.MaxDraftBodyChars + 10) }],
        };

        var validated = TriageResultValidator.Validate(result, Repositories, "checkout-api").Result!;

        validated.Summary.Length.Should().Be(TriageResultValidator.MaxSummaryChars + 1);
        validated.Investigated.Should().HaveCount(TriageResultValidator.MaxListItems);
        validated.Drafts.Single().Body.Should().EndWith("…(cut)");
    }

    // ── Renderer ─────────────────────────────────────────────────────────────

    [Fact]
    public void Render_StartsWithTheMarker_AndHasEverySection()
    {
        var comment = TriageCommentRenderer.Render(FullResult());

        comment.Should().StartWith(TriageConstants.CommentMarker);
        comment.Should().Contain("**Verdict:** cause found · **Confidence:** high · **Reproduced:** yes")
            .And.Contain("### From symptom to cause")
            .And.Contain("**Root cause:** Ack before update")
            .And.Contain("### Evidence")
            .And.Contain("### Hypotheses")
            .And.Contain("What I investigated (1 checks)")
            .And.Contain("### Not checked")
            .And.Contain("Proposed issues (1)")
            .And.Contain("Root fix → checkout-api: Ack after the update")
            .And.Contain("replace the status label with `agent:triage`");
    }

    [Fact]
    public void Render_SanitisesAgentValues_ButKeepsItsOwnMarkup()
    {
        var result = FullResult() with { Summary = "<script>alert(1)</script> ping @octocat" };

        var comment = TriageCommentRenderer.Render(result);

        comment.Should().NotContain("<script>");
        comment.Should().NotContain("@octocat");
        comment.Should().Contain("<details><summary>").And.Contain("</details>");
    }

    [Fact]
    public void Render_LinksOnlyHttpUrls()
    {
        var result = FullResult() with
        {
            Evidence =
            [
                new TriageEvidence { Id = "E1", Claim = "a", Source = "s", Link = "https://grafana.example/x" },
                new TriageEvidence { Id = "E2", Claim = "b", Source = "s", Link = "javascript:alert(1)" },
            ],
        };

        var comment = TriageCommentRenderer.Render(result);

        comment.Should().Contain("[link](https://grafana.example/x)").And.NotContain("javascript:");
    }

    [Fact]
    public void Render_EscapesPipesAndNewlinesInTableCells()
    {
        var result = FullResult() with
        {
            Evidence = [new TriageEvidence { Id = "E1", Claim = "a | b\nc", Source = "s", Query = "x | y" }],
        };

        var comment = TriageCommentRenderer.Render(result);

        comment.Should().Contain("a \\| b<br>c").And.Contain("`x \\| y`");
    }

    [Fact]
    public void Render_HugeResult_StaysWithinTheBudget_ByShorteningDraftsFirst()
    {
        var bigBody = new string('x', TriageConstants.MaxDraftBodyChars);
        var result = FullResult() with
        {
            Drafts = Enumerable.Range(1, TriageConstants.MaxDrafts)
                .Select(i => Draft($"Fix {i}") with { Body = bigBody }).ToList(),
            Investigated = Enumerable.Range(1, 60)
                .Select(i => new TriageCheck { Check = new string('c', 500), Where = "w", Result = new string('r', 500) }).ToList(),
        };

        var comment = TriageCommentRenderer.Render(result);

        comment.Length.Should().BeLessThanOrEqualTo(TriageConstants.MaxCommentChars);
        comment.Should().Contain("shortened — the full draft is in the app");
    }

    [Fact]
    public void Render_WithFooter_EndsWithFooter()
    {
        const string footer = "---\n*Model: m · Cost so far: $1.00 · Automated triage via pipeline*";

        var comment = TriageCommentRenderer.Render(FullResult(), footer);

        comment.TrimEnd().Should().EndWith(footer);
    }

    // ── Epic check: validator ────────────────────────────────────────────────

    [Theory]
    [InlineData(EpicGoalState.Partly)]
    [InlineData(EpicGoalState.Missing)]
    public void Validate_GoalsMetWithAGoalThatIsNotMet_BecomesGapsFound(EpicGoalState notMet)
    {
        var result = EpicCheck(TriageVerdict.GoalsMet, Goal("A", EpicGoalState.Met), Goal("B", notMet)) with { Drafts = [Draft("Fix")] };

        var outcome = TriageResultValidator.Validate(result, Repositories, "checkout-api");

        outcome.Result!.Verdict.Should().Be(TriageVerdict.GapsFound);
        outcome.Result.Drafts.Should().ContainSingle();
        outcome.Warnings.Should().Equal("The verdict was changed to GapsFound: it follows from the goals.");
    }

    [Fact]
    public void Validate_GapsFoundWithEveryGoalMet_BecomesGoalsMetWithoutDrafts()
    {
        var result = EpicCheck(TriageVerdict.GapsFound, Goal("A", EpicGoalState.Met), Goal("B", EpicGoalState.Met)) with
        {
            Drafts = [Draft("Fix 1"), Draft("Fix 2")],
        };

        var outcome = TriageResultValidator.Validate(result, Repositories, "checkout-api");

        outcome.Result!.Verdict.Should().Be(TriageVerdict.GoalsMet);
        outcome.Result.Drafts.Should().BeEmpty();
        outcome.Warnings.Should().Equal(
            "The verdict was changed to GoalsMet: it follows from the goals.",
            "Dropped 2 drafts: every goal is met.");
    }

    [Theory]
    [InlineData(TriageVerdict.GoalsMet, EpicGoalState.Met)]
    [InlineData(TriageVerdict.GapsFound, EpicGoalState.Missing)]
    public void Validate_EpicVerdictThatFollowsFromTheGoals_IsKeptWithoutAWarning(TriageVerdict verdict, EpicGoalState state)
    {
        var outcome = TriageResultValidator.Validate(EpicCheck(verdict, Goal("A", state)), Repositories, "checkout-api");

        outcome.Result!.Verdict.Should().Be(verdict);
        outcome.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EpicGoalState.Partly)]
    [InlineData(EpicGoalState.Missing)]
    public void Validate_TheMissingGoalIsBeyondTheLimit_StillGapsFound(EpicGoalState notMet)
    {
        var goals = Enumerable.Range(1, TriageResultValidator.MaxGoals)
            .Select(i => Goal($"G{i}", EpicGoalState.Met))
            .Append(Goal("last", notMet))
            .ToArray();

        var inPod = TriageResultValidator.Validate(EpicCheck(TriageVerdict.GoalsMet, goals), Repositories, "checkout-api");
        var inHub = TriageResultValidator.Validate(inPod.Result!, Repositories, "checkout-api");

        goals.Should().HaveCount(41);
        inPod.Result!.Verdict.Should().Be(TriageVerdict.GapsFound);
        inPod.Result.Goals.Select(g => g.Text).Should()
            .Equal(goals.Take(TriageResultValidator.MaxGoals - 1).Select(g => g.Text).Prepend("last"));
        inPod.Warnings.Should().Contain("Kept the first 40 of 41 goals.");
        inHub.Result!.Verdict.Should().Be(TriageVerdict.GapsFound);
    }

    [Fact]
    public void Validate_AsManyGoalsAsTheLimit_KeepTheirOrder()
    {
        var goals = Enumerable.Range(1, TriageResultValidator.MaxGoals - 1)
            .Select(i => Goal($"G{i}", EpicGoalState.Met))
            .Append(Goal("last", EpicGoalState.Missing))
            .ToArray();

        var validated = TriageResultValidator.Validate(EpicCheck(TriageVerdict.GapsFound, goals), Repositories, "checkout-api").Result!;

        validated.Goals.Select(g => g.Text).Should().Equal(goals.Select(g => g.Text));
    }

    [Fact]
    public void Validate_CutsLongGoalTexts()
    {
        const int max = TriageResultValidator.MaxFieldChars;
        var result = EpicCheck(TriageVerdict.GapsFound,
            Goal(new string('a', max), EpicGoalState.Missing, new string('b', max)),
            Goal(new string('c', max + 1), EpicGoalState.Missing, new string('d', max + 1)),
            Goal("short", EpicGoalState.Missing));

        var goals = TriageResultValidator.Validate(result, Repositories, "checkout-api").Result!.Goals;

        goals.Select(g => g.Text).Should().Equal(new string('a', max), new string('c', max) + "…", "short");
        goals.Select(g => g.Explanation).Should().Equal(new string('b', max), new string('d', max) + "…", null);
    }

    [Theory]
    [InlineData(TriageVerdict.GapsFound)]
    [InlineData(TriageVerdict.GoalsMet)]
    public void Validate_EpicVerdictWithoutGoals_Fails(TriageVerdict verdict)
    {
        var outcome = TriageResultValidator.Validate(Result(verdict), Repositories, "checkout-api");

        outcome.Result.Should().BeNull();
        outcome.Error.Should().Be("The epic check lists no goals.");
    }

    [Theory]
    [InlineData(TriageVerdict.GapsFound)]
    [InlineData(TriageVerdict.GoalsMet)]
    public void Validate_EpicVerdictWithoutChecks_Fails(TriageVerdict verdict)
    {
        var result = EpicCheck(verdict, Goal("A", EpicGoalState.Met)) with { Investigated = [] };

        var outcome = TriageResultValidator.Validate(result, Repositories, "checkout-api");

        outcome.Result.Should().BeNull();
        outcome.Error.Should().Be("The epic check lists nothing it investigated.");
    }

    // ── Epic check: renderer ─────────────────────────────────────────────────

    [Fact]
    public void Render_EpicCheck_ShowsTheGoalsUnderItsOwnMarker()
    {
        var result = FullResult() with
        {
            Verdict = TriageVerdict.GapsFound,
            Summary = "Two goals are open.",
            Goals =
            [
                Goal("Export works", EpicGoalState.Met, "ExportService.cs") with { EvidenceIds = ["E1"] },
                Goal("Import works", EpicGoalState.Partly, "only CSV"),
                Goal("Audit log", EpicGoalState.Missing),
            ],
        };

        var comment = TriageCommentRenderer.Render(result, isEpicCheck: true);

        comment.Should().StartWith(TriageConstants.EpicCheckMarker);
        comment.Should().NotContain(TriageConstants.CommentMarker)
            .And.NotContain("agent:triage")
            .And.NotContain("**Verdict:**");
        comment.ReplaceLineEndings("\n").Should()
            .Contain("## Epic check\n\n**Result:** gaps found\n\nTwo goals are open.\n\n### Goals\n\n" +
                     "| Goal | Result | Why |\n|---|---|---|\n" +
                     "| Export works | met | ExportService.cs (E1) |\n" +
                     "| Import works | partly met | only CSV |\n" +
                     "| Audit log | missing |  |\n\n" +
                     "### From symptom to cause")
            .And.Contain("#### 1. checkout-api: Ack after the update")
            .And.Contain("_Review, edit and create the proposed issues in Coding Agent → Triage. To check again, " +
                         "comment with your feedback or answers, then replace the status label with `agent:epic-check`._");
    }

    [Fact]
    public void Render_GoalsMet_SaysTheEpicCanBeClosed()
    {
        var comment = TriageCommentRenderer.Render(
            EpicCheck(TriageVerdict.GoalsMet, Goal("A", EpicGoalState.Met)), isEpicCheck: true);

        comment.Should().Contain("**Result:** goals met")
            .And.Contain("_Every goal is met. You can close this epic._")
            .And.NotContain("replace the status label");
    }

    [Fact]
    public void Render_EpicCheckWithoutGoals_ShowsNoGoalsTable()
    {
        var comment = TriageCommentRenderer.Render(Result(TriageVerdict.Inconclusive), isEpicCheck: true);

        comment.Should().StartWith(TriageConstants.EpicCheckMarker);
        comment.Should().Contain("**Result:** inconclusive")
            .And.Contain("replace the status label with `agent:epic-check`")
            .And.NotContain("### Goals");
    }

    [Fact]
    public void Render_OrdinaryTriageWithGoals_IsUnchanged()
    {
        var withGoals = FullResult() with { Goals = [Goal("Export works", EpicGoalState.Missing)] };

        TriageCommentRenderer.Render(withGoals).Should().Be(TriageCommentRenderer.Render(FullResult()));
    }

    [Fact]
    public void Render_EpicCheck_SanitisesAgentValues()
    {
        var result = EpicCheck(TriageVerdict.GapsFound,
            Goal("<b>goal</b> @goal-owner", EpicGoalState.Missing, "<i>why</i> @why-owner")) with
        {
            Summary = "<script>alert(1)</script> ping @summary-owner",
        };

        var comment = TriageCommentRenderer.Render(result, isEpicCheck: true);

        comment.Should().NotContain("<script>").And.NotContain("<b>").And.NotContain("<i>")
            .And.NotContain("@summary-owner").And.NotContain("@goal-owner").And.NotContain("@why-owner");
        comment.Should().Contain("&lt;script>").And.Contain("&lt;b>goal").And.Contain("&lt;i>why");
    }

    [Fact]
    public void Render_EpicCheck_EscapesPipesAndNewlinesInTheGoalsTable()
    {
        var comment = TriageCommentRenderer.Render(
            EpicCheck(TriageVerdict.GapsFound, Goal("a | b\nc", EpicGoalState.Missing, "d | e\r\nf")), isEpicCheck: true);

        comment.Should().Contain("| a \\| b<br>c | missing | d \\| e<br>f |");
    }

    [Fact]
    public void Render_EpicCheck_EscapesPipesAndNewlinesInTheEvidenceIdsOfAGoal()
    {
        var goal = Goal("A", EpicGoalState.Missing, "why") with { EvidenceIds = ["a|b", "Foo.cs\r\n| fake goal | met | x"] };

        var comment = TriageCommentRenderer.Render(EpicCheck(TriageVerdict.GapsFound, goal), isEpicCheck: true);

        comment.Should().Contain("| A | missing | why (a\\|b, Foo.cs<br>\\| fake goal \\| met \\| x) |");
    }

    [Fact]
    public void Render_EpicCheckWithManyLongGoals_KeepsTheDraftsAndTheClosingLine()
    {
        var goals = Enumerable.Range(1, TriageResultValidator.MaxGoals)
            .Select(_ => Goal(new string('g', 2_000), EpicGoalState.Missing, new string('w', 2_000)))
            .ToArray();
        var result = EpicCheck(TriageVerdict.GapsFound, goals) with { Drafts = [Draft("Close the gap")] };

        var comment = TriageCommentRenderer.Render(result, isEpicCheck: true);

        comment.Length.Should().BeLessThanOrEqualTo(TriageConstants.MaxCommentChars);
        comment.Should().Contain("#### 1. checkout-api: Close the gap")
            .And.Contain("replace the status label with `agent:epic-check`")
            .And.NotContain("…(cut");
    }

    [Fact]
    public void Render_EpicCheckOverTheLimit_CutsOnlyGoalTextsAbove300Characters()
    {
        var goals = new[]
            {
                Goal(new string('a', 300), EpicGoalState.Missing, new string('b', 300)),
                Goal(new string('c', 301), EpicGoalState.Missing, new string('d', 301)),
            }
            .Concat(Enumerable.Range(1, 20)
                .Select(_ => Goal(new string('x', 2_000), EpicGoalState.Missing, new string('y', 2_000))))
            .ToArray();

        var comment = TriageCommentRenderer.Render(EpicCheck(TriageVerdict.GapsFound, goals), isEpicCheck: true);

        comment.Should().Contain($"| {new string('a', 300)} | missing | {new string('b', 300)} |")
            .And.Contain($"| {new string('c', 300)}… | missing | {new string('d', 300)}… |");
    }

    [Fact]
    public void Render_EpicCheckThatFits_ShowsLongGoalsInFull()
    {
        var text = new string('t', 500);
        var why = new string('w', 500);

        var comment = TriageCommentRenderer.Render(
            EpicCheck(TriageVerdict.GapsFound, Goal(text, EpicGoalState.Missing, why)), isEpicCheck: true);

        comment.Should().Contain($"| {text} | missing | {why} |");
    }

    [Fact]
    public void Render_EpicCheckTooLargeAtEveryDetail_IsCutAndStaysAnEpicCheck()
    {
        // Hypotheses are never shortened, so no detail level fits
        var result = EpicCheck(TriageVerdict.GapsFound, Goal("A", EpicGoalState.Missing)) with
        {
            Hypotheses = Enumerable.Range(1, 200)
                .Select(i => new TriageHypothesis { Id = $"H{i}", Text = new string('h', 500) }).ToList(),
        };

        var comment = TriageCommentRenderer.Render(result, isEpicCheck: true);

        comment.Should().StartWith(TriageConstants.EpicCheckMarker);
        comment.Length.Should().Be(TriageConstants.MaxCommentChars);
        comment.Should().EndWith("…(cut — the full report is in Coding Agent → Triage)");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static EpicGoal Goal(string text, EpicGoalState state, string? explanation = null) =>
        new() { Text = text, State = state, Explanation = explanation };

    private static TriageResult EpicCheck(TriageVerdict verdict, params EpicGoal[] goals) => Result(verdict) with { Goals = goals };

    private static TriageResult Result(TriageVerdict verdict) => new()
    {
        Verdict = verdict,
        Summary = "summary",
        Investigated = [new TriageCheck { Check = "c", Where = "w", Result = "r" }],
    };

    private static TriageDraft Draft(string title) => new()
    {
        Id = "x",
        TargetRepository = "checkout-api",
        Title = title,
        Body = "## Problem\nbody",
    };

    private static TriageResult FullResult() => new()
    {
        Verdict = TriageVerdict.CauseFound,
        Confidence = TriageConfidence.High,
        Summary = "The worker acks before it updates the order.",
        Reproduced = true,
        CausalChain = [new TriageChainStep { Text = "Ack before update", Kind = TriageChainKind.RootCause, EvidenceIds = ["E1"] }],
        Hypotheses = [new TriageHypothesis { Id = "H1", Text = "Ack order", State = TriageHypothesisState.Confirmed }],
        Evidence = [new TriageEvidence { Id = "E1", Claim = "Ack first", Source = "code · api", Query = "Consumer.cs:58" }],
        Investigated = [new TriageCheck { Check = "Consumer", Where = "code · api", For = "H1", Result = "ack first", EvidenceIds = ["E1"] }],
        NotChecked = [new TriageGap { What = "Traces", Why = "no source" }],
        Drafts = [Draft("Ack after the update")],
    };
}
