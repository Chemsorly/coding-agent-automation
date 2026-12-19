using AwesomeAssertions;
using FsCheck;
using FsCheck.Xunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Property-based tests for prompt construction.
/// </summary>
public class PromptConstructionPropertyTests
{
    private static readonly string DefaultImpl = PipelineConfigurationDefaults.DefaultImplementationPrompt;
    private static readonly string DefaultAnalysis = PipelineConfigurationDefaults.DefaultAnalysisPrompt;

    /// <summary>
    /// Prompt contains the issue title and acceptance criteria inline,
    /// but references the issue context file instead of inlining description.
    /// </summary>
    [Property(MaxTest = 20)]
    public void Prompt_ContainsTitleAndCriteriaButReferencesFile(NonEmptyString title, NonEmptyString description, byte criteriaCount)
    {
        var count = criteriaCount % 6;
        var criteriaOptions = new[] { "Must compile", "Tests pass", "Coverage above 80%", "No security issues", "Handles edge cases" };
        var criteria = criteriaOptions.Take(count).ToList();

        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = title.Get,
            Description = description.Get,
            Labels = Array.Empty<string>()
        };

        var parsed = new ParsedIssue
        {
            RequirementsSection = issue.Description,
            AcceptanceCriteria = criteria.AsReadOnly()
        };

        var prompt = PromptBuilder.BuildPrompt(DefaultImpl, issue, parsed);

        prompt.Should().Contain(issue.Title);
        prompt.Should().Contain(issue.Identifier);
        prompt.Should().Contain(AgentWorkspacePaths.IssueContextFilePath);

        foreach (var criterion in parsed.AcceptanceCriteria)
        {
            prompt.Should().Contain(criterion);
        }
    }

    /// <summary>
    /// Prompt does not contain the issue description or comments inline — they are in the file.
    /// </summary>
    [Fact]
    public void Prompt_DoesNotContainDescriptionOrComments()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Unique-description-content-xyz",
            Labels = Array.Empty<string>()
        };

        var parsed = new ParsedIssue
        {
            RequirementsSection = "Unique-description-content-xyz",
            AcceptanceCriteria = Array.Empty<string>()
        };

        var prompt = PromptBuilder.BuildPrompt(DefaultImpl, issue, parsed);

        prompt.Should().NotContain("Unique-description-content-xyz");
        prompt.Should().NotContain("## Comments");
        prompt.Should().NotContain("## Description");
        prompt.Should().NotContain("## Requirements");
    }

    /// <summary>
    /// Issue context file content includes all comment bodies and author attributions.
    /// </summary>
    [Property(MaxTest = 20)]
    public void IssueContextFile_ContainsAllCommentBodiesAndAuthors(NonEmptyString title, NonEmptyString description, byte commentCount)
    {
        var count = (commentCount % 4) + 1; // 1-4 comments
        var comments = Enumerable.Range(0, count).Select(i => new IssueComment
        {
            Id = i.ToString(),
            Body = $"Comment body {i}",
            Author = $"user{i}",
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i)
        }).ToList().AsReadOnly();

        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = title.Get,
            Description = description.Get,
            Labels = Array.Empty<string>()
        };

        var parsed = new ParsedIssue
        {
            RequirementsSection = issue.Description,
            AcceptanceCriteria = Array.Empty<string>()
        };

        var content = PromptBuilder.BuildIssueContextFileContent(issue, parsed, comments);

        content.Should().Contain("## Comments");
        foreach (var comment in comments)
        {
            content.Should().Contain(comment.Body);
            content.Should().Contain($"@{comment.Author}");
        }
    }

    /// <summary>
    /// Issue context file omits the Comments section when no comments are provided.
    /// </summary>
    [Fact]
    public void IssueContextFile_OmitsCommentsSection_WhenNoComments()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };

        var parsed = new ParsedIssue
        {
            RequirementsSection = "Desc",
            AcceptanceCriteria = Array.Empty<string>()
        };

        var content = PromptBuilder.BuildIssueContextFileContent(issue, parsed);

        content.Should().NotContain("## Comments");
    }

    /// <summary>
    /// Agent analysis comments are excluded from the issue context file.
    /// </summary>
    [Fact]
    public void IssueContextFile_ExcludesAgentAnalysisComments()
    {
        var comments = new List<IssueComment>
        {
            new() { Id = "1", Body = "Please also handle edge cases", Author = "alice", CreatedAt = DateTime.UtcNow },
            new() { Id = "2", Body = "## 🤖 Agent Analysis\n\nPlanned approach...", Author = "bot", CreatedAt = DateTime.UtcNow },
            new() { Id = "3", Body = "Looks good, one more thing", Author = "bob", CreatedAt = DateTime.UtcNow },
        }.AsReadOnly();

        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var content = PromptBuilder.BuildIssueContextFileContent(issue, parsed, comments);

        content.Should().Contain("@alice");
        content.Should().Contain("@bob");
        content.Should().NotContain("@bot");
        content.Should().NotContain("Agent Analysis");
    }

    /// <summary>
    /// Only the last 10 comments are included in the issue context file.
    /// </summary>
    [Fact]
    public void IssueContextFile_LimitsToLast10Comments()
    {
        var comments = Enumerable.Range(0, 15).Select(i => new IssueComment
        {
            Id = i.ToString(),
            Body = $"Unique-comment-body-{i:D3}",
            Author = $"author-{i:D3}",
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i)
        }).ToList().AsReadOnly();

        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var content = PromptBuilder.BuildIssueContextFileContent(issue, parsed, comments);

        // First 5 should be excluded, last 10 included
        for (var i = 0; i < 5; i++)
            content.Should().NotContain($"Unique-comment-body-{i:D3}");
        for (var i = 5; i < 15; i++)
            content.Should().Contain($"Unique-comment-body-{i:D3}");
    }

    /// <summary>
    /// Issue context file contains all issue fields (title, description, requirements, criteria).
    /// </summary>
    [Fact]
    public void IssueContextFile_ContainsAllIssueFields()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "42",
            Title = "Add caching layer",
            Description = "We need Redis caching",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue
        {
            RequirementsSection = "We need Redis caching",
            AcceptanceCriteria = new[] { "Cache hit rate > 90%" }.ToList().AsReadOnly()
        };

        var content = PromptBuilder.BuildIssueContextFileContent(issue, parsed);

        content.Should().Contain("Add caching layer");
        content.Should().Contain("We need Redis caching");
        content.Should().Contain("Cache hit rate > 90%");
        content.Should().Contain("## Description");
    }

    // --- BuildAnalysisPrompt tests ---

    /// <summary>
    /// Analysis prompt contains the configurable instructions, issue title, acceptance criteria,
    /// and references the issue context file.
    /// </summary>
    [Fact]
    public void AnalysisPrompt_ContainsConfigurableInstructionsAndIssueFields()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "42",
            Title = "Add caching layer",
            Description = "We need Redis caching",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue
        {
            RequirementsSection = "We need Redis caching",
            AcceptanceCriteria = new[] { "Cache hit rate > 90%" }.ToList().AsReadOnly()
        };

        var prompt = PromptBuilder.BuildAnalysisPrompt(DefaultAnalysis, issue, parsed);

        prompt.Should().Contain("Planned Approach");
        prompt.Should().Contain("Test Coverage");
        prompt.Should().Contain("Add caching layer");
        prompt.Should().Contain("Cache hit rate > 90%");
        prompt.Should().Contain(AgentWorkspacePaths.IssueContextFilePath);
    }

    /// <summary>
    /// Analysis prompt always includes pipeline mechanics regardless of configurable text.
    /// </summary>
    [Fact]
    public void AnalysisPrompt_IncludesPipelineMechanics()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var prompt = PromptBuilder.BuildAnalysisPrompt("Custom analysis instructions", issue, parsed);

        prompt.Should().Contain("Custom analysis instructions");
        prompt.Should().Contain("Do NOT implement any changes");
        prompt.Should().Contain(AgentWorkspacePaths.AnalysisFilePath);
        prompt.Should().Contain("sub-agents");
    }

    /// <summary>
    /// Backward compat AC: BuildAnalysisPrompt with explicit reworkContext: null produces
    /// byte-for-byte identical output to a call with no reworkContext parameter, across
    /// randomly-generated issue titles and descriptions.
    /// </summary>
    [Property(MaxTest = 20)]
    public void BuildAnalysisPrompt_NullReworkContext_ProducesIdenticalOutputToDefault(
        NonEmptyString title, NonEmptyString description)
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = title.Get,
            Description = description.Get,
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue
        {
            RequirementsSection = description.Get,
            AcceptanceCriteria = new[] { "AC1" }.ToList().AsReadOnly()
        };

        var withoutParam = PromptBuilder.BuildAnalysisPrompt(DefaultAnalysis, issue, parsed);
        var withNullParam = PromptBuilder.BuildAnalysisPrompt(DefaultAnalysis, issue, parsed, reworkContext: null);

        withNullParam.Should().Be(withoutParam);
    }

    /// <summary>
    /// Implementation prompt includes pipeline mechanics (git prohibition, analysis reference).
    /// </summary>
    [Fact]
    public void ImplementationPrompt_IncludesPipelineMechanics()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var prompt = PromptBuilder.BuildPrompt("Custom impl instructions", issue, parsed);

        prompt.Should().Contain("Custom impl instructions");
        prompt.Should().Contain("Do NOT run git write commands");
        prompt.Should().Contain(AgentWorkspacePaths.AnalysisFilePath);
        prompt.Should().Contain("Implement these changes now.");
    }

    /// <summary>
    /// Implementation prompt no longer contains the file-write-retry workaround.
    /// </summary>
    [Fact]
    public void ImplementationPrompt_DoesNotContainFileWriteRetryWorkaround()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var prompt = PromptBuilder.BuildPrompt(DefaultImpl, issue, parsed);

        prompt.Should().NotContain("file write is rejected");
    }

    /// <summary>
    /// Default implementation prompt includes the bug-fix test-first instruction
    /// scoped to bug fixes only, with imperative language.
    /// </summary>
    [Fact]
    public void ImplementationPrompt_ContainsBugFixTestFirstInstruction()
    {
        DefaultImpl.Should().Contain("If the issue is a bug fix, write a failing test that reproduces the bug before implementing the fix.");
        DefaultImpl.Should().Contain("2. **Test first (bug fixes)**");
    }

    /// <summary>
    /// Default implementation prompt has consistent 4-step numbering after test-first addition.
    /// </summary>
    [Fact]
    public void ImplementationPrompt_HasConsistentFourStepNumbering()
    {
        DefaultImpl.Should().Contain("1. **Understand**");
        DefaultImpl.Should().Contain("2. **Test first (bug fixes)**");
        DefaultImpl.Should().Contain("3. **Implement**");
        DefaultImpl.Should().Contain("4. **Verify**");
    }

    // --- BuildFixPrompt tests ---

    /// <summary>
    /// BuildFixPrompt references the review findings file instead of inlining content.
    /// </summary>
    [Fact]
    public void BuildFixPrompt_ReferencesReviewFindingsFile()
    {
        var prompt = PromptBuilder.BuildFixPrompt("Fix the issues.");

        prompt.Should().Contain(AgentWorkspacePaths.ReviewFindingsFilePath);
        prompt.Should().Contain("Read the file");
        prompt.Should().Contain("[CRITICAL]");
    }

    /// <summary>
    /// BuildFixPrompt includes the configurable fix instructions.
    /// </summary>
    [Fact]
    public void BuildFixPrompt_IncludesFixInstructions()
    {
        var prompt = PromptBuilder.BuildFixPrompt("Custom fix instructions here.");

        prompt.Should().Contain("Custom fix instructions here.");
        prompt.Should().Contain("Do NOT run git write commands");
    }

    /// <summary>
    /// BuildFixPrompt does not inline any raw findings content.
    /// </summary>
    [Fact]
    public void BuildFixPrompt_DoesNotContainReviewFindingsHeader()
    {
        var prompt = PromptBuilder.BuildFixPrompt("Fix the issues.");

        prompt.Should().NotContain("## Review Findings");
    }

    /// <summary>
    /// BuildFixPrompt includes the non-configurable gate integrity rule.
    /// </summary>
    [Fact]
    public void BuildFixPrompt_IncludesGateIntegrityRule()
    {
        var prompt = PromptBuilder.BuildFixPrompt("Fix the issues.");

        prompt.Should().Contain(PipelineConstants.GateIntegrityRule);
    }

    // --- BuildWarningsFixPrompt tests ---

    [Fact]
    public void BuildWarningsFixPrompt_IncludesConfiguredInstructions()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Custom fix instructions here.");

        prompt.Should().StartWith("Custom fix instructions here.");
    }

    [Fact]
    public void BuildWarningsFixPrompt_IncludesPrecedenceLine()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.");

        prompt.Should().Contain("This round has no [CRITICAL] findings. The rules below take precedence over the instructions above.");
    }

    [Fact]
    public void BuildWarningsFixPrompt_IncludesWorkspacePaths()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.");

        prompt.Should().Contain(AgentWorkspacePaths.ReviewFindingsFilePath);
        prompt.Should().Contain(AgentWorkspacePaths.IssueContextFilePath);
        prompt.Should().Contain(AgentWorkspacePaths.DiffStatFilePath);
        prompt.Should().Contain(AgentWorkspacePaths.FullDiffFilePath);
    }

    [Fact]
    public void BuildWarningsFixPrompt_IncludesRestrictionConstants()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.");

        prompt.Should().Contain(PipelineConstants.GitRestrictionFull);
        prompt.Should().Contain(PipelineConstants.GateIntegrityRule);
    }

    [Fact]
    public void BuildWarningsFixPrompt_DoesNotRestrictFixesToCriticalItems()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.");

        prompt.Should().NotContain("fix only items marked [CRITICAL]");
    }

    [Fact]
    public void BuildWarningsFixPrompt_RendersLinesInOrder()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.");

        var expected = string.Join(Environment.NewLine,
            "Fix the issues.",
            "This round has no [CRITICAL] findings. The rules below take precedence over the instructions above.",
            "Review findings are in .agent/review-findings.md. For context, read .agent/issue-context.md. .agent/diff-stat.txt and .agent/full-diff.txt show the branch's changes.",
            "For each [WARNING]: fix it if it is a quick win: small, in one place, no design change. Otherwise add a comment at that location starting with NOTE [WARNING] and the finding's text. Ignore [SUGGESTION] items.",
            "Run only the tests for the code you changed. The quality gates run the full build and test suite after this step.",
            PipelineConstants.GitRestrictionFull,
            PipelineConstants.GateIntegrityRule);
        prompt.Should().Be(expected);
    }

    [Fact]
    public void BuildReviewScopeSection_NamesTheDeltaAndPreviousFindings()
    {
        var section = PromptBuilder.BuildReviewScopeSection("Security Reviewer");

        var expected = string.Join("\n",
            "## Scope: changes since the earlier review",
            "",
            "You already reviewed this change. Since then, other agents changed the code to make the build, the tests or CI pass.",
            "Review ONLY those later changes: `.agent/delta-diff.txt` (file list: `.agent/delta-diff-stat.txt`). Read whole files for context, but report no finding on code these changes do not touch.",
            "Your findings on the earlier code are in `.agent/review-previous/review-findings-security-reviewer.md` if that file exists. For each of them that these changes touch, check whether it still holds, and report it again only if it does.",
            "Write your findings to the same file and in the same format as before.");
        section.Should().Be(expected);
    }

    [Fact]
    public void BuildWarningsFixPrompt_WithoutNoteComments_KeepsQuickWinsAndDropsNotes()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.", addNoteComments: false);

        var expected = string.Join(Environment.NewLine,
            "Fix the issues.",
            "This round has no [CRITICAL] findings. The rules below take precedence over the instructions above.",
            "Review findings are in .agent/review-findings.md. For context, read .agent/issue-context.md. .agent/diff-stat.txt and .agent/full-diff.txt show the branch's changes.",
            "For each [WARNING]: fix it if it is a quick win: small, in one place, no design change. Otherwise leave the code as it is and add no comment. Ignore [SUGGESTION] items.",
            "Run only the tests for the code you changed. The quality gates run the full build and test suite after this step.",
            PipelineConstants.GitRestrictionFull,
            PipelineConstants.GateIntegrityRule);
        prompt.Should().Be(expected);
        prompt.Should().NotContain("NOTE [WARNING]");
    }

    [Fact]
    public void BuildWarningsFixPrompt_Default_KeepsNoteRule()
    {
        var prompt = PromptBuilder.BuildWarningsFixPrompt("Fix the issues.");

        prompt.Should().Contain("NOTE [WARNING]");
    }

    // --- QualityGatesOutputDirectory constant tests ---

    [Fact]
    public void QualityGatesOutputDirectory_IsKiroSubdirectory()
    {
        AgentWorkspacePaths.QualityGatesOutputDirectory.Should().StartWith(".agent/");
    }

    // --- BuildQualityGateRetryPrompt tests ---

    // TODO [WARNING]: The two tests below (BuildQualityGateRetryPrompt_IncludesAllGatesWithStatus and
    // BuildQualityGateRetryPrompt_OmitsNullOptionalGates) hardcode hasQualityGateOutput: true. Neither
    // test exercises the hasQualityGateOutput=false branch. If the false branch introduces a regression
    // (e.g. truncates "Before fixing, reflect:" or omits gate status lines), these property-style tests
    // will not catch it. At least one of the two tests should drive both branches, or a separate property
    // test for the false branch (asserting the "terminated abnormally" sentence and full-diff reference)
    // should be added.
    // See review finding: TestQualityReviewer WARNING — PromptConstructionPropertyTests.cs
    [Fact]
    public void BuildQualityGateRetryPrompt_IncludesAllGatesWithStatus()
    {
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build failed with exit code 1. 3 error(s), 2 warning(s)." },
            Tests = new GateResult { GateName = "Tests", Passed = true, Details = "Tests passed: 42 passed, 0 failed, 0 skipped" }
        };

        var prompt = QualityGateExecutor.BuildQualityGateRetryPrompt(report, 1, 3, hasQualityGateOutput: true);

        prompt.Should().Contain("Quality gates failed (attempt 1/3):");
        prompt.Should().Contain("- Compilation: FAILED");
        prompt.Should().Contain("- Tests: PASSED");
        prompt.Should().Contain(AgentWorkspacePaths.QualityGatesOutputDirectory);
        prompt.Should().Contain("List the files there and read the relevant ones");
    }

    [Fact]
    public void BuildQualityGateRetryPrompt_OmitsNullOptionalGates()
    {
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests failed: 10 passed, 2 failed, 0 skipped." }
        };

        var prompt = QualityGateExecutor.BuildQualityGateRetryPrompt(report, 2, 3, hasQualityGateOutput: true);

        prompt.Should().Contain("- Compilation: PASSED");
        prompt.Should().Contain("- Tests: FAILED");
        prompt.Should().NotContain("Coverage");
        prompt.Should().NotContain("Security");
        prompt.Should().NotContain("External CI");
    }

    [Fact]
    public void BuildQualityGateRetryPrompt_Attempt1_NoPriorErrors_NoPriorAttemptsSection()
    {
        // AC1: attempt=1, priorRetryErrors=[] → no "Prior attempt failures" section
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests failed: 0 passed, 1 failed, 0 skipped." }
        };

        var prompt = QualityGateExecutor.BuildQualityGateRetryPrompt(report, 1, 3, []);

        prompt.Should().NotContain("Prior attempt failures");
    }

    [Fact]
    public void BuildQualityGateRetryPrompt_Attempt1_SingleEntrySnapshot_NoPriorAttemptsSection()
    {
        // Realistic boundary: at the production call site, on attempt 1 the Enqueue has already
        // run once before the snapshot, so Count is always 1. Verifies Count > 1 guard.
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests failed: 0 passed, 1 failed, 0 skipped." }
        };

        var prompt = QualityGateExecutor.BuildQualityGateRetryPrompt(report, 1, 3, ["Tests: Tests failed: 0 passed, 1 failed, 0 skipped."]);

        prompt.Should().NotContain("Prior attempt failures");
    }

    [Fact]
    public void BuildQualityGateRetryPrompt_Attempt3_AllIdenticalErrors_ContainsHistoryAndInfraWarning()
    {
        // AC2+AC3: all entries identical → history section AND "likely transient infrastructure failure" warning
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests: X" }
        };

        var prompt = QualityGateExecutor.BuildQualityGateRetryPrompt(
            report, 3, 10, ["Tests: X", "Tests: X", "Tests: X"]);

        prompt.Should().Contain("Prior attempt failures");
        prompt.Should().Contain("transient infrastructure failure");
        // TODO: Add assertions on the actual history line content, e.g. "Attempt 1: Tests: X",
        // to pin down the attempt-label arithmetic and catch off-by-one bugs.
        // The formula is exercised by this test but its output is not verified.
        // See review finding: TestQualityReviewer WARNING — PromptConstructionPropertyTests.cs:537
    }

    [Fact]
    public void BuildQualityGateRetryPrompt_Attempt3_DifferingErrors_ContainsHistoryNoInfraWarning()
    {
        // AC4: entries differ → history section appears, but "likely transient" warning does NOT appear
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests: Z" }
        };

        var prompt = QualityGateExecutor.BuildQualityGateRetryPrompt(
            report, 3, 10, ["Tests: X", "Tests: Y", "Tests: Z"]);

        prompt.Should().Contain("Prior attempt failures");
        prompt.Should().NotContain("transient infrastructure failure");
    }

    // TODO: Add test for Count=2 boundary (smallest value satisfying Count > 1 guard) to verify
    // the history section appears on the very first retry where prior history is available.
    // A regression changing the guard to `Count > 2` would go undetected without this.
    // Example: attempt=2, priorRetryErrors=["Tests: X", "Tests: X"] → section present.
    // See review finding: TestQualityReviewer WARNING — PromptConstructionPropertyTests.cs:494

    // TODO: Add test for case where prior errors are all identical but current attempt differs,
    // e.g. priorRetryErrors=["Tests: X","Tests: X","Tests: Y"] with attempt=3.
    // allIdentical runs DistinctBy over all entries including the last (current), so warning is
    // suppressed despite identical prior history — this edge is currently untested.
    // See review finding: TestQualityReviewer WARNING — PromptConstructionPropertyTests.cs:494

    // TODO: Add test for case where priorRetryErrors.Count > attempt (transient 429/503 scenario).
    // Example: attempt=2, priorRetryErrors=["e1","e2","e3"] — should produce no non-positive
    // attempt labels. This exercises the label arithmetic defect described in the Correctness review.
    // See review finding: Correctness WARNING — QualityGateExecutor.cs:118

    // TODO: Add test for the priorRetryErrors=null (default) path to verify the guard
    // `priorRetryErrors is { Count: > 1 }` correctly short-circuits on null and no history section
    // is emitted. Ensures a future refactor of the null guard (e.g. to != null && Count > 1) is
    // covered. Example: BuildQualityGateRetryPrompt(report, 1, 3, null) → NotContain("Prior attempt").
    // See review finding: TestQualityReviewer WARNING — PromptConstructionPropertyTests.cs:494

    // TODO: Add test for TakeLast(5) bounding to verify that when priorRetryErrors contains more
    // than 5 entries, only the 5 most recent appear in the output and older entries are excluded.
    // A regression removing TakeLast or changing its argument would otherwise go undetected.
    // Example: attempt=7, priorRetryErrors=["e1","e2","e3","e4","e5","e6","e7"] →
    //   prompt should contain "e3" (or later) but NOT "e1" or "e2".
    // See review finding: TestQualityReviewer WARNING — PromptConstructionPropertyTests.cs:494

    [Fact]
    public void BuildCleanupPrompt_ContainsCleanupInstructions()
    {
        var prompt = PromptBuilder.BuildCleanupPrompt();

        prompt.Should().Contain("Pre-Pull Request Cleanup");
        prompt.Should().Contain("Do NOT make functional changes");
        prompt.Should().Contain("unused imports");
        prompt.Should().Contain("sensitive data");
    }

    [Fact]
    public void BuildCleanupPrompt_ContainsGitProhibition()
    {
        var prompt = PromptBuilder.BuildCleanupPrompt();

        prompt.Should().Contain("Do NOT run git write commands");
    }

    // --- BuildAnalysisReviewPrompt tests ---

    [Fact]
    public void BuildAnalysisReviewPrompt_ContainsReviewInstructions()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "42",
            Title = "Add caching",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = new[] { "Cache hit > 90%" }.ToList().AsReadOnly() };

        var prompt = PromptBuilder.BuildAnalysisReviewPrompt("Custom review instructions", issue, parsed);

        prompt.Should().Contain("Custom review instructions");
        prompt.Should().Contain(AgentWorkspacePaths.AnalysisReviewFilePath);
        prompt.Should().Contain("Do NOT modify `.agent/analysis.md`");
        prompt.Should().Contain("Add caching");
        prompt.Should().Contain("Cache hit > 90%");
    }

    [Fact]
    public void BuildAnalysisReviewPrompt_ReferencesIssueContextFile()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var prompt = PromptBuilder.BuildAnalysisReviewPrompt(DefaultPrompts.AnalysisReview, issue, parsed);

        prompt.Should().Contain(AgentWorkspacePaths.IssueContextFilePath);
        prompt.Should().Contain("[CRITICAL]");
        prompt.Should().Contain("[WARNING]");
        prompt.Should().Contain("[SUGGESTION]");
    }

    [Fact]
    public void BuildAnalysisReviewPrompt_DoesNotContainGitProhibition()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };

        var prompt = PromptBuilder.BuildAnalysisReviewPrompt(DefaultPrompts.AnalysisReview, issue, parsed);

        // Review agent only reads — no git restriction needed
        prompt.Should().NotContain("Do NOT run git write commands");
    }

    // --- BuildAnalysisRefinementPrompt tests ---

    [Fact]
    public void BuildAnalysisRefinementPrompt_ContainsRefinementInstructions()
    {
        var prompt = PromptBuilder.BuildAnalysisRefinementPrompt("Custom refinement instructions");

        prompt.Should().Contain("Custom refinement instructions");
        prompt.Should().Contain(AgentWorkspacePaths.AnalysisReviewFilePath);
        prompt.Should().Contain(AgentWorkspacePaths.AnalysisFilePath);
        prompt.Should().Contain(AgentWorkspacePaths.AnalysisAssessmentFilePath);
    }

    [Fact]
    public void BuildAnalysisRefinementPrompt_WithDefaultInstructions_ContainsSeverityGuidance()
    {
        var prompt = PromptBuilder.BuildAnalysisRefinementPrompt(DefaultPrompts.AnalysisRefinement);

        prompt.Should().Contain("[CRITICAL]");
        prompt.Should().Contain("[WARNING]");
        prompt.Should().Contain("[SUGGESTION]");
        prompt.Should().Contain("rewrite");
    }

    // --- BuildReviewPrompt tests ---

    /// <summary>
    /// BuildReviewPrompt always injects ReviewEarlyStopRule, regardless of the configurable
    /// review instructions. This ensures every reviewer — default or custom — receives the
    /// early-stop guidance that prevents wasted turns on out-of-scope diffs.
    /// </summary>
    [Fact]
    public void BuildReviewPrompt_ContainsEarlyStopRule()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "1",
            Title = "Test",
            Description = "Desc",
            Labels = Array.Empty<string>()
        };
        var parsed = new ParsedIssue { RequirementsSection = "Desc", AcceptanceCriteria = Array.Empty<string>() };
        var findingsPath = AgentWorkspacePaths.GetReviewFindingsFilePath("TestAgent");

        var prompt = PromptBuilder.BuildReviewPrompt("Review this code.", issue, parsed, findingsPath);

        prompt.Should().Contain(PromptBuilder.ReviewEarlyStopRule);
    }

    // --- BuildBaselineFailureSection tests ---

    [Fact]
    public void BuildBaselineFailureSection_MatchesExpectedText()
    {
        var details = new[]
        {
            "  ▸ QGC 'Test QGC':",
            "    ❌ Tests: Tests failed: 1 failed"
        };

        var section = PromptBuilder.BuildBaselineFailureSection(details);

        var expected =
            """
            ## Checks that fail before your change

            The workspace was built and tested before you changed anything, and these checks already failed:
              ▸ QGC 'Test QGC':
                ❌ Tests: Tests failed: 1 failed

            Their full output is in `.agent/quality-gates/`.

            - Fix these failures as part of this change, with the smallest change that fixes them.
            - Never delete, skip, disable or weaken a test or a check to make it pass.
            - Say in the PR description what you fixed and why it failed.
            - If a failure is clearly caused by the environment (a timeout, out of memory, an infrastructure or network error)
              and not by the code, do not change code for it; say so in the PR description instead.
            """;

        section.Should().Be(expected);
    }
}
