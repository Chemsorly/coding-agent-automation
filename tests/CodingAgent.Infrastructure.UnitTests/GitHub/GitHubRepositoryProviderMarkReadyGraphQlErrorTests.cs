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
/// Tests for mark-ready GraphQL error handling in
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

    private void StubDraftPr(int prNumber)
    {
        var pr = $$"""
            {
              "number": {{prNumber}},
              "title": "Draft PR",
              "body": "body",
              "draft": true,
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
        StubDraftPr(42);
        StubPost("/graphql", new { errors = new[] { new { message = "Something went wrong" } } });

        await using var provider = CreateProvider();

        var act = () => provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);
        await act.Should().NotThrowAsync();

        _sink.Events.Should().Contain(e =>
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL markPullRequestReadyForReview returned errors: Something went wrong");
        _sink.Events.Should().NotContain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
    }

    [Fact]
    public async Task MarkReady_GraphQlSuccess_LogsSuccess()
    {
        StubDraftPr(42);
        StubPost("/graphql",
            new { data = new { markPullRequestReadyForReview = new { pullRequest = new { isDraft = false } } } });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsMixedEntries_JoinsOnlyStringMessages()
    {
        StubDraftPr(42);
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

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL markPullRequestReadyForReview returned errors: First failure; Second failure");
        _sink.Events.Should().NotContain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsWithoutMessages_UsesNoMessageFallback()
    {
        StubDraftPr(42);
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

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.Level == LogEventLevel.Warning
            && e.Exception != null
            && e.Exception.Message == "GitHub GraphQL markPullRequestReadyForReview returned errors: (no message)");
        _sink.Events.Should().NotContain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsEmptyArray_TreatedAsSuccess()
    {
        StubDraftPr(42);
        StubPost("/graphql", new { errors = Array.Empty<object>() });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    [Fact]
    public async Task MarkReady_GraphQlErrorsNotArray_TreatedAsSuccess()
    {
        StubDraftPr(42);
        StubPost("/graphql", new { errors = "not an array" });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    [Fact]
    public async Task MarkReady_GraphQlRootNotObject_TreatedAsSuccess()
    {
        StubDraftPr(42);
        StubPost("/graphql", new[] { 1, 2 });

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    [Fact]
    public async Task MarkReady_GraphQlNonJsonBody_TreatedAsSuccess()
    {
        StubDraftPr(42);
        Server.Given(Request.Create().WithPath("/graphql").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "text/plain")
                .WithBody("not json"));

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    [Fact]
    public async Task MarkReady_GraphQlEmptyBody_TreatedAsSuccess()
    {
        StubDraftPr(42);
        Server.Given(Request.Create().WithPath("/graphql").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(string.Empty));

        await using var provider = CreateProvider();

        await provider.UpdatePullRequestAsync(42, null, true, CancellationToken.None);

        _sink.Events.Should().Contain(e =>
            e.MessageTemplate.Text == "Marked PR #{PrNumber} as ready for review");
        _sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    private sealed class CollectingSink : ILogEventSink
    {
        private readonly object _lock = new();
        private readonly List<LogEvent> _events = new();

        public IReadOnlyList<LogEvent> Events { get { lock (_lock) { return _events.ToList(); } } }

        public void Emit(LogEvent logEvent) { lock (_lock) { _events.Add(logEvent); } }
    }
}
