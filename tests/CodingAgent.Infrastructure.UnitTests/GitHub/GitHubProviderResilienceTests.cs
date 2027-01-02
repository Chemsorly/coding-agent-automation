using AwesomeAssertions;
using Moq;
using Octokit;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using WireMock.Server;
using PipelineRateLimitExceededException = CodingAgent.Pipeline.Models.RateLimitExceededException;

namespace CodingAgent.Infrastructure.UnitTests.GitHub;

/// <summary>
/// Tests for ExecuteWithResilienceAsync — verifies retry on transient errors,
/// non-retryable exception passthrough, rate limit backoff and rate-limit wrapping.
/// </summary>
/// <remarks>
/// In [Collection("StaticLogger")] because the rate-limit tests replace the global Serilog
/// Log.Logger to assert the warning emitted before wrapping.
/// </remarks>
[Collection("StaticLogger")]
public class GitHubProviderResilienceTests : IDisposable
{
    private readonly Mock<IGitHubClient> _mockClient;
    private readonly Mock<IRepositoriesClient> _mockRepos;
    private readonly TestableResilienceProvider _provider;
    private readonly CollectingSink _sink;
    private readonly ILogger _previousLogger;

    public GitHubProviderResilienceTests()
    {
        _previousLogger = Log.Logger;
        _sink = new CollectingSink();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(_sink)
            .CreateLogger();

        _mockClient = new Mock<IGitHubClient>();
        _mockRepos = new Mock<IRepositoriesClient>();
        _mockClient.Setup(c => c.Repository).Returns(_mockRepos.Object);
        _provider = new TestableResilienceProvider(_mockClient.Object);
    }

    public void Dispose()
    {
        Log.Logger = _previousLogger;
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_TransientError_RetriesAndSucceeds()
    {
        var callCount = 0;
        var result = await _provider.InvokeWithResilienceAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
                throw new HttpRequestException("DNS resolution failed");
            return "success";
        }, "TestOp", CancellationToken.None);

        result.Should().Be("success");
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_NotFoundException_FailsImmediately()
    {
        var callCount = 0;
        var act = () => _provider.InvokeWithResilienceAsync<string>(async _ =>
        {
            callCount++;
            throw new NotFoundException("Not Found", System.Net.HttpStatusCode.NotFound);
        }, "TestOp", CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
        callCount.Should().Be(1); // No retry
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_AuthorizationException_RetriesAndFails()
    {
        var callCount = 0;
        var act = () => _provider.InvokeWithResilienceAsync<string>(async _ =>
        {
            callCount++;
            throw new AuthorizationException(CreateMockResponse(System.Net.HttpStatusCode.Unauthorized));
        }, "TestOp", CancellationToken.None);

        await act.Should().ThrowAsync<AuthorizationException>();
        callCount.Should().Be(4); // 1 initial + 3 retries (token propagation 401 is now retried)
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_5xxApiException_Retries()
    {
        var callCount = 0;
        var result = await _provider.InvokeWithResilienceAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
                throw new ApiException("Bad Gateway", System.Net.HttpStatusCode.BadGateway);
            return "success";
        }, "TestOp", CancellationToken.None);

        result.Should().Be("success");
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_RateLimitExceeded_RetriesWithBackoff()
    {
        var callCount = 0;
        var result = await _provider.InvokeWithResilienceAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
            {
                var response = CreateRateLimitResponse();
                throw new Octokit.RateLimitExceededException(response);
            }
            return "success";
        }, "TestOp", CancellationToken.None);

        result.Should().Be("success");
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_RateLimitExhausted_ThrowsPipelineRateLimitException()
    {
        var resetTime = DateTimeOffset.UtcNow.AddSeconds(-1);
        var act = () => _provider.InvokeWithResilienceAsync<string>(async _ =>
        {
            var response = CreateRateLimitResponse(resetTime);
            throw new Octokit.RateLimitExceededException(response);
        }, "TestOp", CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PipelineRateLimitExceededException>();
        thrown.Which.InnerException.Should().BeOfType<Octokit.RateLimitExceededException>();
        thrown.Which.ResetAt.Should().BeCloseTo(resetTime, TimeSpan.FromSeconds(2));
        AssertRateLimitWarning(thrown.Which.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_AbuseExceptionWithRetryAfter_RetriesAndWrapsWithResetFromHeader()
    {
        using var server = WireMockServer.Start();
        var before = DateTimeOffset.UtcNow;

        var thrown = await ExecuteRateLimitSequenceAsync(
            server,
            403,
            GitHubRateLimitTestHelper.AbuseMessage,
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "5")));

        thrown.InnerException.Should().BeOfType<AbuseException>();
        thrown.ResetAt.Should().BeOnOrAfter(before.AddSeconds(4));
        thrown.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(6));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_AbuseExceptionWithoutRetryAfter_UsesDefaultWait()
    {
        using var server = WireMockServer.Start();
        GitHubRateLimitTestHelper.StubGet(
            server,
            GitHubRateLimitTestHelper.RepositoryPath,
            403,
            GitHubRateLimitTestHelper.AbuseMessage);
        var provider = CreateWireMockProvider(server);
        var before = DateTimeOffset.UtcNow;

        var act = () => GetRepositoryAsync(provider);

        var thrown = await act.Should().ThrowAsync<PipelineRateLimitExceededException>();
        thrown.Which.InnerException.Should().BeOfType<AbuseException>();
        thrown.Which.ResetAt.Should().BeOnOrAfter(before.AddSeconds(60));
        thrown.Which.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(61));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.Which.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_SecondaryRateLimit403_RetriesAndWrapsWithRetryAfterReset()
    {
        using var server = WireMockServer.Start();
        var before = DateTimeOffset.UtcNow;

        var thrown = await ExecuteRateLimitSequenceAsync(
            server,
            403,
            GitHubRateLimitTestHelper.SecondaryRateLimitMessage,
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "5")));

        thrown.InnerException.Should().BeOfType<SecondaryRateLimitExceededException>();
        thrown.ResetAt.Should().BeOnOrAfter(before.AddSeconds(4));
        thrown.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(6));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_TooManyRequests_RetriesAndWrapsWithRetryAfterReset()
    {
        using var server = WireMockServer.Start();
        var before = DateTimeOffset.UtcNow;

        var thrown = await ExecuteRateLimitSequenceAsync(
            server,
            429,
            GitHubRateLimitTestHelper.TooManyRequestsMessage,
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "5")));

        var apiException = thrown.InnerException.Should().BeOfType<ApiException>().Which;
        apiException.StatusCode.Should().Be(System.Net.HttpStatusCode.TooManyRequests);
        thrown.ResetAt.Should().BeOnOrAfter(before.AddSeconds(4));
        thrown.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(6));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_TooManyRequestsWithoutRetryAfter_UsesResetHeaderWhenNoRequestsRemain()
    {
        using var server = WireMockServer.Start();
        var pastReset = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds().ToString();
        var finalReset = DateTimeOffset.UtcNow.AddSeconds(5);
        var finalResetSeconds = finalReset.ToUnixTimeSeconds().ToString();
        var pastHeaders = GitHubRateLimitTestHelper.Headers(
            ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", pastReset));

        var thrown = await ExecuteRateLimitSequenceAsync(
            server,
            429,
            GitHubRateLimitTestHelper.TooManyRequestsMessage,
            pastHeaders,
            pastHeaders,
            pastHeaders,
            GitHubRateLimitTestHelper.Headers(
                ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", finalResetSeconds)));

        var apiException = thrown.InnerException.Should().BeOfType<ApiException>().Which;
        apiException.StatusCode.Should().Be(System.Net.HttpStatusCode.TooManyRequests);
        thrown.ResetAt.Should().Be(
            DateTimeOffset.FromUnixTimeSeconds(finalReset.ToUnixTimeSeconds()));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_SecondaryRateLimit403WithoutRetryAfter_UsesResetHeaderWhenNoRequestsRemain()
    {
        using var server = WireMockServer.Start();
        var pastReset = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds().ToString();
        var finalReset = DateTimeOffset.UtcNow.AddSeconds(5);
        var finalResetSeconds = finalReset.ToUnixTimeSeconds().ToString();
        var pastHeaders = GitHubRateLimitTestHelper.Headers(
            ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", pastReset));

        var thrown = await ExecuteRateLimitSequenceAsync(
            server,
            403,
            GitHubRateLimitTestHelper.SecondaryRateLimitMessage,
            pastHeaders,
            pastHeaders,
            pastHeaders,
            GitHubRateLimitTestHelper.Headers(
                ("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", finalResetSeconds)));

        thrown.InnerException.Should().BeOfType<SecondaryRateLimitExceededException>();
        thrown.ResetAt.Should().Be(
            DateTimeOffset.FromUnixTimeSeconds(finalReset.ToUnixTimeSeconds()));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_RetryAfterTakesPrecedenceOverConflictingResetHeader()
    {
        using var server = WireMockServer.Start();
        var farReset = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString();
        var before = DateTimeOffset.UtcNow;

        var thrown = await ExecuteRateLimitSequenceAsync(
            server,
            429,
            GitHubRateLimitTestHelper.TooManyRequestsMessage,
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(("Retry-After", "0")),
            GitHubRateLimitTestHelper.Headers(
                ("Retry-After", "5"),
                ("X-RateLimit-Remaining", "0"),
                ("X-RateLimit-Reset", farReset)));

        thrown.InnerException.Should().BeOfType<ApiException>();
        thrown.ResetAt.Should().BeOnOrAfter(before.AddSeconds(4));
        thrown.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(6));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_ExtremeRetryAfter_FallsBackToDefaultWait()
    {
        using var server = WireMockServer.Start();
        GitHubRateLimitTestHelper.StubGet(
            server,
            GitHubRateLimitTestHelper.RepositoryPath,
            429,
            GitHubRateLimitTestHelper.TooManyRequestsMessage,
            GitHubRateLimitTestHelper.Headers(("Retry-After", "922337203686")));
        var provider = CreateWireMockProvider(server);
        var before = DateTimeOffset.UtcNow;

        var act = () => GetRepositoryAsync(provider);

        var thrown = await act.Should().ThrowAsync<PipelineRateLimitExceededException>();
        thrown.Which.InnerException.Should().BeOfType<ApiException>();
        thrown.Which.ResetAt.Should().BeOnOrAfter(before.AddSeconds(60));
        thrown.Which.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(61));
        server.LogEntries.Should().HaveCount(4);
        AssertRateLimitWarning(thrown.Which.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_TooManyRequestsWithoutHeaders_UsesDefaultWait()
    {
        using var server = WireMockServer.Start();
        GitHubRateLimitTestHelper.StubGet(
            server,
            GitHubRateLimitTestHelper.RepositoryPath,
            429,
            GitHubRateLimitTestHelper.TooManyRequestsMessage);
        var provider = CreateWireMockProvider(server);
        var before = DateTimeOffset.UtcNow;

        var act = () => GetRepositoryAsync(provider);

        var thrown = await act.Should().ThrowAsync<PipelineRateLimitExceededException>();
        thrown.Which.InnerException.Should().BeOfType<ApiException>();
        thrown.Which.ResetAt.Should().BeOnOrAfter(before.AddSeconds(60));
        thrown.Which.ResetAt.Should().BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(61));
        AssertRateLimitWarning(thrown.Which.ResetAt);
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_ForbiddenWithoutRateLimit_DoesNotRetryOrWrap()
    {
        using var server = WireMockServer.Start();
        GitHubRateLimitTestHelper.StubGet(
            server,
            GitHubRateLimitTestHelper.RepositoryPath,
            403,
            GitHubRateLimitTestHelper.PlainForbiddenMessage);
        var provider = CreateWireMockProvider(server);

        var act = () => GetRepositoryAsync(provider);

        await act.Should().ThrowAsync<ForbiddenException>();
        server.LogEntries.Should().ContainSingle();
        _sink.Events.Should().NotContain(e =>
            e.MessageTemplate.Text.Contains("rate limit exceeded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_MaxRetriesExhausted_ThrowsOriginalException()
    {
        var callCount = 0;
        var act = () => _provider.InvokeWithResilienceAsync<string>(async _ =>
        {
            callCount++;
            throw new HttpRequestException("persistent failure");
        }, "TestOp", CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>()
            .WithMessage("persistent failure");
        callCount.Should().Be(4); // 1 initial + 3 retries
    }

    [Fact]
    public async Task ExecuteWithResilienceAsync_VoidOverload_RetriesOnTransient()
    {
        var callCount = 0;
        await _provider.InvokeVoidWithResilienceAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
                throw new HttpRequestException("transient");
        }, "TestOp", CancellationToken.None);

        callCount.Should().Be(2);
    }

    private static TestableResilienceProvider CreateWireMockProvider(WireMockServer server) =>
        new(GitHubRateLimitTestHelper.CreateClient(server));

    private static async Task<PipelineRateLimitExceededException> ExecuteRateLimitSequenceAsync(
        WireMockServer server,
        int statusCode,
        string message,
        params IReadOnlyDictionary<string, string>[] headersPerAttempt)
    {
        GitHubRateLimitTestHelper.StubResponseSequence(
            server,
            GitHubRateLimitTestHelper.RepositoryPath,
            statusCode,
            message,
            headersPerAttempt);
        var provider = CreateWireMockProvider(server);
        var act = () => GetRepositoryAsync(provider);

        var thrown = await act.Should().ThrowAsync<PipelineRateLimitExceededException>();
        return thrown.Which;
    }

    private static Task<Repository> GetRepositoryAsync(TestableResilienceProvider provider) =>
        provider.InvokeWithResilienceAsync(
            client => client.Repository.Get(
                GitHubRateLimitTestHelper.Owner, GitHubRateLimitTestHelper.Repo),
            "GetRepository", CancellationToken.None);

    private void AssertRateLimitWarning(DateTimeOffset? expectedResetAt = null)
    {
        var warning = _sink.Events
            .Should().ContainSingle(e =>
                e.Level == LogEventLevel.Warning &&
                e.MessageTemplate.Text.Contains("rate limit exceeded", StringComparison.OrdinalIgnoreCase))
            .Which;

        if (expectedResetAt.HasValue)
        {
            warning.Properties.Should().ContainKey("Reset");
            var scalar = warning.Properties["Reset"].Should().BeOfType<ScalarValue>().Which;
            scalar.Value.Should().BeOfType<DateTimeOffset>().Which
                .Should().BeCloseTo(expectedResetAt.Value, TimeSpan.FromSeconds(2));
        }
    }

    private static IResponse CreateMockResponse(System.Net.HttpStatusCode statusCode)
    {
        var mock = new Mock<IResponse>();
        mock.Setup(r => r.StatusCode).Returns(statusCode);
        mock.Setup(r => r.Headers).Returns(new Dictionary<string, string>());
        mock.Setup(r => r.Body).Returns("");
        mock.Setup(r => r.ContentType).Returns("application/json");
        return mock.Object;
    }

    private static IResponse CreateRateLimitResponse(DateTimeOffset? resetTimeOverride = null)
    {
        // Already past: the retry delay honours a future reset, and these tests only count attempts.
        var resetTime = resetTimeOverride ?? DateTimeOffset.UtcNow.AddSeconds(-1);
        var rateLimit = new RateLimit(5000, 0, resetTime.ToUnixTimeSeconds());
        var apiInfo = new ApiInfo(
            new Dictionary<string, Uri>(), new List<string>(), new List<string>(),
            string.Empty, rateLimit);

        var mock = new Mock<IResponse>();
        mock.Setup(r => r.StatusCode).Returns(System.Net.HttpStatusCode.Forbidden);
        mock.Setup(r => r.Headers).Returns(new Dictionary<string, string>());
        mock.Setup(r => r.Body).Returns("");
        mock.Setup(r => r.ContentType).Returns("application/json");
        mock.Setup(r => r.ApiInfo).Returns(apiInfo);
        return mock.Object;
    }

    /// <summary>
    /// Simple sink that collects log events for assertion.
    /// Thread-safe: Emit/Clear are locked to prevent concurrent modification
    /// when Serilog's async pipeline emits on a background thread while the test asserts.
    /// </summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private readonly object _lock = new();
        private readonly List<LogEvent> _events = new();

        public IReadOnlyList<LogEvent> Events { get { lock (_lock) { return _events.ToList(); } } }

        public void Emit(LogEvent logEvent) { lock (_lock) { _events.Add(logEvent); } }
        public void Clear() { lock (_lock) { _events.Clear(); } }
    }

    /// <summary>
    /// Test subclass that exposes the protected ExecuteWithResilienceAsync methods.
    /// </summary>
    private sealed class TestableResilienceProvider : CodingAgent.Infrastructure.GitHub.GitHubProviderBase
    {
        public TestableResilienceProvider(IGitHubClient client)
            : base(new CodingAgent.Infrastructure.GitHub.GitHubConnectionInfo("https://api.github.com", "test-owner", "test-repo"), client)
        {
        }

        public Task<T> InvokeWithResilienceAsync<T>(
            Func<IGitHubClient, Task<T>> operation, string operationName, CancellationToken ct)
            => ExecuteWithResilienceAsync(operation, operationName, ct);

        public Task InvokeVoidWithResilienceAsync(
            Func<IGitHubClient, Task> operation, string operationName, CancellationToken ct)
            => ExecuteWithResilienceAsync(operation, operationName, ct);
    }
}
