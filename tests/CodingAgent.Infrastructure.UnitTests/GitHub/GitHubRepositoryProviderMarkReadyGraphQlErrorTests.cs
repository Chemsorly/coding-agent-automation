using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace CodingAgent.Infrastructure.UnitTests.GitHub;

/// <summary>
/// Tests for the failure handling of the draft state changes (GraphQL errors, retries, logs) in
/// <see cref="GitHubRepositoryProvider.UpdatePullRequestAsync"/>.
/// Placed in the <c>StaticLogger</c> xUnit collection because the warning-log tests temporarily
/// replace the global <see cref="Log.Logger"/> — serialisation prevents races with other
/// classes that also mutate the static logger.
/// </summary>
[Collection("StaticLogger")]
public class GitHubRepositoryProviderMarkReadyGraphQlErrorTests
    : WireMockTestBase, IDisposable
{
    private const string Owner = "test-owner";
    private const string Repo = "test-repo";
    private const string Token = "fake-token-99";
    private const string BaseBranch = "main";
    private const int PrNumber = 46850;

    private readonly CollectingSink _sink;
    private readonly ILogger _previousLogger;

    public GitHubRepositoryProviderMarkReadyGraphQlErrorTests()
    {
        _previousLogger = Log.Logger;
        _sink = new CollectingSink();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(_sink)
            .CreateLogger();
    }

    void IDisposable.Dispose()
    {
        Log.Logger = _previousLogger;
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private GitHubRepositoryProvider CreateProvider() =>
        new(new GitHubConnectionInfo(Server.Url!, Owner, Repo), Token, BaseBranch);

    private static bool IsForThisPr(LogEvent e) =>
        e.Properties.TryGetValue("PrNumber", out var value)
        && value is ScalarValue { Value: int number }
        && number == PrNumber;

    private void StubDraftPr(int prNumber, bool draft = true)
    {
        var pr = $$"""
            {
              "number": {{prNumber}},
              "title": "Draft PR",
              "body": "body",
              "draft": {{(draft ? "true" : "false")}},
              "mergeable": true,
              "state": "open",
              "head": { "ref": "feature/branch", "sha": "abc123" },
              "base": { "ref": "main", "sha": "def456" },
              "html_url": "https://github.com/{{Owner}}/{{Repo}}/pull/{{prNumber}}",
              "user": { "login": "author" },
              "created_at": "2026-01-01T00:00:00Z",
              "labels": []
            }
            """;
        Server.Given(Request.Create().WithPath(ApiPath($"/repos/{Owner}/{Repo}/pulls/{prNumber}")).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(pr));
        Server.Given(Request.Create().WithPath(ApiPath($"/repos/{Owner}/{Repo}/pulls/{prNumber}")).UsingPatch())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(pr));
    }

    [Fact]
    public async Task MarkReady_GraphQlErrors_LogsWarningWithMessageAndNoSuccess()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql", new { errors = new[] { new { message = "Something went wrong" } } });

        await using var provider = CreateProvider();

        // Foreign events from parallel test classes land in the shared sink; the PR filter must ignore them.
        Log.Information("Marked PR #{PrNumber} as ready for review", PrNumber + 1);
        Log.Warning("Unrelated warning without a PR number");

        var act = () => provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);
        await act.Should().NotThrowAsync();

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL markPullRequestReadyForReview returned errors: Something went wrong");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
    }

    [Fact]
    public async Task ConvertToDraft_GraphQlErrors_LogsWarningWithMessageAndNoSuccess()
    {
        StubDraftPr(PrNumber, draft: false);
        StubPost("/graphql", new { errors = new[] { new { message = "Something went wrong" } } });

        await using var provider = CreateProvider();

        // Foreign events from parallel test classes land in the shared sink; the PR filter must ignore them.
        Log.Information("Converted PR #{PrNumber} to draft", PrNumber + 1);
        Log.Warning("Unrelated warning without a PR number");

        var act = () => provider.UpdatePullRequestAsync(PrNumber, null, false, CancellationToken.None);
        await act.Should().NotThrowAsync();

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL convertPullRequestToDraft returned errors: Something went wrong");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Converted PR #{PrNumber} to draft");
    }

    [Fact]
    public async Task MarkReady_GraphQlSuccess_LogsSuccess()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql",
            new { data = new { markPullRequestReadyForReview = new { pullRequest = new { isDraft = false } } } });

        await using var provider = CreateProvider();

        // Foreign warning with the same template but another PR number must not trip the PR-scoped assertion.
        Log.Warning("Failed to mark PR #{PrNumber} as ready for review (non-fatal)", PrNumber + 1);

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e)
            && e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text == "Failed to mark PR #{PrNumber} as ready for review (non-fatal)");
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsMixedEntries_JoinsOnlyStringMessages()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql", new
        {
            errors = new object[]
            {
                new { message = "First failure" },
                "not an object",
                new { code = "NO_MESSAGE" },
                new { message = 42 },
                new { message = "Second failure" }
            }
        });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL markPullRequestReadyForReview returned errors: First failure; Second failure");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsWithoutMessages_UsesNoMessageFallback()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql", new
        {
            errors = new object[]
            {
                "not an object",
                null!,
                new { code = "NO_MESSAGE" },
                new { message = 7 }
            }
        });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL markPullRequestReadyForReview returned errors: (no message)");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsEmptyArray_TreatedAsSuccess()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql", new { errors = Array.Empty<object>() });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e)
            && e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text == "Failed to mark PR #{PrNumber} as ready for review (non-fatal)");
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsNotArray_TreatedAsSuccess()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql", new { errors = "not an array" });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e)
            && e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text == "Failed to mark PR #{PrNumber} as ready for review (non-fatal)");
    }

    [Fact]
    public async Task MarkReady_GraphQlRootNotObject_TreatedAsSuccess()
    {
        StubDraftPr(PrNumber);
        StubPost("/graphql", new[] { 1, 2 });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e)
            && e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text == "Failed to mark PR #{PrNumber} as ready for review (non-fatal)");
    }

    [Fact]
    public async Task MarkReady_GraphQlNonJsonBody_TreatedAsSuccess()
    {
        StubDraftPr(PrNumber);
        Server.Given(Request.Create().WithPath("/graphql").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "text/plain")
                .WithBody("not json"));

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e)
            && e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text == "Failed to mark PR #{PrNumber} as ready for review (non-fatal)");
    }

    [Fact]
    public async Task MarkReady_GraphQlEmptyBody_TreatedAsSuccess()
    {
        StubDraftPr(PrNumber);
        Server.Given(Request.Create().WithPath("/graphql").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(string.Empty));

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(PrNumber, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            IsForThisPr(e) &&
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e =>
            IsForThisPr(e)
            && e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text == "Failed to mark PR #{PrNumber} as ready for review (non-fatal)");
    }

    // ── Retries of the draft state change (issue #5192) ──────────────────────
    // A PR needs the change when it is in the opposite state: a draft to mark ready, a ready one to convert.

    private const string MarkReadyFailedTemplate = "Failed to mark PR #{PrNumber} as ready for review (non-fatal)";
    private const string ConvertFailedTemplate = "Failed to convert PR #{PrNumber} to draft (non-fatal)";

    private IReadOnlyList<string> GraphQlBodies() =>
        Server.FindLogEntries(Request.Create().WithPath("/graphql").UsingPost())
            .Select(entry => entry.RequestMessage!.Body!)
            .ToList();

    /// <summary>The only event about this PR. The retry warnings of the pipeline name no PR.</summary>
    private LogEvent SingleEventForThisPr() => _sink.Events.Where(IsForThisPr).Should().ContainSingle().Which;

    private void AssertSingleWarning(string template, Type exceptionType)
    {
        var warning = SingleEventForThisPr();
        warning.Level.Should().Be(LogEventLevel.Warning);
        warning.MessageTemplate.Text.Should().Be(template);
        warning.Exception.Should().BeOfType(exceptionType);
    }

    [Theory]
    [InlineData(true, "markPullRequestReadyForReview", "Marked PR #{PrNumber} as ready for review")]
    [InlineData(false, "convertPullRequestToDraft", "Converted PR #{PrNumber} to draft")]
    public async Task DraftMutation_First502_IsRetriedAndLogsSuccess(bool markReady, string mutation, string successTemplate)
    {
        StubDraftPr(PrNumber, draft: markReady);
        StubBadGatewayOnce(Request.Create().WithPath("/graphql").UsingPost(), 200, new { data = new { } });

        await using var provider = CreateProvider();
        await provider.UpdatePullRequestAsync(PrNumber, null, markReady, CancellationToken.None);

        GraphQlBodies().Should().HaveCount(2).And.AllSatisfy(body => body.Should().Contain(mutation));
        SingleEventForThisPr().MessageTemplate.Text.Should().Be(successTemplate);
    }

    [Theory]
    [InlineData(true, MarkReadyFailedTemplate)]
    [InlineData(false, ConvertFailedTemplate)]
    public async Task DraftMutation_KeepsAnswering502_LogsWarningWithoutThrowing(bool markReady, string failureTemplate)
    {
        StubDraftPr(PrNumber, draft: markReady);
        StubPost("/graphql", new { }, statusCode: 502);

        await using var provider = CreateProvider();
        var act = () => provider.UpdatePullRequestAsync(PrNumber, null, markReady, CancellationToken.None);
        await act.Should().NotThrowAsync();

        GraphQlBodies().Should().HaveCount(4, "the first attempt and three retries");
        AssertSingleWarning(failureTemplate, typeof(Octokit.ApiException));
    }

    [Theory]
    [InlineData(true, MarkReadyFailedTemplate)]
    [InlineData(false, ConvertFailedTemplate)]
    public async Task DraftCheckGet_NotFound_LogsWarningAndSendsNoMutation(bool markReady, string failureTemplate)
    {
        // Without a body the GET is the first request. Its 404 must not reach the handler that reports a missing PR.
        StubError(ApiPath($"/repos/{Owner}/{Repo}/pulls/{PrNumber}"), 404, new { message = "Not Found" });

        await using var provider = CreateProvider();
        var act = () => provider.UpdatePullRequestAsync(PrNumber, null, markReady, CancellationToken.None);
        await act.Should().NotThrowAsync();

        GraphQlBodies().Should().BeEmpty();
        AssertSingleWarning(failureTemplate, typeof(Octokit.NotFoundException));
    }

    private sealed class CollectingSink : ILogEventSink
    {
        private readonly object _lock = new();
        private readonly List<LogEvent> _events = new();

        public IReadOnlyList<LogEvent> Events { get { lock (_lock) { return _events.ToList(); } } }

        public void Emit(LogEvent logEvent) { lock (_lock) { _events.Add(logEvent); } }
    }
}
