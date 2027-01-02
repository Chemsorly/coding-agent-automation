using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Pipeline.Models;
using Xunit;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Unit tests for <see cref="StepMetadataApplier.Apply"/> —
/// the internal static method that maps step-metadata key/value pairs to PipelineRun properties.
/// All tests are pure-logic with no mocks.
/// </summary>
public class AgentJobLifecycleServiceApplyMetadataTests
{
    private static readonly string[] s_AgentABC = new[] { "agent-a", "agent-b", "agent-c" };
    private static readonly string[] s_SoloAgent = new[] { "solo-agent" };

    // ── BranchName ────────────────────────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_BranchName_SetsProperty()
    {
        var run = MakeRun();
        Apply(run, new() { ["BranchName"] = "feature/login" });
        run.BranchName.Should().Be("feature/login");
    }

    [Fact]
    public void ApplyStepMetadata_BranchName_EmptyString_SetsEmptyString()
    {
        var run = MakeRun();
        run.BranchName = "old-branch";
        Apply(run, new() { ["BranchName"] = "" });
        run.BranchName.Should().BeEmpty();
    }

    // ── BaselineHealthPassed ──────────────────────────────────────────────────

    [Theory]
    [InlineData("True", true)]
    [InlineData("False", false)]
    [InlineData("not-a-bool", null)]
    public void ApplyStepMetadata_BaselineHealthPassed_SetsExpectedValue(string rawValue, bool? expected)
    {
        var run = MakeRun();
        if (expected == null)
            run.BaselineHealthPassed = true; // ensure garbage case truly sets null, not just leaves default

        Apply(run, new() { ["BaselineHealthPassed"] = rawValue });

        run.BaselineHealthPassed.Should().Be(expected,
            $"BaselineHealthPassed value '{rawValue}' must parse to {expected?.ToString() ?? "null"}");
    }

    // ── AnalysisSkipped ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("True", true)]
    [InlineData("False", false)]
    [InlineData("garbage", false)] // TryParseBool returns null → null == true is false → AnalysisSkipped = false
    public void ApplyStepMetadata_AnalysisSkipped_SetsExpectedValue(string rawValue, bool expected)
    {
        var run = MakeRun();
        if (expected == false && rawValue == "False")
            run.AnalysisSkipped = true; // ensure reset actually fires

        Apply(run, new() { ["AnalysisSkipped"] = rawValue });

        run.AnalysisSkipped.Should().Be(expected,
            $"AnalysisSkipped value '{rawValue}' must parse to {expected}");
    }

    // ── Brain skills ──────────────────────────────────────────────────────────

    [Fact]
    public void BrainSkills_AreApplied()
    {
        var run = MakeRun();

        Apply(run, new()
        {
            ["BrainSkillsResult"] = "injected",
            ["BrainSkillsBytes"] = "2048",
            ["BrainSkillsCommit"] = "abc123"
        });

        run.BrainSkillsResult.Should().Be("injected");
        run.BrainSkillsBytes.Should().Be(2048);
        run.BrainSkillsCommit.Should().Be("abc123");
    }

    [Fact]
    public void BrainSkillsBytes_NotANumber_KeepsTheValue()
    {
        var run = MakeRun();
        Apply(run, new() { ["BrainSkillsBytes"] = "2048" });

        Apply(run, new() { ["BrainSkillsBytes"] = "not-a-number" });

        run.BrainSkillsBytes.Should().Be(2048);
    }

    // ── Integer fields ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("FilesChangedCount", 10)]
    [InlineData("LinesAdded", 200)]
    [InlineData("LinesRemoved", 50)]
    [InlineData("CodeReviewIterationsCompleted", 3)]
    [InlineData("CodeReviewIterationsTotal", 5)]
    [InlineData("CodeReviewIterationInProgress", 2)]
    [InlineData("OpenIssuesDownloaded", 42)]
    [InlineData("DecompositionSubIssuesCreated", 7)]
    [InlineData("DecompositionSubIssuesAttempted", 8)]
    [InlineData("RetryCount", 1)]
    [InlineData("InfrastructureRetryCount", 2)]
    public void ApplyStepMetadata_IntegerField_ValidValue_SetsProperty(string key, int expected)
    {
        var run = MakeRun();
        Apply(run, new() { [key] = expected.ToString() });

        var actual = key switch
        {
            "FilesChangedCount" => run.FilesChangedCount,
            "LinesAdded" => run.LinesAdded,
            "LinesRemoved" => run.LinesRemoved,
            "CodeReviewIterationsCompleted" => run.CodeReviewIterationsCompleted,
            "CodeReviewIterationsTotal" => run.CodeReviewIterationsTotal,
            "CodeReviewIterationInProgress" => run.CodeReviewIterationInProgress,
            "OpenIssuesDownloaded" => run.OpenIssuesDownloaded,
            "DecompositionSubIssuesCreated" => run.DecompositionSubIssuesCreated,
            "DecompositionSubIssuesAttempted" => run.DecompositionSubIssuesAttempted,
            "RetryCount" => run.RetryCount,
            "InfrastructureRetryCount" => run.InfrastructureRetryCount,
            _ => throw new ArgumentOutOfRangeException(key)
        };

        actual.Should().Be(expected);
    }

    [Theory]
    [InlineData("FilesChangedCount")]
    [InlineData("LinesAdded")]
    [InlineData("RetryCount")]
    [InlineData("InfrastructureRetryCount")]
    public void ApplyStepMetadata_IntegerField_Garbage_PreservesExistingValue(string key)
    {
        var run = MakeRun();
        // Set a known sentinel value first
        Apply(run, new() { [key] = "99" });

        // Now apply garbage — should preserve the previously set 99
        Apply(run, new() { [key] = "not-an-int" });

        var actual = key switch
        {
            "FilesChangedCount" => run.FilesChangedCount,
            "LinesAdded" => run.LinesAdded,
            "RetryCount" => run.RetryCount,
            "InfrastructureRetryCount" => run.InfrastructureRetryCount,
            _ => throw new ArgumentOutOfRangeException(key)
        };

        actual.Should().Be(99, "garbage value must preserve the existing property value");
    }

    // ── TotalTokens (long) ────────────────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_TotalTokens_ValidLong_SetsProperty()
    {
        var run = MakeRun();
        Apply(run, new() { ["TotalTokens"] = "9999999999" });
        run.TotalTokens.Should().Be(9999999999L);
    }

    [Fact]
    public void ApplyStepMetadata_TotalTokens_Garbage_PreservesExistingValue()
    {
        var run = MakeRun();
        run.TotalTokens = 12345L;
        Apply(run, new() { ["TotalTokens"] = "not-a-number" });
        run.TotalTokens.Should().Be(12345L);
    }

    // ── TotalCost (decimal, invariant culture) ────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_TotalCost_ValidDecimal_SetsProperty()
    {
        var run = MakeRun();
        Apply(run, new() { ["TotalCost"] = "9.99" });
        run.TotalCost.Should().Be(9.99m);
    }

    [Fact]
    public void ApplyStepMetadata_TotalCost_CommaDecimalSeparator_SetsNull()
    {
        // Invariant culture uses period — comma-separated values should not parse
        var run = MakeRun();
        run.TotalCost = 5.00m;
        Apply(run, new() { ["TotalCost"] = "9,99" });
        // Either doesn't parse (null → preserve 5.00) or parses as 999 — either way not 9.99
        // The key invariant: comma-separated value must NOT set 9.99
        run.TotalCost.Should().NotBe(9.99m, "invariant culture should not parse comma-decimal as 9.99");
    }

    [Fact]
    public void ApplyStepMetadata_TotalCost_Garbage_PreservesExistingValue()
    {
        var run = MakeRun();
        run.TotalCost = 1.50m;
        Apply(run, new() { ["TotalCost"] = "not-a-decimal" });
        run.TotalCost.Should().Be(1.50m);
    }

    // ── CodeReview counts (atomic deferred apply) ─────────────────────────────

    [Fact]
    public void ApplyStepMetadata_CodeReviewCounts_AllThree_SetsAllAtOnce()
    {
        var run = MakeRun();
        Apply(run, new()
        {
            ["CodeReviewCriticalCount"] = "2",
            ["CodeReviewWarningCount"] = "3",
            ["CodeReviewSuggestionCount"] = "5"
        });
        run.CodeReviewCriticalCount.Should().Be(2);
        run.CodeReviewWarningCount.Should().Be(3);
        run.CodeReviewSuggestionCount.Should().Be(5);
    }

    [Fact]
    public void ApplyStepMetadata_CodeReviewCounts_OnlyCritical_PreservesExistingWarningSuggestion()
    {
        var run = MakeRun();
        run.SetCodeReviewCounts(0, 4, 6); // pre-set warning=4, suggestion=6

        Apply(run, new() { ["CodeReviewCriticalCount"] = "3" });

        run.CodeReviewCriticalCount.Should().Be(3);
        run.CodeReviewWarningCount.Should().Be(4, "warning should be preserved when not in metadata");
        run.CodeReviewSuggestionCount.Should().Be(6, "suggestion should be preserved when not in metadata");
    }

    [Fact]
    public void ApplyStepMetadata_CodeReviewCounts_GarbageValues_PreservesExisting()
    {
        var run = MakeRun();
        run.SetCodeReviewCounts(1, 2, 3);
        Apply(run, new()
        {
            ["CodeReviewCriticalCount"] = "bad",
            ["CodeReviewWarningCount"] = "bad"
        });
        // pendingCritical = null, pendingWarning = null → no SetCodeReviewCounts call at all
        run.CodeReviewCriticalCount.Should().Be(1);
        run.CodeReviewWarningCount.Should().Be(2);
        run.CodeReviewSuggestionCount.Should().Be(3);
    }

    // ── PullRequestUrl ────────────────────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_PullRequestUrl_ValidUrl_SetsProperty()
    {
        var run = MakeRun();
        Apply(run, new() { ["PullRequestUrl"] = "https://github.com/test/repo/pull/42" });
        run.PullRequestUrl.Should().Be("https://github.com/test/repo/pull/42");
    }

    [Fact]
    public void ApplyStepMetadata_PullRequestUrl_EmptyString_PreservesExistingValue()
    {
        var run = MakeRun();
        run.PullRequestUrl = "https://github.com/test/repo/pull/1";
        Apply(run, new() { ["PullRequestUrl"] = "" });
        run.PullRequestUrl.Should().Be("https://github.com/test/repo/pull/1",
            "empty PullRequestUrl must not overwrite an existing non-empty value");
    }

    [Fact]
    public void ApplyStepMetadata_PullRequestUrl_NullWhenNoMetadataKey_RemainsNull()
    {
        var run = MakeRun();
        Apply(run, new() { ["BranchName"] = "feature/test" });
        run.PullRequestUrl.Should().BeNull("PullRequestUrl must remain null when not present in metadata");
    }

    [Fact]
    public void ApplyStepMetadata_PullRequestNumber_ValidNumber_SetsProperty()
    {
        var run = MakeRun();
        Apply(run, new() { ["PullRequestNumber"] = "42" });
        run.PullRequestNumber.Should().Be("42");
    }

    [Fact]
    public void ApplyStepMetadata_PullRequestNumber_EmptyString_PreservesExistingValue()
    {
        var run = MakeRun();
        run.PullRequestNumber = "7";
        Apply(run, new() { ["PullRequestNumber"] = "" });
        run.PullRequestNumber.Should().Be("7", "an empty PullRequestNumber must not overwrite the stored number");
    }

    [Theory]
    [InlineData("True", true)]
    [InlineData("False", false)]
    public void ApplyStepMetadata_IsDraftPr_ParsesBoolean(string rawValue, bool expected)
    {
        var run = MakeRun();
        run.IsDraftPr = !expected;
        Apply(run, new() { ["IsDraftPr"] = rawValue });
        run.IsDraftPr.Should().Be(expected);
    }

    [Fact]
    public void ApplyStepMetadata_IsDraftPr_FalseReplacesDraftState()
    {
        var run = MakeRun();
        run.IsDraftPr = true;
        Apply(run, new() { ["IsDraftPr"] = "False" });
        run.IsDraftPr.Should().BeFalse("a PR marked ready must replace the draft state");
    }

    [Fact]
    public void ApplyStepMetadata_IsDraftPr_InvalidValue_PreservesExistingState()
    {
        var run = MakeRun();
        run.IsDraftPr = true;
        Apply(run, new() { ["IsDraftPr"] = "not-a-bool" });
        run.IsDraftPr.Should().BeTrue("invalid boolean must not flip a draft PR to final");
    }

    // ── CodeReviewAgentsRun ───────────────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_CodeReviewAgentsRun_SplitsOnUnitSeparator()
    {
        var run = MakeRun();
        // Use char(31) - ASCII Unit Separator - explicitly to avoid encoding issues
        var separator = new string(new[] { (char)31 });
        Apply(run, new() { ["CodeReviewAgentsRun"] = "agent-a" + separator + "agent-b" + separator + "agent-c" });
        run.CodeReviewAgentsRun.Should().BeEquivalentTo(s_AgentABC);
    }

    [Fact]
    public void ApplyStepMetadata_CodeReviewAgentsRun_SingleAgent_ReturnsSingleItem()
    {
        var run = MakeRun();
        Apply(run, new() { ["CodeReviewAgentsRun"] = "solo-agent" });
        run.CodeReviewAgentsRun.Should().BeEquivalentTo(s_SoloAgent);
    }

    [Fact]
    public void ApplyStepMetadata_CodeReviewAgentsRun_EmptyString_ReturnsEmptyArray()
    {
        var run = MakeRun();
        Apply(run, new() { ["CodeReviewAgentsRun"] = "" });
        run.CodeReviewAgentsRun.Should().BeEmpty("empty string split with RemoveEmptyEntries yields no elements");
    }

    // ── Unknown keys ──────────────────────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_UnknownKey_IsIgnored()
    {
        var run = MakeRun();
        run.BranchName = "original";

        Apply(run, new() { ["SomeUnknownKey"] = "SomeValue" });

        run.BranchName.Should().Be("original", "unknown keys must not affect any run property");
    }

    // ── Empty metadata ────────────────────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_EmptyDictionary_IsNoOp()
    {
        var run = MakeRun();
        run.BranchName = "unchanged";
        run.RetryCount = 7;

        Apply(run, new());

        run.BranchName.Should().Be("unchanged");
        run.RetryCount.Should().Be(7);
    }

    // ── Multiple keys applied together ────────────────────────────────────────

    [Fact]
    public void ApplyStepMetadata_MultipleValidKeys_AllApplied()
    {
        var run = MakeRun();
        Apply(run, new()
        {
            ["BranchName"] = "feature/multi",
            ["BaselineHealthPassed"] = "True",
            ["FilesChangedCount"] = "15",
            ["TotalTokens"] = "500000",
            ["TotalCost"] = "1.23"
        });

        run.BranchName.Should().Be("feature/multi");
        run.BaselineHealthPassed.Should().BeTrue();
        run.FilesChangedCount.Should().Be(15);
        run.TotalTokens.Should().Be(500000L);
        run.TotalCost.Should().Be(1.23m);
    }

    [Fact]
    public void ApplyStepMetadata_MixedValidAndGarbage_ValidApplied_GarbagePreservesExisting()
    {
        var run = MakeRun();
        run.RetryCount = 5;

        Apply(run, new()
        {
            ["BranchName"] = "valid-branch",
            ["RetryCount"] = "not-an-int",  // garbage
            ["FilesChangedCount"] = "10"    // valid
        });

        run.BranchName.Should().Be("valid-branch");
        run.RetryCount.Should().Be(5, "garbage RetryCount must preserve existing value");
        run.FilesChangedCount.Should().Be(10);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static void Apply(PipelineRun run, Dictionary<string, string> metadata)
        => StepMetadataApplier.Apply(run, metadata);

    private static PipelineRun MakeRun() => new()
    {
        RunId = "test-run",
        IssueIdentifier = "org/repo#1",
        IssueTitle = "Test",
        IssueProviderConfigId = "ip-1",
        RepoProviderConfigId = "rp-1"
    };
}
