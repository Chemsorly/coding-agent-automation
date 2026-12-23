using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Telemetry;

namespace CodingAgent.Api.Notifications;

internal sealed record NotificationSendResult(string Outcome, int? StatusCode, int Attempts, string? Error);

internal sealed class NotificationSender
{
    public const int MaxAttempts = 4;                                       // 1 + 3 retries
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(30); // HttpClient backstop only
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DiscordGap = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan TeamsGap = TimeSpan.FromMilliseconds(250);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _time;
    private readonly Func<int, int, TimeSpan> _randomDelay;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _nextAllowed = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public NotificationSender(
        IHttpClientFactory httpClientFactory,
        TimeProvider time,
        Func<int, int, TimeSpan>? randomDelay = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(time);
        _httpClientFactory = httpClientFactory;
        _time = time;
        _randomDelay = randomDelay ?? ((minMs, maxMs) =>
            TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(minMs, maxMs + 1)));
    }

    public async Task<NotificationSendResult> SendAsync(
        string destinationKey, string type, string postUrl, string jsonBody, bool singleAttempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destinationKey);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(postUrl);
        ArgumentNullException.ThrowIfNull(jsonBody);

        var maxAttempts = singleAttempt ? 1 : MaxAttempts;
        var attempt = 1;
        while (true)
        {
            await WaitForGapAsync(destinationKey, type, ct);
            var attemptResult = await SendOnceAsync(postUrl, jsonBody, ct);
            if (FinalResult(attemptResult, attempt, maxAttempts) is { } final)
                return final;

            // Only a rate limit can name its own wait.
            await Task.Delay(attemptResult.RetryAfter ?? _randomDelay(1000, 5000), _time, ct);
            attempt++;
        }
    }

    /// <summary>The result that ends the delivery after this attempt; null when another attempt follows.</summary>
    private static NotificationSendResult? FinalResult(AttemptResult result, int attempt, int maxAttempts) =>
        result.Kind switch
        {
            SendKind.Success => new NotificationSendResult(NotificationOutcomes.Delivered, result.StatusCode, attempt, null),
            SendKind.Rejected => new NotificationSendResult(NotificationOutcomes.Rejected, result.StatusCode, attempt, result.Error),
            SendKind.RateLimited when result.RetryAfter > MaxRetryAfter => new NotificationSendResult(
                NotificationOutcomes.RateLimited, 429, attempt, $"rate limited, retry after {WholeSeconds(result.RetryAfter.Value)} s"),
            _ when attempt < maxAttempts => null,
            SendKind.RateLimited => new NotificationSendResult(NotificationOutcomes.RateLimited, 429, attempt, "rate limited"),
            _ => new NotificationSendResult(NotificationOutcomes.Failed, result.StatusCode, attempt, result.Error),
        };

    private static string WholeSeconds(TimeSpan wait) =>
        Math.Ceiling(wait.TotalSeconds).ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    private async Task WaitForGapAsync(string destinationKey, string type, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(destinationKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var gap = type == NotificationTargets.Discord ? DiscordGap : TeamsGap;
            var now = _time.GetUtcNow();
            if (_nextAllowed.TryGetValue(destinationKey, out var nextAllowed) && nextAllowed > now)
                await Task.Delay(nextAllowed - now, _time, ct);
            _nextAllowed[destinationKey] = _time.GetUtcNow() + gap;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AttemptResult> SendOnceAsync(string postUrl, string jsonBody, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, postUrl)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
        };
        request.Options.Set(NotificationHttp.Marker, true);
        try
        {
            using var client = _httpClientFactory.CreateClient(ApiNotificationServiceExtensions.HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var code = (int)response.StatusCode;
            if (code is >= 200 and <= 299)
                return AttemptResult.Success(code);

            var body = await ReadBodyAsync(response, linked.Token);
            if (code == 429)
                return AttemptResult.RateLimited(429, ParseRetryAfter(response, body));
            if (code >= 500)
                return AttemptResult.Retryable(code, "server error");
            return AttemptResult.Rejected(code, ErrorText(body));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AttemptResult.Retryable(null, "timed out after 10 s");
        }
        catch (HttpRequestException ex)
        {
            return AttemptResult.Retryable(null, $"connection failed ({ex.HttpRequestError})");
        }
        catch (IOException ex)
        {
            return AttemptResult.Retryable(null, $"connection failed ({ex.GetType().Name})");
        }
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content is null)
            return "";
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new char[4096];
        var read = await reader.ReadBlockAsync(buffer.AsMemory(0, buffer.Length), ct);
        return new string(buffer, 0, read);
    }

    private TimeSpan? ParseRetryAfter(HttpResponseMessage response, string body)
    {
        if (TryParseJson(body, out var root)
            && root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("retry_after", out var retryAfterElement)
            && retryAfterElement.ValueKind == JsonValueKind.Number
            && retryAfterElement.TryGetDouble(out var seconds)
            && double.IsFinite(seconds))
            return TimeSpan.FromSeconds(Math.Max(0, seconds));

        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
            return delta;
        if (header?.Date is { } date)
        {
            var wait = date - _time.GetUtcNow();
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
        return null;
    }

    private static string ErrorText(string body)
    {
        if (!TryParseJson(body, out var root) || root.ValueKind != JsonValueKind.Object)
            return "rejected";

        var hasCode = root.TryGetProperty("code", out var codeElement)
            && codeElement.ValueKind != JsonValueKind.Undefined
            && codeElement.ValueKind != JsonValueKind.Null;
        if (hasCode && codeElement.ValueKind == JsonValueKind.Number
            && codeElement.TryGetInt32(out var discordCode) && discordCode == 10015)
            return "webhook deleted";

        if (!root.TryGetProperty("message", out var messageElement) || messageElement.ValueKind != JsonValueKind.String)
            return "rejected";

        var message = messageElement.GetString() ?? "";
        if (hasCode)
        {
            var codeText = codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString() ?? ""
                : codeElement.GetRawText();
            message += $" (code {codeText})";
        }
        if (message.Contains("://", StringComparison.Ordinal)
            || message.Contains(":\\/\\/", StringComparison.Ordinal))
            return "rejected";
        return NotificationTemplateRenderer.Cut(message, 200);
    }

    private static bool TryParseJson(string body, out JsonElement root)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            root = default;
            return false;
        }
    }

    private enum SendKind { Success, Rejected, RateLimited, Retryable }

    private sealed record AttemptResult(SendKind Kind, int? StatusCode, TimeSpan? RetryAfter, string? Error)
    {
        public static AttemptResult Success(int code) => new(SendKind.Success, code, null, null);
        public static AttemptResult Rejected(int code, string error) => new(SendKind.Rejected, code, null, error);
        public static AttemptResult RateLimited(int code, TimeSpan? retryAfter) => new(SendKind.RateLimited, code, retryAfter, null);
        public static AttemptResult Retryable(int? code, string error) => new(SendKind.Retryable, code, null, error);
    }
}
