using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="TriagePromptBuilder"/> and <see cref="TriageResultParser"/>.</summary>
public sealed class TriagePromptAndParserTests
{
    private static readonly DecompositionProjectContext Project = new()
    {
        ProjectName = "Shop",
        Repositories = [new RepositoryTarget { TemplateName = "checkout-api", Description = "" }],
    };

    // ── Prompts ──────────────────────────────────────────────────────────────

    [Fact]
    public void InvestigationPrompt_NamesTheInputsAndTheOutput()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: false, Project);

        prompt.Should().Contain(AgentWorkspacePaths.IssueContextFilePath)
            .And.Contain(AgentWorkspacePaths.TriageContextFilePath)
            .And.Contain(AgentWorkspacePaths.OpenIssuesDirectory)
            .And.Contain(AgentWorkspacePaths.ProjectContextFilePath)
            .And.Contain(AgentWorkspacePaths.TriageResultFilePath);
    }

    [Fact]
    public void InvestigationPrompt_AsksWhetherTheProblemWasFixed_ByTheIndexAndTheGitHistory()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: false, Project);

        prompt.Should().Contain("Was this already reported or fixed?")
            .And.Contain($"`{AgentWorkspacePaths.ClosedIssuesIndexFilePath}`")
            .And.Contain($"`{AgentWorkspacePaths.ClosedIssuesDirectory}/`")
            .And.Contain("read the section of the affected repository")
            .And.Contain("search the other sections")
            .And.Contain("do not read them all")
            .And.Contain("git log --all")
            .And.Contain("not every project names issues in its commits")
            .And.Contain("Closed does not always mean fixed")
            .And.Contain("only because the title matches");
    }

    [Fact]
    public void InvestigationPrompt_AsksSeparatelyWhetherTheFixWasInTheRunningVersion()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: false, Project);

        prompt.Should().Contain("Is the fix in the version that was running?")
            .And.Contain("git tag --contains")
            .And.Contain("git branch -r --contains")
            .And.Contain("Fixed but not released is a valid result")
            .And.Contain("the newest commit is not necessarily the deployed one");
    }

    [Fact]
    public void ReviewPrompt_NamesTheClosedIssuesIndexAndFolder()
    {
        TriagePromptBuilder.BuildReviewPrompt(reportToTracker: false)
            .Should().Contain($"`{AgentWorkspacePaths.ClosedIssuesIndexFilePath}`")
            .And.Contain($"`{AgentWorkspacePaths.ClosedIssuesDirectory}/`");
    }

    [Fact]
    public void InvestigationPrompt_AsksForHypothesesEvidenceAndTheInvestigatedList()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: false, Project);

        prompt.Should().Contain("at least three different hypotheses")
            .And.Contain("Record every check")
            .And.Contain("Every claim needs evidence")
            .And.Contain("`investigated` is required")
            .And.Contain("inconclusive");
    }

    [Fact]
    public void InvestigationPrompt_ForbidsWritesAndPushes()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: false, Project);

        prompt.Should().Contain("Never write to external systems")
            .And.Contain("Never create branches, commits, pushes or pull requests");
    }

    [Fact]
    public void InvestigationPrompt_CapsTheDrafts()
    {
        TriagePromptBuilder.BuildInvestigationPrompt(false, Project)
            .Should().Contain($"at most **{TriageConstants.MaxDrafts}** drafts");
    }

    [Fact]
    public void InvestigationPrompt_RequiresDependencyExamplesInCodeWithPlaceholders()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(false, Project);

        prompt.Should().Contain("must be written inside an inline code span or fenced code block")
            .And.Contain("placeholder such as `<url>` or `<n>`")
            .And.Contain("Never write such an example in plain prose");
    }

    [Fact]
    public void InvestigationPrompt_ForATracker_ForbidsPastedLogsAndQuotesOfOtherTriages()
    {
        var tracker = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: true, Project);
        var app = TriagePromptBuilder.BuildInvestigationPrompt(reportToTracker: false, Project);

        tracker.Should().Contain("may be public").And.Contain("Do not quote other triages");
        app.Should().NotContain("may be public");
    }

    [Fact]
    public void InvestigationPrompt_WithoutProject_DoesNotMentionTheProjectContext()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(false, projectContext: null);

        prompt.Should().NotContain(AgentWorkspacePaths.ProjectContextFilePath).And.NotContain("targetRepository` to the repository");
    }

    [Fact]
    public void InvestigationPrompt_NamesTheMcpServersOfTheRun()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(false, Project, ["observability", "tracker"]);

        prompt.Should().Contain("MCP servers configured for this run: `observability`, `tracker`.");
    }

    [Fact]
    public void InvestigationPrompt_WithoutMcpServers_SaysNoneAreConfigured()
    {
        TriagePromptBuilder.BuildInvestigationPrompt(false, Project, [])
            .Should().Contain("No MCP servers are configured for this run");
    }

    [Fact]
    public void InvestigationPrompt_LooksUpWhatTheReportNames_AndNeedsAFailedCallToCallASourceUnavailable()
    {
        var prompt = TriagePromptBuilder.BuildInvestigationPrompt(false, Project, ["observability"]);

        prompt.Should().Contain("Look up what the report names")
            .And.Contain("A source is unavailable only when a call to it failed")
            .And.Contain("can be a preset")
            .And.Contain("not a fact")
            .And.Contain("\"reproduced\": false")
            .And.NotContain("no trace source connected");
    }

    [Fact]
    public void ReviewPrompt_ChecksWhatTheReportNamesAndUnavailableSources()
    {
        TriagePromptBuilder.BuildReviewPrompt(reportToTracker: false)
            .Should().Contain("What the report names").And.Contain("Unavailable sources");
    }

    [Fact]
    public void ReviewPrompt_ChecksEvidenceCausationAndSensitiveData_AndUsesSeverityMarkers()
    {
        var prompt = TriagePromptBuilder.BuildReviewPrompt(reportToTracker: true);

        prompt.Should().Contain(AgentWorkspacePaths.TriageReviewFilePath)
            .And.Contain("[CRITICAL]").And.Contain("[WARNING]")
            .And.Contain("coincidence in time")
            .And.Contain("Sensitive data")
            .And.Contain("Public tracker");
        TriagePromptBuilder.BuildReviewPrompt(reportToTracker: false).Should().NotContain("Public tracker");
    }

    [Fact]
    public void RefinementPrompt_RewritesTheResultFile()
    {
        TriagePromptBuilder.BuildRefinementPrompt()
            .Should().Contain(AgentWorkspacePaths.TriageReviewFilePath).And.Contain(AgentWorkspacePaths.TriageResultFilePath);
    }

    // ── Parser ───────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_FullResult_MapsEveryPart()
    {
        const string json = """
            {
              "verdict": "cause_found", "confidence": "high", "summary": "Acked before update.",
              "impact": "37 orders", "reproduced": true, "reproduction": "PaymentConsumerTests",
              "causalChain": [ { "text": "Pending", "kind": "symptom", "evidenceIds": ["E1"] } ],
              "hypotheses": [ { "id": "H1", "text": "Ack order", "state": "confirmed" } ],
              "evidence": [ { "id": "E1", "claim": "37 orders", "source": "grafana", "query": "{app=\"w\"}", "link": "https://g/x" } ],
              "investigated": [ { "check": "Logs", "where": "grafana · Loki", "for": "H1", "result": "37", "evidenceIds": ["E1"] } ],
              "notChecked": [ { "what": "Traces", "why": "no source" } ],
              "questions": [],
              "drafts": [ { "id": "d1", "kind": "root_fix", "targetRepository": "api", "title": "Fix", "body": "Body", "size": "S" } ]
            }
            """;

        var outcome = TriageResultParser.Parse(json);

        outcome.Error.Should().BeNull();
        outcome.Warnings.Should().BeEmpty();
        var r = outcome.Result!;
        r.Verdict.Should().Be(TriageVerdict.CauseFound);
        r.Confidence.Should().Be(TriageConfidence.High);
        r.Reproduced.Should().BeTrue();
        r.CausalChain.Single().Kind.Should().Be(TriageChainKind.Symptom);
        r.Hypotheses.Single().State.Should().Be(TriageHypothesisState.Confirmed);
        r.Evidence.Single().Query.Should().Be("{app=\"w\"}");
        r.Investigated.Single().For.Should().Be("H1");
        r.NotChecked.Single().Why.Should().Be("no source");
        r.Drafts.Single().Kind.Should().Be(TriageDraftKind.RootFix);
    }

    [Theory]
    [InlineData("cause_found", TriageVerdict.CauseFound)]
    [InlineData("Cause Found", TriageVerdict.CauseFound)]
    [InlineData("cause-found", TriageVerdict.CauseFound)]
    [InlineData("INCONCLUSIVE", TriageVerdict.Inconclusive)]
    [InlineData("not a bug", TriageVerdict.NotABug)]
    [InlineData("duplicate", TriageVerdict.Duplicate)]
    public void Parse_AcceptsVerdictVariants(string verdict, TriageVerdict expected)
    {
        TriageResultParser.Parse($$"""{ "verdict": "{{verdict}}", "summary": "s" }""").Result!.Verdict.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{ "summary": "s" }""")]
    [InlineData("""{ "verdict": "maybe", "summary": "s" }""")]
    public void Parse_MissingOrUnknownVerdict_Fails(string json)
    {
        var outcome = TriageResultParser.Parse(json);

        outcome.Result.Should().BeNull();
        outcome.Error.Should().Contain("verdict");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    public void Parse_NotAJsonObject_Fails(string json)
    {
        TriageResultParser.Parse(json).Result.Should().BeNull();
    }

    [Fact]
    public void Parse_UnknownValues_DefaultWithWarnings_InsteadOfFailing()
    {
        const string json = """
            {
              "verdict": "cause_found", "summary": "s", "confidence": "very",
              "hypotheses": [ { "text": "x", "state": "maybe" } ],
              "drafts": [ { "kind": "rewrite", "title": "t", "body": "b" } ]
            }
            """;

        var outcome = TriageResultParser.Parse(json);

        outcome.Result!.Confidence.Should().BeNull();
        outcome.Result.Hypotheses.Single().State.Should().Be(TriageHypothesisState.Open);
        outcome.Result.Hypotheses.Single().Id.Should().Be("H1");
        outcome.Result.Drafts.Single().Kind.Should().Be(TriageDraftKind.RootFix);
        outcome.Result.Drafts.Single().Id.Should().Be("d1");
        outcome.Warnings.Should().HaveCount(3);
    }

    [Fact]
    public void Parse_ToleratesCodeFencesCommentsTrailingCommasAndStringBooleans()
    {
        const string json = """
            ```json
            {
              // the agent's note
              "verdict": "inconclusive",
              "summary": "s",
              "reproduced": "yes",
              "questions": [ { "question": "When?" }, ],
            }
            ```
            """;

        var outcome = TriageResultParser.Parse(json);

        outcome.Result!.Reproduced.Should().BeTrue();
        outcome.Result.Questions.Single().Question.Should().Be("When?");
    }

    [Fact]
    public void Parse_SkipsEntriesWithoutTheirMainText()
    {
        const string json = """
            {
              "verdict": "inconclusive", "summary": "s",
              "investigated": [ { "where": "grafana" }, { "check": "c", "where": "w", "result": "r" } ],
              "evidence": [ { "source": "s" } ]
            }
            """;

        var r = TriageResultParser.Parse(json).Result!;

        r.Investigated.Should().ContainSingle();
        r.Evidence.Should().BeEmpty();
    }

    // ── Parser: epic check ───────────────────────────────────────────────────

    [Fact]
    public void Parse_EpicCheckResult_ReadsGoalsAndVerdict()
    {
        const string json = """
            {
              "verdict": "gaps_found", "summary": "s",
              "goals": [
                { "text": "Export works", "state": "met", "explanation": "ExportService.cs", "evidenceIds": ["E1", "E2"] },
                { "text": "Import works", "state": "partly", "explanation": "only CSV" },
                { "text": "Audit log", "state": "missing" }
              ]
            }
            """;

        var outcome = TriageResultParser.Parse(json);

        outcome.Warnings.Should().BeEmpty();
        outcome.Result!.Verdict.Should().Be(TriageVerdict.GapsFound);
        outcome.Result.Goals.Select(g => (g.Text, g.State, g.Explanation)).Should().Equal(
            ("Export works", EpicGoalState.Met, "ExportService.cs"),
            ("Import works", EpicGoalState.Partly, "only CSV"),
            ("Audit log", EpicGoalState.Missing, null));
        outcome.Result.Goals[0].EvidenceIds.Should().Equal("E1", "E2");
    }

    [Theory]
    [InlineData("gaps_found", TriageVerdict.GapsFound)]
    [InlineData("GapsFound", TriageVerdict.GapsFound)]
    [InlineData("gaps", TriageVerdict.GapsFound)]
    [InlineData("Goals Met", TriageVerdict.GoalsMet)]
    [InlineData("goalsmet", TriageVerdict.GoalsMet)]
    [InlineData("complete", TriageVerdict.GoalsMet)]
    public void Parse_AcceptsEpicVerdictVariants(string verdict, TriageVerdict expected)
    {
        TriageResultParser.Parse($$"""{ "verdict": "{{verdict}}", "summary": "s" }""").Result!.Verdict.Should().Be(expected);
    }

    [Fact]
    public void Parse_UnknownGoalState_CountsAsMissing()
    {
        const string json = """
            { "verdict": "goals_met", "summary": "s", "goals": [ { "text": "A", "state": "done" }, { "text": "B" } ] }
            """;

        var outcome = TriageResultParser.Parse(json);

        outcome.Result!.Goals.Select(g => g.State).Should().Equal(EpicGoalState.Missing, EpicGoalState.Missing);
        outcome.Warnings.Should().Equal("Unknown goal state 'done'; using Missing.");
    }

    [Theory]
    [InlineData("""{ "goal": "B", "state": "missing" }""", "(goal without a text)")]
    [InlineData("""{ "goal": "B", "state": "met" }""", "(goal without a text)")]
    [InlineData("\"B: missing\"", "B: missing")]
    [InlineData("\"  B  \"", "B")]
    [InlineData("\"  \"", "(goal without a text)")]
    [InlineData("null", "(goal without a text)")]
    public void Parse_GoalWithoutText_CountsAsMissing(string entry, string expectedText)
    {
        var json = $$"""{ "verdict": "goals_met", "summary": "s", "goals": [ { "text": "A", "state": "met" }, {{entry}} ] }""";

        var outcome = TriageResultParser.Parse(json);

        outcome.Result!.Goals.Select(g => (g.Text, g.State)).Should().Equal(
            ("A", EpicGoalState.Met),
            (expectedText, EpicGoalState.Missing));
        outcome.Warnings.Should().Equal("A goal without a text counts as missing.");
    }

    [Theory]
    [InlineData("\"all met\"")]
    [InlineData("""{ "text": "A", "state": "met" }""")]
    [InlineData("null")]
    public void Parse_GoalsThatAreNotAList_AreEmpty(string goals)
    {
        var json = $$"""{ "verdict": "goals_met", "summary": "s", "goals": {{goals}} }""";

        TriageResultParser.Parse(json).Result!.Goals.Should().BeEmpty();
    }

    [Fact]
    public void Parse_AResultThePipelineWrote_KeepsTheGoals()
    {
        // The pod writes the validated result; the report step and the hub parse it again
        var written = new TriageResult
        {
            Verdict = TriageVerdict.GapsFound,
            Summary = "s",
            Goals =
            [
                new EpicGoal { Text = "A", State = EpicGoalState.Met, Explanation = "in code", EvidenceIds = ["E1"] },
                new EpicGoal { Text = "B", State = EpicGoalState.Partly },
            ],
        };

        var outcome = TriageResultParser.Parse(System.Text.Json.JsonSerializer.Serialize(written, TriageResultParser.WriteOptions));

        outcome.Warnings.Should().BeEmpty();
        outcome.Result!.Verdict.Should().Be(TriageVerdict.GapsFound);
        outcome.Result.Goals.Should().BeEquivalentTo(written.Goals, o => o.WithStrictOrdering());
    }

    [Fact]
    public void CheckPrompt_ExampleJson_IsReadByTheParser()
    {
        var prompt = EpicCheckPromptBuilder.BuildCheckPrompt(Project);
        var start = prompt.IndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        var json = prompt[start..prompt.IndexOf("```", start, StringComparison.Ordinal)]
            .Replace("gaps_found | goals_met | inconclusive", "gaps_found", StringComparison.Ordinal);

        var outcome = TriageResultParser.Parse(json);

        outcome.Error.Should().BeNull();
        var result = outcome.Result!;
        result.Verdict.Should().Be(TriageVerdict.GapsFound);
        result.Goals.Should().ContainSingle().Which.EvidenceIds.Should().Equal("E1");
        result.Evidence.Should().ContainSingle().Which.Id.Should().Be("E1");
        result.Investigated.Should().ContainSingle().Which.Where.Should().Be("code · repository name");
        result.NotChecked.Should().ContainSingle();
        result.Questions.Should().ContainSingle();
        result.Drafts.Should().ContainSingle().Which.TargetRepository.Should().Be("repository name");
    }
}
