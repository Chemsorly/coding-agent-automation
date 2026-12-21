using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AwesomeAssertions;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Api.IntegrationTests.Notifications;

public sealed class NotificationSenderTests
{
    private sealed record Harness(
        NotificationSender Sender,
        NotificationRequestLog Log,
        TimerTrackingTimeProvider Time,
        List<(int Min, int Max)> Delays);

    private static Harness CreateHarness()
    {
        var time = new TimerTrackingTimeProvider(new DateTimeOffset(2026, 12, 16, 13, 52, 0, TimeSpan.Zero));
        var log = new NotificationRequestLog(time);
        var delays = new List<(int Min, int Max)>();
        var sender = new NotificationSender(
            new SingleClientFactory(new RecordingNotificationHandler(log)),
            time,
            (min, max) =>
            {
                delays.Add((min, max));
                return TimeSpan.FromSeconds(1);
            });
        return new Harness(sender, log, time, delays);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body = "{}") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Task<NotificationSendResult> Send(
        Harness h, string? key = null, string? type = null, string? url = null, string json = "{}", bool singleAttempt = false)
    {
        var task = h.Sender.SendAsync(
            key ?? "global:ops",
            type ?? NotificationTargets.Discord,
            url ?? NotificationTestSupport.DiscordUrl,
            json,
            singleAttempt,
            CancellationToken.None);
        return FakeTimeDriver.RunAsync(h.Time, task);
    }

    [Fact]
    public async Task SendAsync_Discord200_DeliveredInOneAttempt_MarkedJsonPost()
    {
        var h = CreateHarness();
        const string json = "{\"hello\":\"world\"}";

        var result = await Send(h, json: json);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.StatusCode.Should().Be(200);
        result.Attempts.Should().Be(1);
        result.Error.Should().BeNull();
        var request = h.Log.Requests.Should().ContainSingle().Subject;
        request.Marked.Should().BeTrue();
        request.Method.Should().Be(HttpMethod.Post);
        request.Body.Should().Be(json);
        request.Uri.Should().Be(new Uri(NotificationTestSupport.DiscordUrl));
    }

    [Fact]
    public async Task SendAsync_Teams202_Delivered()
    {
        var h = CreateHarness();
        h.Log.Status = HttpStatusCode.Accepted;

        var result = await Send(h, type: NotificationTargets.Teams, url: NotificationTestSupport.TeamsUrl);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.StatusCode.Should().Be(202);
        result.Attempts.Should().Be(1);
        h.Log.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task SendAsync_ServerErrorThenOk_RetriesAfterRandomWait()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, call, _) => Task.FromResult(
            call == 1 ? Response(HttpStatusCode.InternalServerError) : Response(HttpStatusCode.OK));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Delays.Should().Equal((1000, 5000));
        h.Log.Requests.Should().HaveCount(2);
        h.Log.Requests[1].At.Should().BeOnOrAfter(h.Log.Requests[0].At + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task SendAsync_AlwaysServerError_FailsAfterFourAttempts()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(Response(HttpStatusCode.InternalServerError));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Failed);
        result.StatusCode.Should().Be(500);
        result.Attempts.Should().Be(4);
        result.Error.Should().Be("server error");
        h.Delays.Should().Equal((1000, 5000), (1000, 5000), (1000, 5000));
        h.Log.Requests.Should().HaveCount(4);
    }

    [Fact]
    public async Task SendAsync_Timeout_IsRetried()
    {
        var h = CreateHarness();
        h.Log.Responder = async (_, call, token) =>
        {
            if (call == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response(HttpStatusCode.OK);
        };

        var sending = h.Sender.SendAsync(
            "global:ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "{}", false, CancellationToken.None);
        h.Log.Requests.Should().ContainSingle("the first request hangs until its timeout");
        h.Time.AdvanceToNextTimer().Should().BeTrue("the request timeout is the only pending timer");
        var result = await FakeTimeDriver.RunAsync(h.Time, sending);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Log.Requests.Should().HaveCount(2);
        // 10 s request timeout + 1 s retry delay (CreateHarness)
        h.Log.Requests[1].At.Should().Be(h.Log.Requests[0].At + TimeSpan.FromSeconds(11));
    }

    [Fact]
    public async Task SendAsync_NetworkError_ErrorTextHasNoUrl()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connect failed for " + NotificationTestSupport.DiscordUrl));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Failed);
        result.Error.Should().NotBeNull();
        result.Error.Should().NotContain(NotificationTestSupport.DiscordToken);
        result.Error.Should().NotContain("discord.com");
    }

    [Fact]
    public async Task SendAsync_429WithRetryAfterHeader_WaitsThatLong()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, call, _) =>
        {
            if (call == 1)
            {
                var response = Response((HttpStatusCode)429);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return Task.FromResult(response);
            }
            return Task.FromResult(Response(HttpStatusCode.OK));
        };

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Delays.Should().BeEmpty();
        h.Log.Requests[1].At.Should().BeOnOrAfter(h.Log.Requests[0].At + TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SendAsync_429WithDiscordBodyRetryAfter_WaitsThatLong()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, call, _) => Task.FromResult(call == 1
            ? Response((HttpStatusCode)429, "{\"retry_after\": 1.5, \"global\": false, \"message\": \"You are being rate limited.\"}")
            : Response(HttpStatusCode.OK));

        var result = await Send(h, type: NotificationTargets.Teams, url: NotificationTestSupport.TeamsUrl);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Delays.Should().BeEmpty();
        h.Log.Requests[1].At.Should().BeOnOrAfter(h.Log.Requests[0].At + TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task SendAsync_429RetryAfterOver30Seconds_EndsRateLimitedWithoutRetry()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) =>
        {
            var response = Response((HttpStatusCode)429);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(31));
            return Task.FromResult(response);
        };

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.RateLimited);
        result.StatusCode.Should().Be(429);
        result.Attempts.Should().Be(1);
        result.Error.Should().Be("rate limited, retry after 31 s");
        h.Log.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task SendAsync_400_RejectedWithoutRetry()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(Response(HttpStatusCode.BadRequest));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Rejected);
        result.StatusCode.Should().Be(400);
        result.Attempts.Should().Be(1);
        result.Error.Should().Be("rejected");
        h.Log.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task SendAsync_Discord404UnknownWebhook_RejectedWebhookDeleted()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response(HttpStatusCode.NotFound, "{\"message\": \"Unknown Webhook\", \"code\": 10015}"));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Rejected);
        result.StatusCode.Should().Be(404);
        result.Attempts.Should().Be(1);
        result.Error.Should().Be("webhook deleted");
    }

    [Fact]
    public async Task SendAsync_Redirect_IsRejectedNotFollowed()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) =>
        {
            var response = Response(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://evil.example/redirect");
            return Task.FromResult(response);
        };

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Rejected);
        result.StatusCode.Should().Be(302);
        result.Attempts.Should().Be(1);
        h.Log.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task SendAsync_SingleAttempt_DoesNotRetry()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(Response(HttpStatusCode.InternalServerError));

        var result = await Send(h, singleAttempt: true);

        result.Outcome.Should().Be(NotificationOutcomes.Failed);
        result.Attempts.Should().Be(1);
        h.Log.Requests.Should().ContainSingle();
        h.Delays.Should().BeEmpty();
    }

    [Fact]
    public async Task SendAsync_SameDiscordDestination_KeepsTwoSecondGap()
    {
        var h = CreateHarness();
        await Send(h);
        await Send(h);

        h.Log.Requests.Should().HaveCount(2);
        h.Log.Requests[1].At.Should().Be(h.Log.Requests[0].At + TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SendAsync_SameTeamsDestination_KeepsQuarterSecondGap()
    {
        var h = CreateHarness();
        await Send(h, type: NotificationTargets.Teams, url: NotificationTestSupport.TeamsUrl);
        await Send(h, type: NotificationTargets.Teams, url: NotificationTestSupport.TeamsUrl);

        h.Log.Requests.Should().HaveCount(2);
        h.Log.Requests[1].At.Should().Be(h.Log.Requests[0].At + TimeSpan.FromMilliseconds(250));
    }

    [Fact]
    public async Task SendAsync_DifferentDestinations_HaveNoGap()
    {
        var h = CreateHarness();
        var first = h.Sender.SendAsync("global:one", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "{}", false, CancellationToken.None);
        var second = h.Sender.SendAsync("global:two", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "{}", false, CancellationToken.None);
        await FakeTimeDriver.RunAsync(h.Time, Task.WhenAll(first, second));

        h.Log.Requests.Should().HaveCount(2);
        var difference = (h.Log.Requests[1].At - h.Log.Requests[0].At).Duration();
        difference.Should().BeLessThan(NotificationSender.TeamsGap);
    }

    [Fact]
    public async Task SendAsync_429WithRetryAfterDate_WaitsUntilThatDate()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, call, _) =>
        {
            if (call == 1)
            {
                var response = Response((HttpStatusCode)429);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(
                    new DateTimeOffset(2026, 12, 16, 13, 52, 5, TimeSpan.Zero));
                return Task.FromResult(response);
            }
            return Task.FromResult(Response(HttpStatusCode.OK));
        };

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Delays.Should().BeEmpty();
        h.Log.Requests[1].At.Should().BeOnOrAfter(new DateTimeOffset(2026, 12, 16, 13, 52, 5, TimeSpan.Zero));
    }

    [Fact]
    public async Task SendAsync_429WithNonJsonBody_FallsBackToRandomDelay()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, call, _) => Task.FromResult(call == 1
            ? Response((HttpStatusCode)429, "not json")
            : Response(HttpStatusCode.OK));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Delays.Should().Equal((1000, 5000));
    }

    [Fact]
    public async Task SendAsync_400WithDiscordMessageAndCode_IncludesCodeAndCutsMessage()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response(HttpStatusCode.BadRequest, "{\"message\": \"Bad request\", \"code\": 50035}"));

        var result = await Send(h);

        result.Error.Should().Be("Bad request (code 50035)");
    }

    [Fact]
    public async Task SendAsync_400WithLongDiscordMessage_CutsTo200()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response(HttpStatusCode.BadRequest, "{\"message\": \"" + new string('x', 300) + "\"}"));

        var result = await Send(h);

        result.Error.Should().HaveLength(200);
        result.Error.Should().EndWith("…");
    }

    [Fact]
    public async Task SendAsync_400WithUrlInDiscordMessage_ReturnsRejectedWithoutLeakingUrl()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response(HttpStatusCode.BadRequest, "{\"message\": \"see https://evil.example/secret\", \"code\": 50035}"));

        var result = await Send(h);

        result.Error.Should().Be("rejected");
    }

    [Fact]
    public async Task SendAsync_CallerCancellation_Propagates()
    {
        var h = CreateHarness();
        h.Log.Responder = async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response(HttpStatusCode.OK);
        };
        using var cts = new CancellationTokenSource();
        var task = h.Sender.SendAsync(
            "global:ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "{}", false, cts.Token);

        cts.Cancel();

        var act = async () => await task;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SendAsync_429OnEveryAttempt_EndsRateLimitedAfterFourAttempts()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(Response((HttpStatusCode)429));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.RateLimited);
        result.StatusCode.Should().Be(429);
        result.Attempts.Should().Be(4);
        result.Error.Should().Be("rate limited");
        h.Log.Requests.Should().HaveCount(4);
        h.Delays.Should().HaveCount(3);
    }

    [Fact]
    public async Task SendAsync_400WithUrlInDiscordCode_ReturnsRejectedWithoutLeakingUrl()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response(HttpStatusCode.BadRequest, "{\"message\": \"Bad request\", \"code\": \"https://discord.com/api/webhooks/1/TOKEN\"}"));

        var result = await Send(h);

        result.Error.Should().Be("rejected");
    }

    [Fact]
    public async Task SendAsync_400WithEscapedUrlInDiscordCode_ReturnsRejectedWithoutLeakingUrl()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response(
                HttpStatusCode.BadRequest,
                "{\"message\": \"Bad request\", \"code\": \"https:\\/\\/discord.com\\/api\\/webhooks\\/1\\/TOKEN\"}"));

        var result = await Send(h);

        result.Error.Should().Be("rejected");
    }

    [Fact]
    public async Task SendAsync_429WithDiscordBodyRetryAfterOver30Seconds_ReportsCeilSecondsWithoutRetry()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, _, _) => Task.FromResult(
            Response((HttpStatusCode)429, "{\"retry_after\": 120.5, \"global\": false}"));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.RateLimited);
        result.StatusCode.Should().Be(429);
        result.Attempts.Should().Be(1);
        result.Error.Should().Be("rate limited, retry after 121 s");
        h.Log.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task SendAsync_IOExceptionWhileReadingBody_IsRetried()
    {
        var h = CreateHarness();
        h.Log.Responder = (_, call, _) => Task.FromResult(call == 1
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new ThrowingContent() }
            : Response(HttpStatusCode.OK));

        var result = await Send(h);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        result.Attempts.Should().Be(2);
        h.Log.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task SendAsync_SameDestinationConcurrentCalls_StillKeepsGap()
    {
        var h = CreateHarness();
        await Send(h);
        var first = h.Sender.SendAsync(
            "global:ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "{}", false, CancellationToken.None);
        var second = h.Sender.SendAsync(
            "global:ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "{}", false, CancellationToken.None);

        await FakeTimeDriver.RunAsync(h.Time, Task.WhenAll(first, second));

        h.Log.Requests.Should().HaveCount(3);
        h.Log.Requests[1].At.Should().BeOnOrAfter(new DateTimeOffset(2026, 12, 16, 13, 52, 2, TimeSpan.Zero));
        h.Log.Requests[2].At.Should().BeOnOrAfter(new DateTimeOffset(2026, 12, 16, 13, 52, 4, TimeSpan.Zero));
    }

    private sealed class ThrowingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new IOException("connection reset"));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
