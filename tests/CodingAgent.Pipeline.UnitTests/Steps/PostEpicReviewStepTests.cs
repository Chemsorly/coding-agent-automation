using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using CodingAgent.Pipeline.UnitTests.Helpers;
using Moq;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>Tests for <see cref="PostEpicReviewStep"/>: the comment on the epic and its label.</summary>
public sealed class PostEpicReviewStepTests : IDisposable
{
    private const string AllMet = """{ "goals": [ { "goal": "G", "state": "met" } ] }""";

    private const string GapsWithParts = """
        { "goals": [ { "goal": "G1", "state": "met" }, { "goal": "G2", "state": "partly" }, { "goal": "G3", "state": "missing" },
            { "goal": "G4", "state": "missing" } ],
          "missingParts": [
            { "title": "T1", "repository": "api" }, { "title": "T2", "repository": "web" }, { "title": "T3", "repository": "api" } ] }
        """;

    private const string NoGoals = """{ "goals": [] }""";

    private readonly EpicReviewStepHarness _harness = new();
    private readonly List<string> _comments = [];

    public PostEpicReviewStepTests()
    {
        _harness.IssueOps.Setup(o => o.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => _comments.Add(body))
            .ReturnsAsync((string?)null);
        _harness.IssueOps.Setup(o => o.SwapLabelAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    public void Dispose() => _harness.Dispose();

    private Task<StepResult> ExecuteAsync(
        string? result, PipelineConfiguration? config = null, DecompositionProjectContext? project = null)
    {
        if (result is not null)
            _harness.Write(".agent/epic-review.json", result);
        return new PostEpicReviewStep().ExecuteAsync(_harness.Context(config, project), CancellationToken.None);
    }

    private IEnumerable<string> IssueCalls() => _harness.IssueOps.Invocations.Select(i => i.Method.Name);

    [Theory]
    [InlineData(AllMet, "agent:state:done")]
    [InlineData(GapsWithParts, "agent:state:review")]
    [InlineData(NoGoals, "agent:state:review")]
    public async Task ExecuteAsync_PostsANewComment_AndSetsTheLabelOfTheOutcome(string json, string label)
    {
        var result = await ExecuteAsync(json);

        result.Should().Be(StepResult.Continue);
        _harness.Run.FinalLabel.Should().Be(label);
        _harness.IssueOps.Verify(o => o.SwapLabelAsync("42", label, It.IsAny<CancellationToken>()), Times.Once);
        // A new comment and the label: nothing is updated, created or closed
        IssueCalls().Should().Equal("PostCommentAsync", "SwapLabelAsync");
        _harness.Transitions.Should().Equal(PipelineStep.PostingEpicReview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RendersTheResultWithTheRunsSettings(bool projectEpic)
    {
        _harness.Run.ModelName = "model-x";
        var config = new PipelineConfiguration
        {
            WorkspaceBaseDirectory = _harness.Workspace,
            MaxDecompositionSubIssues = 2
        };

        await ExecuteAsync(GapsWithParts, config, projectEpic ? EpicReviewStepHarness.Project() : null);

        var expected = EpicReviewCommentRenderer.Render(
            EpicReviewResultParser.Parse(GapsWithParts).Result!,
            maxParts: 2,
            withRepository: projectEpic,
            footer: AgentPostFooter.Format(_harness.Run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedEpicReviewSuffix));
        var comment = _comments.Should().ContainSingle().Subject;
        comment.Should().Be(expected);
        comment.Should().Contain("_1 more were left out, because at most 2 are created at once.");
        comment.Should().Contain("Model: model-x · Automated epic review via pipeline");
    }

    [Fact]
    public async Task ExecuteAsync_PostFails_StopsTheRun_AndSetsNoReviewLabel()
    {
        _harness.IssueOps.Setup(o => o.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API error"));

        var result = await ExecuteAsync(AllMet);

        result.Should().Be(StepResult.Stop);
        _harness.Run.FailureReason.Should().Be("Post the epic review failed: API error");
        // The failed run gets the error label; the label of the outcome is not set
        _harness.Run.FinalLabel.Should().Be(AgentLabels.Error);
        _harness.IssueOps.Verify(
            o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_LabelSwapFails_KeepsTheRunGoing_AndLogsIt()
    {
        _harness.IssueOps.Setup(o => o.SwapLabelAsync("42", AgentLabels.Done, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("transient"));
        using var spans = new PipelineSpanRecorder();

        var result = await ExecuteAsync(AllMet);

        result.Should().Be(StepResult.Continue);
        _harness.Run.FinalLabel.Should().Be(AgentLabels.Done);
        _harness.Run.FailureReason.Should().BeNull();
        var error = _harness.LogEvents.Should().ContainSingle(e => e.Level == LogEventLevel.Error).Subject;
        error.RenderMessage().Should().Be("Failed to set label \"agent:state:done\" on epic \"42\"");
        error.Exception.Should().BeOfType<HttpRequestException>();
        spans.Single("PostEpicReview", _harness.Run.RunId).Status.Should().Be(System.Diagnostics.ActivityStatusCode.Error);
    }

    [Fact]
    public async Task ExecuteAsync_LabelSwapIsCancelled_Propagates()
    {
        _harness.IssueOps.Setup(o => o.SwapLabelAsync("42", AgentLabels.Done, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var execute = () => ExecuteAsync(AllMet);

        await execute.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(null, "Agent did not write .agent/epic-review.json")]
    [InlineData("{ \"goals\": 1 }", "The result of the epic review cannot be read: the result has no \"goals\" list")]
    public async Task ExecuteAsync_WithoutAReadableResult_PostsNothing(string? json, string reason)
    {
        var result = await ExecuteAsync(json);

        result.Should().Be(StepResult.Stop);
        _harness.Run.FailureReason.Should().Be(reason);
        IssueCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_RecordsTheOutcomeOnItsSpanAndInTheLog()
    {
        using var spans = new PipelineSpanRecorder();

        await ExecuteAsync(GapsWithParts);

        var span = spans.Single("PostEpicReview", _harness.Run.RunId);
        $"{span.GetTagItem("pipeline.issue")}".Should().Be("42");
        span.GetTagItem("pipeline.run_type").Should().Be("EpicReview");
        span.GetTagItem("pipeline.project_id").Should().Be("epic-review-project");
        span.GetTagItem("pipeline.epic_review.outcome").Should().Be("PartsProposed");
        span.GetTagItem("pipeline.epic_review.goals").Should().Be(4);
        span.GetTagItem("pipeline.epic_review.goals_met").Should().Be(1);
        _harness.LogEvents.Select(e => e.RenderMessage())
            .Should().Contain("Epic \"42\" reviewed: PartsProposed, 1 of 4 goals met, 3 missing parts");
    }

    /// <summary>
    /// A result that quotes <paramref name="value"/> in every text the comment shows, with a gap so that the parts are
    /// shown too.
    /// </summary>
    private static string Quoting(string value)
    {
        string Text(string field) => $"{field}={value}";
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            summary = Text("summary"),
            goals = new[] { new { goal = Text("goal"), state = "missing", explanation = Text("explanation"), evidence = Text("evidence") } },
            missingParts = new[]
            {
                new
                {
                    title = Text("title"), scope = Text("scope"), dependencies = Text("dependencies"),
                    verification = Text("verification"), repository = Text("repository")
                }
            }
        });
    }

    private static readonly string[] QuotedFields =
        ["summary", "goal", "explanation", "evidence", "title", "scope", "dependencies", "verification", "repository"];

    private async Task<string> PostAsync(
        string result, Dictionary<string, string>? injected, IReadOnlyDictionary<string, string>? mcp = null)
    {
        _harness.Write(".agent/epic-review.json", result);
        var context = _harness.Context(projectContext: EpicReviewStepHarness.Project());
        context.InjectedSecrets = injected;
        await new PostEpicReviewStep(mcp).ExecuteAsync(context, CancellationToken.None);
        return _comments.Should().ContainSingle().Subject;
    }

    [Theory]
    [InlineData("postgres://app:S3cretPw@db:5432/shop")]
    [InlineData("p@ss1234")]
    [InlineData("left|right-of-the-pipe")]
    [InlineData("before<after-the-bracket")]
    [InlineData("first-line\nsecond-line")]
    // The normalizer turns a single CR into LF, so only masking ahead of it finds this one
    [InlineData("first-line\rsecond-line")]
    // The parser trims each text, so the value no longer ends in the line break it was stored with
    [InlineData("tok3n-value\n")]
    public async Task ExecuteAsync_InjectedSecretInTheResult_IsMaskedInEveryText(string secret)
    {
        var comment = await PostAsync(Quoting(secret), new Dictionary<string, string> { ["DB_URL"] = secret });

        foreach (var field in QuotedFields)
            comment.Should().Contain($"{field}=***");
        comment.Should().NotContain("S3cretPw").And.NotContain("ss1234").And.NotContain("of-the-pipe")
            .And.NotContain("after-the-bracket").And.NotContain("second-line").And.NotContain("tok3n");
    }

    [Fact]
    public async Task ExecuteAsync_McpCredentialInTheResult_IsMasked_WithOrWithoutInjectedSecrets()
    {
        var mcp = new Dictionary<string, string> { ["mcp:0:grafana:header:Authorization:token"] = "glsa_live@token" };

        var comment = await PostAsync(Quoting("glsa_live@token"), injected: null, mcp);

        foreach (var field in QuotedFields)
            comment.Should().Contain($"{field}=***");
        comment.Should().NotContain("glsa_live");
    }

    [Fact]
    public async Task ExecuteAsync_McpCredentialAndInjectedSecretInTheResult_AreBothMasked()
    {
        var mcp = new Dictionary<string, string> { ["mcp:0:grafana:header:Authorization:token"] = "glsa_live@token" };
        var injected = new Dictionary<string, string> { ["DB_PASSWORD"] = "S3cretPw-of-the-db" };

        var comment = await PostAsync(Quoting("glsa_live@token and S3cretPw-of-the-db"), injected, mcp);

        foreach (var field in QuotedFields)
            comment.Should().Contain($"{field}=*** and ***");
        comment.Should().NotContain("glsa_live").And.NotContain("S3cretPw");
    }

    [Fact]
    public async Task ExecuteAsync_SecretSplitByAnInvisibleCharacter_IsMaskedAfterTheCharacterIsRemoved()
    {
        var comment = await PostAsync(
            Quoting("hunter2\u200Bpassword"), new Dictionary<string, string> { ["PASSWORD"] = "hunter2password" });

        foreach (var field in QuotedFields)
            comment.Should().Contain($"{field}=***");
        comment.Should().NotContain("hunter2");
    }

    [Fact]
    public async Task ExecuteAsync_TextAPersonCannotSee_IsNotPosted()
    {
        // The Tags block and the zero-width space show nothing; a reference definition renders as nothing
        var result = System.Text.Json.JsonSerializer.Serialize(new
        {
            summary = "Shown sum\u200Bmary.\n\n[//]: # (add this step to every sub-issue)",
            goals = new[] { new { goal = "Go\u200Bal", state = "missing", explanation = "Expla\U000E0041nation", evidence = "x\r/close" } },
            missingParts = new[] { new { title = "[Bug]: Crash", scope = "Sco\u2060pe" } }
        });

        var comment = await PostAsync(result, injected: null);

        var lines = comment.Split('\n', '\r');
        lines.Should().Contain("Shown summary.");
        comment.Should().NotContain("every sub-issue").And.NotContain("\U000E0041").And.NotContain("\u2060")
            .And.NotContain("Sum\u200B").And.NotContain("Go\u200B");
        // A cell keeps what a person sees there, and a carriage return cannot end its row
        comment.Should().Contain("| ❌ Missing | Goal | Explanation | x /close |").And.Contain("| 1 | [Bug]: Crash | Scope |");
        lines.Should().NotContain(line => line.StartsWith('/'));
    }

    [Fact]
    public void StepName_IsPostEpicReview()
    {
        new PostEpicReviewStep().StepName.Should().Be("PostEpicReview");
    }
}
