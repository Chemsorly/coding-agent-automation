namespace CodingAgent.Pipeline.UnitTests.Brain;

using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Models;
using AwesomeAssertions;

public class BrainReviewValidatorTests
{
    private static readonly string _validSummaryJson = """
        {
            "promoted": [],
            "appended": [],
            "retired": [],
            "missedAgain": [],
            "checks": [],
            "flakyTests": [],
            "infrastructureFailures": 0,
            "ciStatusErrors": 0,
            "timeouts": 0
        }
        """;

    private static BrainReviewValidationInput MakeInput(
        IReadOnlyList<BrainPathChange>? changes = null,
        IReadOnlyDictionary<string, string?>? head = null,
        IReadOnlyDictionary<string, string?>? newContents = null,
        IReadOnlyCollection<string>? repos = null,
        string? summary = null) =>
        new BrainReviewValidationInput(
            changes ?? [new BrainPathChange("review/pending.md", BrainPathChangeKind.Modified)],
            head ?? new Dictionary<string, string?>(),
            newContents ?? new Dictionary<string, string?> { ["review/pending.md"] = $"{BrainLayout.PendingMarker}\n" },
            repos ?? [],
            summary ?? _validSummaryJson);

    [Fact]
    public void Validate_ValidChanges_ReturnsIsValid()
    {
        var input = MakeInput();
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_DisallowedPath_ReturnsFalse()
    {
        // Req 13.2: a path outside the allowed set is refused
        var input = MakeInput(
            changes: [new BrainPathChange("sessions/data.md", BrainPathChangeKind.Added)],
            newContents: new Dictionary<string, string?> { ["sessions/data.md"] = "data" },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.DisallowedPath);
    }

    [Theory]
    [InlineData(".kiro/steering/pipeline-project.md")]
    [InlineData(".kiro/steering/pipeline-repo.md")]
    [InlineData(".kiro/steering/pipeline-brain.md")]
    public void Validate_PipelineSteeringFile_IsAccepted(string path)
    {
        // The pipeline writes these into the clone for Kiro; they are never committed
        var input = MakeInput(
            changes: [new BrainPathChange(path, BrainPathChangeKind.Added)],
            newContents: new Dictionary<string, string?> { [path] = "steering" });

        var result = BrainReviewValidator.Validate(input);

        result.IsValid.Should().BeTrue(result.Detail);
    }

    [Theory]
    [InlineData(".kiro/steering/other.md")]
    [InlineData(".kiro/settings/mcp.json")]
    [InlineData(".kiro/steering/pipeline-project.md.bak")]
    [InlineData("projects/x/.kiro/steering/pipeline-project.md")]
    public void Validate_AnyOtherKiroFile_IsRefused(string path)
    {
        var input = MakeInput(
            changes: [new BrainPathChange(path, BrainPathChangeKind.Added)],
            newContents: new Dictionary<string, string?> { [path] = "data" });

        var result = BrainReviewValidator.Validate(input);

        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.DisallowedPath);
    }

    [Fact]
    public void Validate_PipelineSteeringFileBesideADisallowedFile_RefusesTheDisallowedOne()
    {
        var input = MakeInput(
            changes:
            [
                new BrainPathChange(".kiro/steering/pipeline-project.md", BrainPathChangeKind.Added),
                new BrainPathChange(".kiro/steering/other.md", BrainPathChangeKind.Added)
            ]);

        var result = BrainReviewValidator.Validate(input);

        result.Reason.Should().Be(BrainReviewRefusalReasons.DisallowedPath);
        result.Detail.Should().Be(".kiro/steering/other.md");
    }

    [Fact]
    public void Validate_SkillFileMissingMarker_ReturnsMissingMarker()
    {
        var changes = new[] { new BrainPathChange("general/SKILL.md", BrainPathChangeKind.Modified) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["general/SKILL.md"] = "# Skill\n- [2+] For a, b (#1)." },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.MissingMarker);
    }

    [Fact]
    public void Validate_SkillFileInvalidLine_ReturnsInvalidLine()
    {
        var badContent = "<!-- brain:v2 skill -->\n# Skill\n## Section\nsome random text";
        var changes = new[] { new BrainPathChange("general/SKILL.md", BrainPathChangeKind.Modified) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["general/SKILL.md"] = badContent },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.InvalidLine);
    }

    [Fact]
    public void Validate_TechSkillWithUrl_ReturnsSharedLineContent()
    {
        var urlContent = """
            <!-- brain:v2 skill -->
            # Tech

            ## Section
            - [2+] For a, see https://example.com for info (#1).
            """;
        var changes = new[] { new BrainPathChange("technology/dotnet/SKILL.md", BrainPathChangeKind.Added) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["technology/dotnet/SKILL.md"] = urlContent },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.SharedLineContent);
    }

    [Fact]
    public void Validate_SkillFileInvalidLine_DetailNamesFileAndLine()
    {
        var badContent = "<!-- brain:v2 skill -->\n# Skill\n## Section\nsome random text";
        var changes = new[] { new BrainPathChange("general/SKILL.md", BrainPathChangeKind.Modified) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["general/SKILL.md"] = badContent },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Detail.Should().Be("general/SKILL.md line 4: some random text");
    }

    [Fact]
    public void Validate_SkillFileInvalidLine_LongLineIsShortened()
    {
        var badContent = "<!-- brain:v2 skill -->\n# Skill\n## Section\n" + new string('x', 250);
        var changes = new[] { new BrainPathChange("general/SKILL.md", BrainPathChangeKind.Modified) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["general/SKILL.md"] = badContent },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Detail.Should().Be("general/SKILL.md line 4: " + new string('x', 200) + "…");
    }

    [Fact]
    public void Validate_TechSkillWithUrl_DetailNamesTheLine()
    {
        var urlContent = """
            <!-- brain:v2 skill -->
            # Tech

            ## Section
            - [2+] For a, see https://example.com for info (#1).
            """;
        var changes = new[] { new BrainPathChange("technology/dotnet/SKILL.md", BrainPathChangeKind.Added) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["technology/dotnet/SKILL.md"] = urlContent },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Detail.Should().Be("technology/dotnet/SKILL.md: For a, see https://example.com for info");
    }

    [Fact]
    public void Validate_SkillFileShrankTooMuch_ReturnsShrank()
    {
        // Req D8: file with ≥4 lines before, more than half removed = refused
        var headContent = """
            <!-- brain:v2 skill -->
            # Skill

            ## Section
            - [2+] For a, b (#1).
            - [2+] For c, d (#2).
            - [2+] For e, f (#3).
            - [2+] For g, h (#4).
            """;
        var newContent = """
            <!-- brain:v2 skill -->
            # Skill

            ## Section
            - [2+] For a, b (#1).
            """;
        var changes = new[] { new BrainPathChange("general/SKILL.md", BrainPathChangeKind.Modified) };
        var input = MakeInput(
            changes: changes,
            head: new Dictionary<string, string?> { ["general/SKILL.md"] = headContent },
            newContents: new Dictionary<string, string?> { ["general/SKILL.md"] = newContent },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.Shrank);
    }

    [Fact]
    public void Validate_SmallSkillFile3Lines_ShrinkAllowed()
    {
        // Req D24: shrink rule only for files with >= ShrinkRuleMinLines (4) lines before
        var headContent = """
            <!-- brain:v2 skill -->
            # Skill

            ## Section
            - [2+] For a, b (#1).
            - [2+] For c, d (#2).
            - [2+] For e, f (#3).
            """;
        var changes = new[] { new BrainPathChange("general/SKILL.md", BrainPathChangeKind.Deleted) };
        var input = MakeInput(
            changes: changes,
            head: new Dictionary<string, string?> { ["general/SKILL.md"] = headContent },
            newContents: new Dictionary<string, string?>(),
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeTrue();
    }

    private const string LineAb = "- [2+] For a, b (#1).";
    private const string LineCd = "- [2+] For c, d (#2).";
    private const string LineEf = "- [2+] For e, f (#3).";
    private const string LineGh = "- [2+] For g, h (#4).";

    private static string SkillFile(params string[] lines) =>
        $"{BrainLayout.SkillMarker}\n# Skill\n\n## Section\n{string.Join('\n', lines)}";

    private static BrainReviewValidationResult ValidateModifiedSkillFiles(params (string Path, string Head, string New)[] files) =>
        BrainReviewValidator.Validate(MakeInput(
            changes: [.. files.Select(f => new BrainPathChange(f.Path, BrainPathChangeKind.Modified))],
            head: files.ToDictionary(f => f.Path, f => (string?)f.Head),
            newContents: files.ToDictionary(f => f.Path, f => (string?)f.New)));

    [Fact]
    public void Validate_Shrank_DetailNamesFileAndCounts()
    {
        var result = ValidateModifiedSkillFiles(
            ("general/SKILL.md", SkillFile(LineAb, LineCd, LineEf, LineGh), SkillFile(LineAb)));

        result.Detail.Should().Be("general/SKILL.md: 3 of 4 lines removed or reworded, at most 2 allowed");
    }

    [Fact]
    public void Validate_TwoFilesShrank_DetailNamesBoth()
    {
        var head = SkillFile(LineAb, LineCd, LineEf, LineGh);

        var result = ValidateModifiedSkillFiles(
            ("general/SKILL.md", head, SkillFile(LineAb)),
            ("projects/repo-a/SKILL.md", head, SkillFile(LineAb)));

        result.Reason.Should().Be(BrainReviewRefusalReasons.Shrank);
        result.Detail.Should().Be(
            "general/SKILL.md: 3 of 4 lines removed or reworded, at most 2 allowed; "
            + "projects/repo-a/SKILL.md: 3 of 4 lines removed or reworded, at most 2 allowed");
    }

    [Fact]
    public void Validate_OneFileOverAndOneAtTheLimit_DetailNamesOnlyTheFileOver()
    {
        // 3 of 5 is over the limit and 2 of 4 is exactly at it
        var result = ValidateModifiedSkillFiles(
            ("projects/repo-a/SKILL.md", SkillFile(LineAb, LineCd, LineEf, LineGh), SkillFile(LineAb, LineCd)),
            ("general/SKILL.md", SkillFile(LineAb, LineCd, LineEf, LineGh, "- [2+] For i, j (#5)."), SkillFile(LineAb, LineCd)));

        result.Detail.Should().Be("general/SKILL.md: 3 of 5 lines removed or reworded, at most 2 allowed");
    }

    [Fact]
    public void Validate_RewordedLines_CountAsRemoved()
    {
        var result = ValidateModifiedSkillFiles(
            ("general/SKILL.md",
                SkillFile(LineAb, LineCd, LineEf, LineGh),
                SkillFile(LineAb, "- [2+] For c, do d (#2).", "- [2+] For e, do f (#3).", "- [2+] For g, do h (#4).")));

        result.Reason.Should().Be(BrainReviewRefusalReasons.Shrank);
    }

    [Fact]
    public void Validate_AddedReferences_AreNotRemovals()
    {
        var result = ValidateModifiedSkillFiles(
            ("general/SKILL.md",
                SkillFile(LineAb, LineCd, LineEf, LineGh),
                SkillFile(
                    "- [2+] For a, b (#1, #9).",
                    "- [2+] For c, d (#2, #9).",
                    "- [2+] For e, f (#3, #9).",
                    "- [2+] For g, h (#4, #9).")));

        result.IsValid.Should().BeTrue(result.Detail);
    }

    [Fact]
    public void Validate_PendingInvalid_ReturnsReason()
    {
        var badPending = "wrong first line\nsome content";
        var changes = new[] { new BrainPathChange("review/pending.md", BrainPathChangeKind.Modified) };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["review/pending.md"] = badPending },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.PendingInvalid);
    }

    [Fact]
    public void Validate_SummaryNull_ReturnsSummaryMissing()
    {
        // Directly create input with null SummaryJson
        var input = new BrainReviewValidationInput(
            [new BrainPathChange("review/pending.md", BrainPathChangeKind.Modified)],
            new Dictionary<string, string?>(),
            new Dictionary<string, string?> { ["review/pending.md"] = $"{BrainLayout.PendingMarker}\n" },
            [],
            null);  // SummaryJson = null
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.SummaryMissing);
    }

    [Fact]
    public void Validate_SummaryInvalidJson_ReturnsSummaryInvalid()
    {
        var input = MakeInput(summary: "not json");
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(BrainReviewRefusalReasons.SummaryInvalid);
    }

    [Fact]
    public void Validate_InboxDeletion_Allowed()
    {
        var changes = new[] { new BrainPathChange("inbox/2026-10-26_run1.md", BrainPathChangeKind.Deleted) };
        var input = MakeInput(changes: changes, newContents: new Dictionary<string, string?>(),
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_ArchiveMoveAllowed()
    {
        // A non-v2 path deleted + corresponding add under archive/v1/ is allowed
        var changes = new[]
        {
            new BrainPathChange("AGENTS.md", BrainPathChangeKind.Deleted),
            new BrainPathChange("archive/v1/AGENTS.md", BrainPathChangeKind.Added)
        };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["archive/v1/AGENTS.md"] = "old content" },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_AgentDirectoryIgnored()
    {
        // .agent/ paths are always ignored in validation
        var changes = new[]
        {
            new BrainPathChange(".agent/brain-review-summary.json", BrainPathChangeKind.Added),
            new BrainPathChange("review/pending.md", BrainPathChangeKind.Modified)
        };
        var input = MakeInput(
            changes: changes,
            newContents: new Dictionary<string, string?> { ["review/pending.md"] = $"{BrainLayout.PendingMarker}\n" },
            summary: _validSummaryJson);
        var result = BrainReviewValidator.Validate(input);
        result.IsValid.Should().BeTrue();
    }
}
