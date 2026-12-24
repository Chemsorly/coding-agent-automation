using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Serilog.Core;

namespace CodingAgent.Orchestration.UnitTests;

public sealed class PublicIssueReaderTests
{
    private const string Issue7 = "https://github.com/acme/api/issues/7";
    private const string Issue8 = "https://github.com/acme/api/issues/8";
    private const string ClosedIssue = """{"state":"closed"}""";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-22T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly StubHandler _handler = new();

    private PublicIssueReader Reader() => new(_handler, _time, Logger.None);

    [Theory]
    [InlineData("https://github.com/acme/api/issues/7", "https://api.github.com/repos/acme/api/issues/7")]
    [InlineData("https://github.com/acme/.github/issues/7", "https://api.github.com/repos/acme/.github/issues/7")]
    [InlineData("https://gitlab.com/acme/tools/api/-/issues/7", "https://gitlab.com/api/v4/projects/acme%2Ftools%2Fapi/issues/7")]
    [InlineData("https://gitlab.com/acme/api/-/work_items/7", "https://gitlab.com/api/v4/projects/acme%2Fapi/issues/7")]
    public async Task IsClosedAsync_AsksThePublicApi_WithoutCredentials(string issueUrl, string apiUrl)
    {
        _handler.Respond("""{"state":"closed"}""");

        (await Reader().IsClosedAsync(issueUrl, CancellationToken.None)).Should().BeTrue();

        var request = _handler.Requests.Should().ContainSingle().Which;
        request.RequestUri!.AbsoluteUri.Should().Be(apiUrl);
        request.Headers.Authorization.Should().BeNull();
        request.Headers.UserAgent.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("""{"state":"open"}""")]
    [InlineData("""{"state":"opened"}""")]
    public async Task IsClosedAsync_OpenIssue_ReturnsFalse(string json)
    {
        _handler.Respond(json);
        (await Reader().IsClosedAsync("https://github.com/acme/api/issues/7", CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("https://github.example.com/acme/api/issues/7")]
    [InlineData("https://github.com/acme/../issues/7")]
    [InlineData("https://github.com/acme/api/issues/7?x=https://evil.example")]
    [InlineData("https://gitlab.com/groups/acme/-/work_items/7")]
    [InlineData("http://github.com/acme/api/issues/7")]
    public async Task IsClosedAsync_AnyOtherUrl_ReturnsNull_WithoutARequest(string issueUrl)
    {
        (await Reader().IsClosedAsync(issueUrl, CancellationToken.None)).Should().BeNull();
        _handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://evil.example/?u=https://github.com/acme/api/issues/7")]
    [InlineData("https://evil.example/?u=https://gitlab.com/acme/api/-/issues/7")]
    [InlineData("https://gitlab.com/acme/api/-/issues/7?x=https://evil.example")]
    [InlineData("https://gitlab.com/acme/-/issues/7")]
    [InlineData("https://github.com/acme/./issues/7")]
    public async Task IsClosedAsync_UrlWithExtraOrMissingParts_ReturnsNull_WithoutARequest(string issueUrl)
    {
        (await Reader().IsClosedAsync(issueUrl, CancellationToken.None)).Should().BeNull();
        _handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://GitHub.com/Acme/API/issues/7", "https://api.github.com/repos/Acme/API/issues/7")]
    [InlineData("https://GitLab.com/Acme/API/-/Issues/7", "https://gitlab.com/api/v4/projects/Acme%2FAPI/issues/7")]
    public async Task IsClosedAsync_UpperCaseUrl_IsRead(string issueUrl, string apiUrl)
    {
        _handler.Respond(ClosedIssue);

        (await Reader().IsClosedAsync(issueUrl, CancellationToken.None)).Should().BeTrue();

        _handler.Requests.Should().ContainSingle().Which.RequestUri!.AbsoluteUri.Should().Be(apiUrl);
    }

    [Fact]
    public async Task IsClosedAsync_UsesTheNamedClient()
    {
        _handler.Respond(ClosedIssue);

        await Reader().IsClosedAsync(Issue7, CancellationToken.None);

        _handler.ClientNames.Should().Equal(PublicIssueReader.HttpClientName);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task IsClosedAsync_Refused_ReturnsNull(HttpStatusCode status)
    {
        // The body would read as "closed", so only the status check gives null.
        _handler.Respond(ClosedIssue, status);
        (await Reader().IsClosedAsync("https://github.com/acme/secret/issues/7", CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"message":"x"}""")]
    [InlineData("[]")]
    public async Task IsClosedAsync_UnexpectedAnswer_ReturnsNull(string body)
    {
        _handler.Respond(body);
        (await Reader().IsClosedAsync("https://github.com/acme/api/issues/7", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task IsClosedAsync_UnexpectedAnswer_DoesNotStopOtherIssuesOfTheHost()
    {
        var reader = Reader();
        _handler.Respond("not json");
        (await reader.IsClosedAsync(Issue7, CancellationToken.None)).Should().BeNull();
        _handler.Respond(ClosedIssue);

        (await reader.IsClosedAsync(Issue8, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task IsClosedAsync_KeepsEveryAnswerFor15Minutes()
    {
        const string url = "https://github.com/acme/api/issues/7";
        var reader = Reader();
        _handler.Respond("{}", HttpStatusCode.NotFound);
        (await reader.IsClosedAsync(url, CancellationToken.None)).Should().BeNull();
        _handler.Respond("""{"state":"closed"}""");
        _time.Advance(TimeSpan.FromMinutes(14));
        (await reader.IsClosedAsync(url, CancellationToken.None)).Should().BeNull();
        _handler.Requests.Should().ContainSingle();

        _time.Advance(TimeSpan.FromMinutes(1));
        (await reader.IsClosedAsync(url, CancellationToken.None)).Should().BeTrue();
        _handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task IsClosedAsync_OpenAnswer_IsKept()
    {
        var reader = Reader();
        _handler.Respond("""{"state":"open"}""");
        (await reader.IsClosedAsync(Issue7, CancellationToken.None)).Should().BeFalse();
        _handler.Respond(ClosedIssue);
        _time.Advance(TimeSpan.FromMinutes(14));

        (await reader.IsClosedAsync(Issue7, CancellationToken.None)).Should().BeFalse();
        _handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task IsClosedAsync_DropsExpiredAnswers_AndKeepsTheOthers()
    {
        var start = _time.GetUtcNow();
        var reader = Reader();
        _handler.Respond(ClosedIssue);
        await reader.IsClosedAsync(Issue7, CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(10));
        await reader.IsClosedAsync(Issue8, CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(5));
        await reader.IsClosedAsync("https://github.com/acme/api/issues/9", CancellationToken.None);

        // With the clock set back, the first answer would still count if it had been kept.
        _time.AdjustTime(start.AddMinutes(12));
        await reader.IsClosedAsync(Issue8, CancellationToken.None);
        _handler.Requests.Should().HaveCount(3, "an answer that has not expired is kept");
        await reader.IsClosedAsync(Issue7, CancellationToken.None);
        _handler.Requests.Should().HaveCount(4, "an expired answer is removed");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task IsClosedAsync_LimitReached_AsksTheHostAgainAfter15Minutes_AndOtherHostsAtOnce(HttpStatusCode status)
    {
        var reader = Reader();
        _handler.Respond("{}", status, limitUsedUp: status == HttpStatusCode.Forbidden);
        await reader.IsClosedAsync("https://github.com/acme/api/issues/7", CancellationToken.None);
        _handler.Respond("""{"state":"closed"}""");

        (await reader.IsClosedAsync("https://github.com/acme/api/issues/8", CancellationToken.None)).Should().BeNull();
        _handler.Requests.Should().ContainSingle("the limited host is not asked for another issue");
        (await reader.IsClosedAsync("https://gitlab.com/acme/api/-/issues/8", CancellationToken.None)).Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(15));
        (await reader.IsClosedAsync("https://github.com/acme/api/issues/8", CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task IsClosedAsync_ForbiddenWithRetryAfter_LeavesTheHostAlone()
    {
        var reader = Reader();
        _handler.Respond("{}", HttpStatusCode.Forbidden,
            headers: h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60)));
        await reader.IsClosedAsync(Issue7, CancellationToken.None);
        _handler.Respond(ClosedIssue);

        (await reader.IsClosedAsync(Issue8, CancellationToken.None)).Should().BeNull();
        _handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "59")]
    [InlineData(HttpStatusCode.NotFound, "0")]
    public async Task IsClosedAsync_NoRequestLimit_DoesNotStopOtherIssuesOfTheHost(HttpStatusCode status, string remaining)
    {
        var reader = Reader();
        _handler.Respond("{}", status, headers: h => h.Add("x-ratelimit-remaining", remaining));
        await reader.IsClosedAsync(Issue7, CancellationToken.None);
        _handler.Respond(ClosedIssue);

        (await reader.IsClosedAsync(Issue8, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task IsClosedAsync_LimitReached_StillReturnsKeptAnswers()
    {
        var reader = Reader();
        _handler.Respond(ClosedIssue);
        await reader.IsClosedAsync(Issue7, CancellationToken.None);
        _handler.Respond("{}", HttpStatusCode.TooManyRequests);
        await reader.IsClosedAsync(Issue8, CancellationToken.None);

        (await reader.IsClosedAsync(Issue7, CancellationToken.None)).Should().BeTrue();
        _handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task IsClosedAsync_ForbiddenIssue_DoesNotStopOtherIssuesOfTheHost()
    {
        var reader = Reader();
        _handler.Respond("{}", HttpStatusCode.Forbidden);
        (await reader.IsClosedAsync("https://gitlab.com/acme/api/-/issues/7", CancellationToken.None)).Should().BeNull();
        _handler.Respond("""{"state":"closed"}""");

        (await reader.IsClosedAsync("https://gitlab.com/acme/lib/-/issues/8", CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task IsClosedAsync_HostNotReachable_IsAskedOncePer15Minutes()
    {
        var reader = Reader();
        _handler.Fail(new HttpRequestException("no route"));
        (await reader.IsClosedAsync("https://github.com/acme/api/issues/7", CancellationToken.None)).Should().BeNull();
        (await reader.IsClosedAsync("https://github.com/acme/api/issues/8", CancellationToken.None)).Should().BeNull();

        _handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task IsClosedAsync_HostNotReachable_IsAskedAgainAfter15Minutes()
    {
        var reader = Reader();
        _handler.Fail(new HttpRequestException("no route"));
        await reader.IsClosedAsync(Issue7, CancellationToken.None);
        _handler.Respond(ClosedIssue);
        _time.Advance(TimeSpan.FromMinutes(15));

        (await reader.IsClosedAsync(Issue8, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task IsClosedAsync_TimedOut_ReturnsNull_AndLeavesTheHostAlone()
    {
        var reader = Reader();
        _handler.Fail(new TaskCanceledException("timed out"));
        (await reader.IsClosedAsync(Issue7, CancellationToken.None)).Should().BeNull();
        _handler.Respond(ClosedIssue);

        (await reader.IsClosedAsync(Issue8, CancellationToken.None)).Should().BeNull();
        _handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task IsClosedAsync_Cancelled_Throws_AndKeepsNothing()
    {
        var reader = Reader();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await FluentActions.Awaiting(() => reader.IsClosedAsync("https://github.com/acme/api/issues/7", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        _handler.Respond("""{"state":"closed"}""");
        (await reader.IsClosedAsync("https://github.com/acme/api/issues/7", CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task IsClosedAsync_CancelledWhileWaiting_Throws()
    {
        using var cts = new CancellationTokenSource();
        _handler.Hang();
        var read = Reader().IsClosedAsync(Issue7, cts.Token);
        read.IsCompleted.Should().BeFalse("the host has not answered yet");

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => read.WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Constructor_NullArgument_Throws()
    {
        FluentActions.Invoking(() => new PublicIssueReader(null!, _time, Logger.None))
            .Should().Throw<ArgumentNullException>().WithParameterName("httpClientFactory");
        FluentActions.Invoking(() => new PublicIssueReader(_handler, null!, Logger.None))
            .Should().Throw<ArgumentNullException>().WithParameterName("timeProvider");
        FluentActions.Invoking(() => new PublicIssueReader(_handler, _time, null!))
            .Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [Fact]
    public async Task IsClosedAsync_NullUrl_Throws()
    {
        await FluentActions.Awaiting(() => Reader().IsClosedAsync(null!, CancellationToken.None))
            .Should().ThrowAsync<ArgumentNullException>().WithParameterName("issueUrl");
    }

    private sealed class StubHandler : HttpMessageHandler, IHttpClientFactory
    {
        private string _body = "{}";
        private HttpStatusCode _status = HttpStatusCode.OK;
        private bool _limitUsedUp;
        private Action<HttpResponseHeaders>? _headers;
        private Exception? _failure;
        private bool _hang;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> ClientNames { get; } = [];

        public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK, bool limitUsedUp = false,
            Action<HttpResponseHeaders>? headers = null) =>
            (_body, _status, _limitUsedUp, _headers, _failure) = (body, status, limitUsedUp, headers, null);

        public void Fail(Exception failure) => _failure = failure;

        /// <summary>The host accepts the request and never answers.</summary>
        public void Hang() => _hang = true;

        public HttpClient CreateClient(string name)
        {
            ClientNames.Add(name);
            return new(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (_hang)
                return new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(cancellationToken);
            if (_failure is not null)
                return Task.FromException<HttpResponseMessage>(_failure);

            var response = new HttpResponseMessage(_status) { Content = new StringContent(_body) };
            if (_limitUsedUp)
                response.Headers.Add("x-ratelimit-remaining", "0");
            _headers?.Invoke(response.Headers);
            return Task.FromResult(response);
        }
    }
}
