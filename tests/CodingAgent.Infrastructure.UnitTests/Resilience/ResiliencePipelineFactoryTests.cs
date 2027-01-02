using AwesomeAssertions;
using System.Globalization;
using System.Net;
using LibGit2Sharp;
using Octokit;
using Polly.Timeout;
using CodingAgent.Infrastructure.Resilience;
using Serilog;

namespace CodingAgent.Infrastructure.UnitTests.Resilience;

[Collection("StaticLogger")]
public class ResiliencePipelineFactoryTests
{
    [Fact]
    public void IsGitHubRateLimit_PrimaryRateLimitExceeded_ReturnsTrue()
    {
        var ex = new Octokit.RateLimitExceededException(
            CreateRateLimitResponse(DateTimeOffset.UtcNow.AddMinutes(1)));
        ResiliencePipelineFactory.IsGitHubRateLimit(ex).Should().BeTrue();
    }

    [Fact]
    public void IsGitHubRateLimit_SecondaryRateLimitExceeded_ReturnsTrue()
    {
        var ex = new SecondaryRateLimitExceededException(
            CreateMockResponse(HttpStatusCode.Forbidden));
        ResiliencePipelineFactory.IsGitHubRateLimit(ex).Should().BeTrue();
    }

    [Fact]
    public void IsGitHubRateLimit_AbuseException_ReturnsTrue()
    {
        var ex = new AbuseException(CreateMockResponse(HttpStatusCode.Forbidden));
        ResiliencePipelineFactory.IsGitHubRateLimit(ex).Should().BeTrue();
    }

    [Fact]
    public void IsGitHubRateLimit_429ApiException_ReturnsTrue()
    {
        var ex = new ApiException("Too Many Requests", (HttpStatusCode)429);
        ResiliencePipelineFactory.IsGitHubRateLimit(ex).Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public void IsGitHubRateLimit_PlainApiException_ReturnsFalse(HttpStatusCode statusCode)
    {
        var ex = new ApiException("plain", statusCode);
        ResiliencePipelineFactory.IsGitHubRateLimit(ex).Should().BeFalse();
    }

    [Fact]
    public void IsGitHubRateLimit_NonOctokitException_ReturnsFalse()
    {
        ResiliencePipelineFactory.IsGitHubRateLimit(new Exception("not octokit")).Should().BeFalse();
    }

    [Fact]
    public void IsGitHubRateLimit_PlainForbiddenException_ReturnsFalse()
    {
        var ex = new ForbiddenException(CreateMockResponse(HttpStatusCode.Forbidden));
        ResiliencePipelineFactory.IsGitHubRateLimit(ex).Should().BeFalse();
    }

    private static readonly DateTimeOffset HeaderTestNow = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("Retry-After", "0", 0)]
    [InlineData("Retry-After", "60", 60)]
    [InlineData("Retry-After", " 90 ", 90)]
    [InlineData("retry-after", "15", 15)]
    public void GetRetryAfterFromHeaders_DeltaSeconds_ReturnsDelay(
        string headerName, string value, int expectedSeconds)
    {
        var ex = CreateApiExceptionWithHeaders((headerName, value));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, HeaderTestNow)
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void GetRetryAfterFromHeaders_HttpDateInFuture_ReturnsDelay()
    {
        var ex = CreateApiExceptionWithHeaders(("Retry-After", "Fri, 01 Jan 2027 00:00:30 GMT"));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, HeaderTestNow)
            .Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void GetRetryAfterFromHeaders_DeltaSecondsAtMaxDelay_ReturnsDelay()
    {
        var seconds = ((long)ResiliencePipelineFactory.MaxHeaderRetryDelay.TotalSeconds)
            .ToString(CultureInfo.InvariantCulture);
        var ex = CreateApiExceptionWithHeaders(("Retry-After", seconds));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, HeaderTestNow)
            .Should().Be(ResiliencePipelineFactory.MaxHeaderRetryDelay);
    }

    [Fact]
    public void GetRetryAfterFromHeaders_DeltaSecondsExceedingDateTimeOffsetRange_ReturnsNull()
    {
        var now = DateTimeOffset.MaxValue.AddSeconds(-10);
        var ex = CreateApiExceptionWithHeaders(("Retry-After", "60"));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, now).Should().BeNull();
    }

    [Fact]
    public void GetRetryAfterFromHeaders_HttpDateAtMaxDelay_ReturnsDelay()
    {
        var retryAt = HeaderTestNow.Add(ResiliencePipelineFactory.MaxHeaderRetryDelay);
        var ex = CreateApiExceptionWithHeaders(
            ("Retry-After", retryAt.ToString("R", CultureInfo.InvariantCulture)));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, HeaderTestNow)
            .Should().Be(ResiliencePipelineFactory.MaxHeaderRetryDelay);
    }

    [Fact]
    public void GetRetryAfterFromHeaders_HttpDateBeyondMaxDelay_ReturnsNull()
    {
        var retryAt = HeaderTestNow.Add(ResiliencePipelineFactory.MaxHeaderRetryDelay).AddSeconds(1);
        var ex = CreateApiExceptionWithHeaders(
            ("Retry-After", retryAt.ToString("R", CultureInfo.InvariantCulture)));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, HeaderTestNow).Should().BeNull();
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("not-a-date")]
    [InlineData("Fri, 01 Jan 2026 00:00:00 GMT")]
    [InlineData("Sat, 01 Jan 2028 00:00:00 GMT")]
    [InlineData("4233601")]
    [InlineData("922337203686")]
    [InlineData("99999999999999999999")]
    public void GetRetryAfterFromHeaders_InvalidValue_ReturnsNull(string value)
    {
        var ex = CreateApiExceptionWithHeaders(("Retry-After", value));

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(ex, HeaderTestNow).Should().BeNull();
    }

    [Fact]
    public void GetRetryAfterFromHeaders_NullResponseOrHeaders_ReturnsNull()
    {
        var noResponse = new ApiException("Too Many Requests", (HttpStatusCode)429);
        var nullHeadersResponse = new Moq.Mock<Octokit.IResponse>();
        nullHeadersResponse.Setup(r => r.StatusCode).Returns(HttpStatusCode.TooManyRequests);
        nullHeadersResponse.Setup(r => r.Headers)
            .Returns((IReadOnlyDictionary<string, string>)null!);
        var nullHeaders = new ApiException(nullHeadersResponse.Object);

        ResiliencePipelineFactory.GetRetryAfterFromHeaders(noResponse, HeaderTestNow).Should().BeNull();
        ResiliencePipelineFactory.GetRetryAfterFromHeaders(nullHeaders, HeaderTestNow).Should().BeNull();
    }

    [Fact]
    public void GetRateLimitResetFromHeaders_RemainingZeroAndValidReset_ReturnsEpoch()
    {
        var reset = DateTimeOffset.FromUnixTimeSeconds(1798833226);
        var ex = CreateApiExceptionWithHeaders(
            ("x-ratelimit-remaining", "0"),
            ("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString()));

        ResiliencePipelineFactory.GetRateLimitResetFromHeaders(ex, HeaderTestNow).Should().Be(reset);
    }

    [Theory]
    [InlineData("1", "1798833226")]
    [InlineData("-1", "1798833226")]
    [InlineData("not-a-number", "1798833226")]
    [InlineData("0", "not-a-number")]
    [InlineData("0", "-62135596801")]
    [InlineData("0", "999999999999999999")]
    public void GetRateLimitResetFromHeaders_InvalidOrNonZeroRemaining_ReturnsNull(
        string remaining, string reset)
    {
        var ex = CreateApiExceptionWithHeaders(
            ("X-RateLimit-Remaining", remaining),
            ("X-RateLimit-Reset", reset));

        ResiliencePipelineFactory.GetRateLimitResetFromHeaders(ex, HeaderTestNow).Should().BeNull();
    }

    [Fact]
    public void GetRateLimitResetFromHeaders_ResetAtMaxDelay_ReturnsEpoch()
    {
        var reset = DateTimeOffset.FromUnixTimeSeconds(
            HeaderTestNow.Add(ResiliencePipelineFactory.MaxHeaderRetryDelay).ToUnixTimeSeconds());
        var ex = CreateApiExceptionWithHeaders(
            ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));

        ResiliencePipelineFactory.GetRateLimitResetFromHeaders(ex, HeaderTestNow).Should().Be(reset);
    }

    [Fact]
    public void GetRateLimitResetFromHeaders_ResetBeyondMaxDelay_ReturnsNull()
    {
        var reset = HeaderTestNow.Add(ResiliencePipelineFactory.MaxHeaderRetryDelay).AddSeconds(1);
        var ex = CreateApiExceptionWithHeaders(
            ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));

        ResiliencePipelineFactory.GetRateLimitResetFromHeaders(ex, HeaderTestNow).Should().BeNull();
    }

    [Fact]
    public void GetRateLimitResetFromHeaders_PastReset_ReturnsPastEpoch()
    {
        var now = DateTimeOffset.UtcNow;
        var reset = now.AddMinutes(-5);
        var ex = CreateApiExceptionWithHeaders(
            ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString()));

        ResiliencePipelineFactory.GetRateLimitResetFromHeaders(ex, now)
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(reset.ToUnixTimeSeconds()));
    }

    [Fact]
    public void IsRetryableApiException_5xx_ReturnsTrue()
    {
        var response = CreateMockResponse(System.Net.HttpStatusCode.InternalServerError);
        var ex = new ApiException("Server Error", response.StatusCode);
        ResiliencePipelineFactory.IsRetryableApiException(ex).Should().BeTrue();
    }

    [Fact]
    public void IsRetryableApiException_502_ReturnsTrue()
    {
        var ex = new ApiException("Bad Gateway", System.Net.HttpStatusCode.BadGateway);
        ResiliencePipelineFactory.IsRetryableApiException(ex).Should().BeTrue();
    }

    [Fact]
    public void IsRetryableApiException_4xx_ReturnsFalse()
    {
        var ex = new ApiException("Not Found", System.Net.HttpStatusCode.NotFound);
        ResiliencePipelineFactory.IsRetryableApiException(ex).Should().BeFalse();
    }

    [Fact]
    public void IsRetryableApiException_401_ReturnsFalse()
    {
        var ex = new ApiException("Unauthorized", System.Net.HttpStatusCode.Unauthorized);
        ResiliencePipelineFactory.IsRetryableApiException(ex).Should().BeFalse();
    }

    [Theory]
    [InlineData("connection timed out")]
    [InlineData("DNS resolution failed")]
    [InlineData("connection reset by peer")]
    [InlineData("503 Service Unavailable")]
    [InlineData("network is unreachable")]
    [InlineData("Name or service not known")]
    [InlineData("could not resolve host")]
    public void IsTransientGitException_NetworkError_ReturnsTrue(string message)
    {
        var ex = new LibGit2SharpException(message);
        ResiliencePipelineFactory.IsTransientGitException(ex).Should().BeTrue();
    }

    [Theory]
    [InlineData("protected branch hook declined")]
    [InlineData("non-fast-forward update rejected")]
    [InlineData("rejected by remote")]
    [InlineData("cannot push non-fastforwardable reference")]
    [InlineData("cannot push because a reference that you are trying to update on the remote contains commits that are not present locally.")]
    public void IsTransientGitException_NonTransientError_ReturnsFalse(string message)
    {
        var ex = new LibGit2SharpException(message);
        ResiliencePipelineFactory.IsTransientGitException(ex).Should().BeFalse();
    }

    // Auth errors (401/403/authentication/credentials) are now retryable at the Polly level
    // because PushWithTokenFactory re-fetches a fresh token on each attempt. The permanent
    // non-retryable throw path (InvalidOperationException) is handled inside PushWithTokenFactory
    // before the exception reaches IsTransientGitException.
    [Theory]
    [InlineData("authentication required")]
    [InlineData("invalid credentials")]
    [InlineData("401 Unauthorized")]
    [InlineData("403 Forbidden")]
    public void IsTransientGitException_AuthError_ReturnsTrue(string message)
    {
        var ex = new LibGit2SharpException(message);
        ResiliencePipelineFactory.IsTransientGitException(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientGitException_WorkflowPermissionError_ReturnsFalse()
    {
        const string message = "refusing to allow a GitHub App to create or update workflow '.github/workflows/ci.yml' without 'workflows' permission";
        var ex = new LibGit2SharpException(message);
        ResiliencePipelineFactory.IsTransientGitException(ex).Should().BeFalse();
    }

    [Fact]
    public void IsTransientGitException_RemoteRefused_ReturnsFalse()
    {
        var ex = new LibGit2SharpException(PushErrorClassifier.RemoteRefusedMarker + " 'x.test'.");
        ResiliencePipelineFactory.IsTransientGitException(ex).Should().BeFalse();
    }

    [Fact]
    public void CreateGitHubApiPipeline_ReturnsNonNullPipeline()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(Log.Logger);
        pipeline.Should().NotBeNull();
    }

    [Fact]
    public void CreateGitNetworkPipeline_ReturnsNonNullPipeline()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitNetworkPipeline(Log.Logger);
        pipeline.Should().NotBeNull();
    }

    [Fact]
    public void CreateHttpPipeline_ReturnsNonNullPipeline()
    {
        var pipeline = ResiliencePipelineFactory.CreateHttpPipeline(Log.Logger);
        pipeline.Should().NotBeNull();
    }

    [Fact]
    public void CreateSignalRPipeline_ReturnsNonNullPipeline()
    {
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(Log.Logger);
        pipeline.Should().NotBeNull();
    }

    // TODO: Add a test verifying CreateGitHubActionsLogsPipeline retries AuthorizationException,
    // mirroring CreateGitHubApiPipeline_RetriesAuthorizationException, to guard against accidental removal.
    [Fact]
    public void CreateGitHubActionsLogsPipeline_ReturnsNonNullPipeline()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubActionsLogsPipeline(Log.Logger);
        pipeline.Should().NotBeNull();
    }

    [Fact]
    public async Task CreateGitNetworkPipeline_HangingOperation_ThrowsTimeoutRejectedException()
    {
        // Short per-attempt timeout (500ms) and short outer timeout (3s) for fast test execution.
        // With TimeoutRejectedException now retried (MaxRetryAttempts=3 → 4 attempts × 500ms + backoff),
        // the outer timeout caps total execution.
        var pipeline = ResiliencePipelineFactory.CreateGitNetworkPipeline(
            Log.Logger, TimeSpan.FromMilliseconds(500), outerTimeout: TimeSpan.FromSeconds(3));

        var act = () => pipeline.ExecuteAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateSignalRPipeline_HangingOperation_ThrowsTimeoutRejectedException()
    {
        // Short per-attempt timeout (500ms) and short outer timeout (3s) for fast test execution.
        // With TimeoutRejectedException now retried (MaxRetryAttempts=3 → 4 attempts × 500ms + backoff),
        // the outer timeout caps total execution.
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(
            Log.Logger, TimeSpan.FromMilliseconds(500), outerTimeout: TimeSpan.FromSeconds(3));

        var act = () => pipeline.ExecuteAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateGitNetworkPipeline_RetriesOnPerAttemptTimeout()
    {
        // Per-attempt timeout is 200ms; retryDelay shrunk to ~0 so the test exercises the retry
        // COUNT without waiting real exponential backoff (base 2s → ~6s before this change).
        // MaxRetryAttempts=3 → 4 total attempts when every attempt times out.
        var pipeline = ResiliencePipelineFactory.CreateGitNetworkPipeline(
            Log.Logger, TimeSpan.FromMilliseconds(200), outerTimeout: TimeSpan.FromSeconds(60),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async token =>
        {
            callCount++;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
        // MaxRetryAttempts=3 means 1 initial + 3 retries = 4 total attempts
        callCount.Should().Be(4);
    }

    [Fact]
    public async Task CreateSignalRPipeline_RetriesOnPerAttemptTimeout()
    {
        // Per-attempt timeout is 200ms; retryDelay shrunk to ~0 so the test exercises the retry
        // COUNT without waiting real exponential backoff (base 500ms) and jitter.
        // MaxRetryAttempts=3 → 4 total attempts when every attempt times out.
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(
            Log.Logger, TimeSpan.FromMilliseconds(200), outerTimeout: TimeSpan.FromSeconds(60),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async token =>
        {
            callCount++;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
        // MaxRetryAttempts=3 means 1 initial + 3 retries = 4 total attempts
        callCount.Should().Be(4);
    }

    [Fact]
    public void TruncateMessage_Null_ReturnsUnknown()
    {
        ResiliencePipelineFactory.TruncateMessage(null).Should().Be("unknown");
    }

    [Fact]
    public void TruncateMessage_ShortMessage_ReturnsSameMessage()
    {
        ResiliencePipelineFactory.TruncateMessage("short error").Should().Be("short error");
    }

    [Fact]
    public void TruncateMessage_Exactly200Chars_ReturnsSameMessage()
    {
        var message = new string('x', 200);
        ResiliencePipelineFactory.TruncateMessage(message).Should().Be(message);
    }

    [Fact]
    public void TruncateMessage_Over200Chars_TruncatesWithEllipsis()
    {
        var message = new string('x', 250);
        var result = ResiliencePipelineFactory.TruncateMessage(message);
        result.Should().HaveLength(201); // 200 chars + ellipsis
        result.Should().EndWith("…");
        result.Should().StartWith("xxxxx");
    }

    [Fact]
    public async Task HttpPipeline_OnRetry_AddsActivityEventWithExceptionMessage()
    {
        using var activity = new System.Diagnostics.Activity("test").Start();
        // retryDelay ~0 so the retries don't wait real backoff (base 1s → ~5s before this change).
        var pipeline = ResiliencePipelineFactory.CreateHttpPipeline(Log.Logger, TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await pipeline.ExecuteAsync(async _ =>
            {
                callCount++;
                throw new HttpRequestException("Connection refused");
            }, CancellationToken.None);
        });

        callCount.Should().BeGreaterThan(1); // At least one retry occurred
        var events = activity.Events.ToList();
        events.Should().NotBeEmpty();
        var retryEvent = events.First();
        retryEvent.Name.Should().Be("retry");
        var tags = retryEvent.Tags.ToDictionary(t => t.Key, t => t.Value);
        tags.Should().ContainKey("attempt");
        tags.Should().ContainKey("exception.type");
        tags["exception.type"].Should().Be("HttpRequestException");
        tags.Should().ContainKey("exception.message");
        tags["exception.message"].Should().Be("Connection refused");
    }

    [Fact]
    public async Task HttpPipeline_OnRetry_NoNullReferenceWhenNoActivity()
    {
        // Ensure Activity.Current is null
        System.Diagnostics.Activity.Current = null;
        // retryDelay ~0 so the retries don't wait real backoff (base 1s → ~5s before this change).
        var pipeline = ResiliencePipelineFactory.CreateHttpPipeline(Log.Logger, TimeSpan.FromMilliseconds(1));

        // Should not throw NullReferenceException
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await pipeline.ExecuteAsync(async _ =>
            {
                throw new HttpRequestException("test");
            }, CancellationToken.None);
        });
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_OuterTimeoutCancelsRateLimitWait()
    {
        // Arrange: create pipeline with a short outer timeout (1s) to verify it fires during rate-limit delay
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(1));

        // Act: simulate a rate-limit exception that tells us to wait 60s (exceeds outer timeout)
        var act = () => pipeline.ExecuteAsync(async token =>
        {
            var response = CreateRateLimitResponse(DateTimeOffset.UtcNow.AddMinutes(1));
            throw new Octokit.RateLimitExceededException(response);
        }, CancellationToken.None).AsTask();

        // Assert: outer timeout fires during the rate-limit retry delay, producing TimeoutRejectedException
        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_PerAttemptTimeoutStillApplies()
    {
        // Arrange: outer timeout is generous (30s), per-attempt timeout is short (200ms), and
        // retryDelay is ~0 so the retries between the 4 timing-out attempts don't wait real backoff
        // (base 1s → ~7s before this change). The test only asserts the per-attempt timeout fires.
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger,
            outerTimeout: TimeSpan.FromSeconds(30),
            perAttemptTimeout: TimeSpan.FromMilliseconds(200),
            retryDelay: TimeSpan.FromMilliseconds(1));

        // Act: each attempt hangs indefinitely — per-attempt timeout should fire
        var act = () => pipeline.ExecuteAsync(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, CancellationToken.None).AsTask();

        // Assert: inner per-attempt timeout fires
        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_RetriesOnPerAttemptTimeout()
    {
        // Arrange: short per-attempt timeout (200ms), very generous outer timeout (60s) to allow all retries
        // to complete even with exponential backoff (base 1s) and jitter.
        // MaxRetryAttempts=3 → 4 total attempts. Delegate hangs on first 3 attempts, succeeds on 4th.
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger,
            outerTimeout: TimeSpan.FromSeconds(60),
            perAttemptTimeout: TimeSpan.FromMilliseconds(200),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        // Act: first 3 calls hang (triggering per-attempt timeout), 4th succeeds immediately
        await pipeline.ExecuteAsync(async token =>
        {
            callCount++;
            if (callCount <= 3)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, CancellationToken.None);

        // Assert: retried 3 times on timeout, succeeded on the 4th attempt
        callCount.Should().Be(4);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_OuterTimeoutCapsRetriesOnPerAttemptTimeout()
    {
        // Arrange: pipeline with generous per-attempt timeout; we cancel externally after 2 calls
        // to simulate the outer timeout cutting off the retry sequence.
        // This is non-timing-sensitive: cancellation is triggered by call count, not wall-clock time.
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger,
            outerTimeout: TimeSpan.FromSeconds(60),   // generous — won't fire on its own
            perAttemptTimeout: TimeSpan.FromMilliseconds(200),  // short enough for test speed
            retryDelay: TimeSpan.Zero);

        var callCount = 0;
        using var cts = new CancellationTokenSource();

        // Act: each attempt hangs on per-attempt timeout; after 2 calls, we cancel the outer token.
        // Polly propagates the cancellation, stopping further retries — equivalent to outer timeout firing.
        var act = () => pipeline.ExecuteAsync(async token =>
        {
            var current = Interlocked.Increment(ref callCount);
            if (current >= 2)
                cts.Cancel(); // Cancel after 2nd call — outer cap fires before all 4 complete
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, cts.Token).AsTask();

        // Assert: outer cancellation stops execution before all 4 retries complete
        await act.Should().ThrowAsync<Exception>(); // OperationCanceledException or TimeoutRejectedException
        callCount.Should().BeGreaterThan(0);
        callCount.Should().BeLessThan(4);
    }

    [Fact]
    public async Task CreateGitNetworkPipeline_RetriesTransientGitException()
    {
        // Arrange: pipeline with generous timeout (10s) to allow retries
        var pipeline = ResiliencePipelineFactory.CreateGitNetworkPipeline(Log.Logger, TimeSpan.FromSeconds(10));
        var callCount = 0;

        // Act: first two calls throw transient error, third succeeds
        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount <= 2)
                throw new LibGit2SharpException("connection timed out");
            await Task.CompletedTask;
        }, CancellationToken.None);

        // Assert: retried twice then succeeded on third attempt (MaxRetryAttempts=2 means 3 total attempts)
        callCount.Should().Be(3);
    }

    [Fact]
    public async Task CreateGitNetworkPipeline_DoesNotRetryNonTransientGitException()
    {
        // Arrange
        var pipeline = ResiliencePipelineFactory.CreateGitNetworkPipeline(Log.Logger, TimeSpan.FromSeconds(10));
        var callCount = 0;

        // Act: throw a non-transient error (branch protection — never retryable)
        var act = () => pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            throw new LibGit2SharpException("protected branch hook declined");
        }, CancellationToken.None).AsTask();

        // Assert: not retried — only 1 call
        await act.Should().ThrowAsync<LibGit2SharpException>();
        callCount.Should().Be(1);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_RetriesAuthorizationException()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5));
        var callCount = 0;

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount <= 2)
                throw new Octokit.AuthorizationException(CreateMockResponse(System.Net.HttpStatusCode.Unauthorized));
            await Task.CompletedTask;
        }, CancellationToken.None);

        callCount.Should().Be(3);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_Retries5xxServerError()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5));
        var callCount = 0;

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount <= 2)
                throw new ApiException("Internal Server Error", System.Net.HttpStatusCode.InternalServerError);
            await Task.CompletedTask;
        }, CancellationToken.None);

        callCount.Should().Be(3);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_DoesNotRetryForbiddenException()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            throw new ForbiddenException(CreateMockResponse(HttpStatusCode.Forbidden));
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<ForbiddenException>();
        callCount.Should().Be(1);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_RetriesSecondaryRateLimit()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
            {
                throw new SecondaryRateLimitExceededException(CreateMockResponse(
                    HttpStatusCode.Forbidden, new Dictionary<string, string> { { "Retry-After", "0" } }));
            }

            await Task.CompletedTask;
        }, CancellationToken.None);

        callCount.Should().Be(2);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_RetriesTooManyRequests()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
            {
                throw new ApiException(CreateMockResponse(
                    HttpStatusCode.TooManyRequests, new Dictionary<string, string> { { "Retry-After", "0" } }));
            }

            await Task.CompletedTask;
        }, CancellationToken.None);

        callCount.Should().Be(2);
    }

    [Theory]
    [InlineData("Retry-After", "5000000")]
    [InlineData("X-RateLimit-Reset", "253402300799")]
    public async Task CreateGitHubApiPipeline_ExtremeRateLimitHeader_FallsBackToDefaultBackoff(
        string headerName, string headerValue)
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var headers = new Dictionary<string, string> { { headerName, headerValue } };
        if (headerName.StartsWith("X-RateLimit", StringComparison.Ordinal))
            headers["X-RateLimit-Remaining"] = "0";
        var exception = new ApiException(CreateMockResponse(HttpStatusCode.TooManyRequests, headers));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            throw exception;
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<ApiException>();
        callCount.Should().Be(4);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_RetryAfterTakesPrecedenceOverResetHeader()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(2), perAttemptTimeout: TimeSpan.FromSeconds(1),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var headers = new Dictionary<string, string>
        {
            { "Retry-After", "0" },
            { "X-RateLimit-Remaining", "0" },
            { "X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString() }
        };
        var exception = new ApiException(CreateMockResponse(HttpStatusCode.TooManyRequests, headers));
        var callCount = 0;

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
                throw exception;
            await Task.CompletedTask;
        }, CancellationToken.None);

        callCount.Should().Be(2);
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_TooManyRequestsWithoutResponse_FallsBackToDefaultBackoff()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(30), perAttemptTimeout: TimeSpan.FromSeconds(5),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            throw new ApiException("Too Many Requests", (HttpStatusCode)429);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<ApiException>();
        callCount.Should().Be(4); // 1 initial + 3 retries, and no NullReferenceException in delay generator
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_OuterTimeoutCancelsSecondaryRateLimitRetryAfterWait()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(1));
        var exception = new SecondaryRateLimitExceededException(CreateMockResponse(
            HttpStatusCode.Forbidden, new Dictionary<string, string> { { "Retry-After", "60" } }));

        var act = () => pipeline.ExecuteAsync(async _ => { throw exception; }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_OuterTimeoutCancelsTooManyRequestsRetryAfterWait()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(1));
        var exception = new ApiException(CreateMockResponse(
            HttpStatusCode.TooManyRequests, new Dictionary<string, string> { { "Retry-After", "60" } }));

        var act = () => pipeline.ExecuteAsync(async _ => { throw exception; }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateGitHubApiPipeline_OuterTimeoutCancelsTooManyRequestsResetWait()
    {
        var reset = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString();
        var headers = new Dictionary<string, string>
        {
            { "X-RateLimit-Remaining", "0" },
            { "X-RateLimit-Reset", reset }
        };
        var exception = new ApiException(CreateMockResponse(HttpStatusCode.TooManyRequests, headers));
        var pipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(
            Log.Logger, outerTimeout: TimeSpan.FromSeconds(1));

        var act = () => pipeline.ExecuteAsync(async _ => { throw exception; }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<TimeoutRejectedException>();
    }

    [Fact]
    public async Task CreateGitHubActionsLogsPipeline_RetriesSecondaryRateLimitWithoutHonouringRetryAfter()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubActionsLogsPipeline(Log.Logger);
        var headers = new Dictionary<string, string> { { "Retry-After", "3600" } };
        var exception = new SecondaryRateLimitExceededException(
            CreateMockResponse(HttpStatusCode.Forbidden, headers));
        var callCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
                throw exception;
            await Task.CompletedTask;
        }, cts.Token);

        callCount.Should().Be(2, "the Actions logs pipeline keeps its default delays and ignores Retry-After");
    }

    [Fact]
    public async Task CreateGitHubActionsLogsPipeline_RetriesTooManyRequestsWithoutHonouringResetHeaders()
    {
        var pipeline = ResiliencePipelineFactory.CreateGitHubActionsLogsPipeline(Log.Logger);
        var headers = new Dictionary<string, string>
        {
            { "X-RateLimit-Remaining", "0" },
            { "X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString() }
        };
        var exception = new ApiException(CreateMockResponse(HttpStatusCode.TooManyRequests, headers));
        var callCount = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount == 1)
                throw exception;
            await Task.CompletedTask;
        }, cts.Token);

        callCount.Should().Be(2, "the Actions logs pipeline keeps its default delays and ignores rate-limit headers");
    }

    private static ApiException CreateApiExceptionWithHeaders(params (string Key, string Value)[] headers)
    {
        var dictionary = headers.ToDictionary(
            header => header.Key,
            header => header.Value,
            StringComparer.OrdinalIgnoreCase);
        return new ApiException(CreateMockResponse(HttpStatusCode.Forbidden, dictionary));
    }

    private static Octokit.IResponse CreateMockResponse(
        System.Net.HttpStatusCode statusCode,
        Dictionary<string, string>? headers = null)
    {
        var mock = new Moq.Mock<Octokit.IResponse>();
        mock.Setup(r => r.StatusCode).Returns(statusCode);
        mock.Setup(r => r.Headers).Returns(headers ?? new Dictionary<string, string>());
        mock.Setup(r => r.Body).Returns("");
        mock.Setup(r => r.ContentType).Returns("application/json");
        return mock.Object;
    }

    private static Octokit.IResponse CreateRateLimitResponse(DateTimeOffset resetTime)
    {
        var rateLimit = new Octokit.RateLimit(5000, 0, resetTime.ToUnixTimeSeconds());
        var apiInfo = new Octokit.ApiInfo(
            new Dictionary<string, Uri>(), new List<string>(), new List<string>(),
            string.Empty, rateLimit);

        var mock = new Moq.Mock<Octokit.IResponse>();
        mock.Setup(r => r.StatusCode).Returns(System.Net.HttpStatusCode.Forbidden);
        mock.Setup(r => r.Headers).Returns(new Dictionary<string, string>());
        mock.Setup(r => r.Body).Returns("");
        mock.Setup(r => r.ContentType).Returns("application/json");
        mock.Setup(r => r.ApiInfo).Returns(apiInfo);
        return mock.Object;
    }

    // ── SignalR pipeline — HubException retry predicates ─────────────────

    [Theory]
    // Raw "Failed to ..." messages produced by ExecuteWithIssueProviderAsync.
    // After the fix in #3279, these messages reach the predicate unchanged because the four hub
    // methods (RequestGetIssue, RequestListOpenIssues, RequestListClosedIssues, RequestListComments)
    // now have catch (HubException) { throw; } that passes the exception through without re-wrapping.
    // Note: double-wrapped "Request{Name} failed …" cases are NOT listed here because the fix
    // prevents them from ever reaching the predicate; they belong in
    // CreateSignalRPipeline_DoesNotRetryReWrappedHubException below, which asserts they are
    // correctly rejected (i.e., the predicate does not match them even if they were to appear).
    [InlineData("Failed to get issue '42' for job abc-123: GitHub API 503")]
    [InlineData("Failed to list open issues for job abc-123: connection reset")]
    [InlineData("Failed to list closed issues for job abc-123: timeout")]
    [InlineData("Failed to list comments for issue '42' for job abc-123: rate limit")]
    [InlineData("Failed to create issue for job abc-123: upstream error")]
    public async Task CreateSignalRPipeline_RetriesProviderLevelHubException(string hubExceptionMessage)
    {
        // Arrange: provider-level failures are wrapped as HubException("Failed to ...") by
        // ExecuteWithIssueProviderAsync; they should be retried (transient upstream errors).
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(
            Log.Logger, TimeSpan.FromSeconds(10), outerTimeout: TimeSpan.FromSeconds(60),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        // Act: fail twice, succeed on third
        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount <= 2)
                throw new Microsoft.AspNetCore.SignalR.HubException(hubExceptionMessage);
            await Task.CompletedTask;
        }, CancellationToken.None);

        // Assert: retried and eventually succeeded
        callCount.Should().Be(3);
    }

    [Fact]
    public async Task CreateSignalRPipeline_DoesNotRetryIssueProviderConfigNotFound()
    {
        // "Issue provider config ... not found" is a permanent failure (config deleted or stale payload)
        // — not a transient error — so it should NOT be retried.
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(
            Log.Logger, TimeSpan.FromSeconds(10), outerTimeout: TimeSpan.FromSeconds(60),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            throw new Microsoft.AspNetCore.SignalR.HubException(
                "Issue provider config 'abc-123' not found for job xyz-456");
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>();
        callCount.Should().Be(1, "permanent config-not-found errors must not be retried");
    }

    [Theory]
    // Pre-fix double-wrapped format: the hub's outer catch re-wrapped ExecuteWithIssueProviderAsync's
    // "Failed to …" message with a "Request{Name} failed …" prefix. After the fix (#3279) these
    // messages no longer reach the predicate (catch (HubException) { throw; } passes them through
    // unchanged). These cases guard against two regressions:
    //   1. The fix is reverted AND the predicate is widened to match "Request{Name} failed" — this
    //      test would fail (callCount > 1) because the predicate would start matching.
    //   2. The predicate is widened independently of the hub fix — same failure mode.
    // Each InlineData entry covers one of the four affected hub methods, ensuring all four are
    // explicitly represented in the resilience suite.
    [InlineData("RequestGetIssue failed for job abc-123, identifier '42': Failed to get issue '42' for job abc-123: GitHub API 503")]
    [InlineData("RequestListOpenIssues failed for job abc-123 (page=1, pageSize=25): Failed to list open issues for job abc-123: connection reset")]
    [InlineData("RequestListClosedIssues failed for job abc-123 (page=1, pageSize=25): Failed to list closed issues for job abc-123: timeout")]
    [InlineData("RequestListComments failed for job abc-123, identifier '42': Failed to list comments for issue '42' for job abc-123: rate limit")]
    public async Task CreateSignalRPipeline_DoesNotRetryReWrappedHubException(string reWrappedMessage)
    {
        // Before the fix in issue #3279, the four hub methods (RequestGetIssue,
        // RequestListOpenIssues, RequestListClosedIssues, RequestListComments) re-wrapped
        // provider-level HubExceptions from ExecuteWithIssueProviderAsync with a
        // "Request{Name} failed …" prefix. Such messages do NOT start with "Failed to ",
        // so the retry predicate would not fire and the exception would propagate immediately
        // instead of being retried. This test documents that the predicate rejects the old
        // re-wrapped format, providing a canary: if the predicate is ever changed to match
        // "Request{Name} failed" messages, this test will catch the unintended widening.
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(
            Log.Logger, TimeSpan.FromSeconds(10), outerTimeout: TimeSpan.FromSeconds(60),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        var act = () => pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            throw new Microsoft.AspNetCore.SignalR.HubException(reWrappedMessage);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>();
        callCount.Should().Be(1, "re-wrapped 'Request{Name} failed' messages must not be retried — " +
            "if they reach the predicate it means the hub is re-wrapping again (regression of #3279)");
    }

    [Fact]
    public async Task CreateSignalRPipeline_RetriesNoActiveRunHubException()
    {
        // "No active run or work item found" is already retried (cross-replica state miss) —
        // verify it still works after the new predicates were added.
        var pipeline = ResiliencePipelineFactory.CreateSignalRPipeline(
            Log.Logger, TimeSpan.FromSeconds(10), outerTimeout: TimeSpan.FromSeconds(60),
            retryDelay: TimeSpan.FromMilliseconds(1));
        var callCount = 0;

        await pipeline.ExecuteAsync(async _ =>
        {
            callCount++;
            if (callCount <= 1)
                throw new Microsoft.AspNetCore.SignalR.HubException(
                    "No active run or work item found for job abc-123");
            await Task.CompletedTask;
        }, CancellationToken.None);

        callCount.Should().Be(2);
    }
}
