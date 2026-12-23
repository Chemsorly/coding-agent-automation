using System.Globalization;
using System.Text.Json;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using KiroCliLib.Core;

namespace CodingAgent.Agent.ClaudeCode;

/// <summary>Usage of one model as a Claude Code <c>result</c> event reports it: the session's running total.</summary>
internal sealed record ClaudeModelTotals
{
    public long InputTokens { get; init; }

    /// <summary>Output tokens, excluding <see cref="ThinkingTokens"/>.</summary>
    public long OutputTokens { get; init; }

    public long ThinkingTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public int WebSearchRequests { get; init; }
    public decimal? CostUsd { get; init; }
}

/// <summary>
/// The usage figures of a Claude Code <c>result</c> event: the session's running total. A resumed call
/// (<c>claude -p --resume</c>) reports the earlier calls' usage too; <c>ClaudeCodeAgentProvider</c>
/// subtracts the session's previous totals.
/// </summary>
internal sealed record ClaudeUsageTotals
{
    public long InputTokens { get; init; }

    /// <summary>Output tokens, excluding <see cref="ThinkingTokens"/>.</summary>
    public long OutputTokens { get; init; }

    public long ThinkingTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public int WebSearchRequests { get; init; }
    public decimal? CostUsd { get; init; }
    public int Turns { get; init; }
    public long ApiDurationMs { get; init; }

    /// <summary>Context window of the main model in tokens (<c>modelUsage[model].contextWindow</c>), or null when not reported.</summary>
    public long? ContextWindowTokens { get; init; }

    public IReadOnlyDictionary<string, ClaudeModelTotals> Models { get; init; } = new Dictionary<string, ClaudeModelTotals>();
}

/// <summary>
/// What the stream of one Claude Code invocation told us. Written by <see cref="ClaudeStreamJsonParser"/>
/// on the process's stdout callback; read after the process exits, except <see cref="TurnInProgress"/>
/// and <see cref="ResultCount"/>, which the provider reads while the CLI runs.
/// </summary>
internal sealed class ClaudeStreamState
{
    /// <summary>Rate-limit window the CLI reports for extra usage beyond the subscription.</summary>
    internal const string OverageWindow = "overage";

    private volatile bool _turnInProgress;
    private int _resultCount;
    private long _lastResultTicks;

    public string? SessionId { get; set; }
    public string? Model { get; set; }
    public bool ResultSeen { get; set; }

    /// <summary>
    /// True from a turn's first event until its <c>result</c>. A <c>claude -p</c> run can start another
    /// turn after its result, e.g. when a background command it started finishes.
    /// </summary>
    public bool TurnInProgress
    {
        get => _turnInProgress;
        set => _turnInProgress = value;
    }

    /// <summary>How many <c>result</c> events the stream has carried.</summary>
    public int ResultCount => Volatile.Read(ref _resultCount);

    /// <summary>Time since the last <c>result</c> event; meaningful once <see cref="ResultCount"/> is above zero.</summary>
    public TimeSpan SinceLastResult =>
        DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastResultTicks), DateTimeKind.Utc);

    /// <summary>Records a result; called before the turn is marked finished, so a reader never sees a stale time.</summary>
    internal void CountResult()
    {
        Interlocked.Exchange(ref _lastResultTicks, DateTime.UtcNow.Ticks);
        Interlocked.Increment(ref _resultCount);
    }
    public bool ResultIsError { get; set; }
    public string? ResultSubtype { get; set; }
    public string? ResultText { get; set; }
    public int? ApiErrorStatus { get; set; }

    /// <summary>Last error category the CLI reported (assistant <c>error</c> or <c>api_retry</c> <c>error</c>).</summary>
    public string? LastErrorCategory { get; set; }

    /// <summary>HTTP status of the last failed API attempt (<c>api_retry</c> <c>error_status</c>).</summary>
    public int? LastErrorStatus { get; set; }

    public ClaudeUsageTotals? Totals { get; set; }

    /// <summary>
    /// Largest context the main conversation sent in one model call: input + cache read + cache write
    /// tokens of an assistant message. Null until an assistant message reports usage.
    /// </summary>
    public long? PeakContextTokens { get; set; }

    /// <summary>Context of the main conversation's first model call; null until one reports usage.</summary>
    public long? StartContextTokens { get; set; }

    /// <summary>Context of the main conversation's latest model call; null until one reports usage.</summary>
    public long? EndContextTokens { get; set; }

    /// <summary>Latest rate-limit reading per window.</summary>
    public Dictionary<string, AgentRateLimitObservation> RateLimits { get; } = new(StringComparer.Ordinal);

    /// <summary>Counts the rate-limit events that updated <see cref="RateLimits"/>, so a caller can tell a new one.</summary>
    public int RateLimitVersion { get; set; }

    /// <summary>Counted MCP and web tool calls by <c>server/tool</c>.</summary>
    public Dictionary<string, McpCallCounts> ToolCalls { get; } = new(StringComparer.Ordinal);

    /// <summary>The <c>server/tool</c> key of every counted <c>tool_use</c>, by its id, to attribute its result.</summary>
    public Dictionary<string, string> CountedToolUseIds { get; } = new(StringComparer.Ordinal);

    /// <summary>MCP servers the <c>init</c> event reported as unusable, with a <see cref="McpServerStatuses"/> value.</summary>
    public Dictionary<string, string> UnavailableMcpServers { get; } = new(StringComparer.Ordinal);

    /// <summary>Failed counted calls in order, for logging after the run.</summary>
    public List<(string Key, McpFailureCategory Category, string Error)> ToolFailures { get; } = [];

    /// <summary>Spec 056: a rate-limit event reported <c>errorCode</c> <c>credits_required</c>.</summary>
    public bool CreditsRequired { get; set; }

    /// <summary>The reset time of the rate-limit event that reported <see cref="CreditsRequired"/>.</summary>
    public DateTimeOffset? CreditsRequiredResetsAt { get; set; }

    /// <summary>The text of the main conversation's message that carried <see cref="LastErrorCategory"/>.</summary>
    public string? LastErrorText { get; set; }

    /// <summary>The message of an error <c>result</c> (its <c>result</c> text or its <c>errors</c>).</summary>
    public string? ResultErrorText { get; set; }

    // Spec 056 req 5.3: error texts that mean the quota or the credit is used up.
    private static readonly string[] QuotaPhrases =
        ["credit balance is too low", "spend limit", "enforced_spend_limit_reached", "usage_limit_reached"];

    /// <summary>Classifies a failed invocation as a provider-side error, from what the stream reported.</summary>
    public AgentErrorCategory ClassifyFailure()
    {
        // Spec 056 req 5.3: these mean every further call fails until a reset or a top-up.
        if (IsQuotaExhausted())
            return AgentErrorCategory.ProviderQuotaExhausted;

        var status = ApiErrorStatus ?? LastErrorStatus;

        if (LastErrorCategory is "authentication_failed" or "oauth_org_not_allowed" or "account_on_hold"
            || status is 401 or 403)
            return AgentErrorCategory.PermanentAuthFailure;

        if (LastErrorCategory is "rate_limit" || status is 429)
            return AgentErrorCategory.ProviderRateLimit;

        if (LastErrorCategory is "overloaded" or "server_error" || status is 500 or 502 or 503 or 529)
            return AgentErrorCategory.ProviderOverload;

        return AgentErrorCategory.None;
    }

    /// <summary>
    /// Spec 056 DD13: what the agent reports for a <see cref="AgentErrorCategory.ProviderQuotaExhausted"/> or
    /// <see cref="AgentErrorCategory.PermanentAuthFailure"/> invocation: the reset time if the stream gave one and the
    /// provider's text (unmasked; the recording decorator masks and cuts it). Null for any other category.
    /// </summary>
    public AgentProviderFailure? ProviderFailure(AgentErrorCategory category) => category switch
    {
        AgentErrorCategory.ProviderQuotaExhausted =>
            new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, QuotaResetsAt(), FailureDetail()),
        AgentErrorCategory.PermanentAuthFailure =>
            new AgentProviderFailure(AgentProviderFailure.AuthFailed, null, FailureDetail()),
        _ => null,
    };

    private bool IsQuotaExhausted() =>
        LastErrorCategory is "billing_error" or "usage_limit_reached"
        || CreditsRequired
        || RejectedWindow() is not null
        || HasQuotaPhrase(ResultErrorText)
        || HasQuotaPhrase(LastErrorText);

    /// <summary>
    /// A subscription window the CLI reported as rejected. The overage window reads "rejected" on any account without
    /// extra usage, even while the subscription window allows requests, so it never counts.
    /// </summary>
    private AgentRateLimitObservation? RejectedWindow() =>
        RateLimits.Values.FirstOrDefault(r => r.Window != OverageWindow && r.Status == "rejected");

    private DateTimeOffset? QuotaResetsAt() =>
        RejectedWindow()?.ResetsAt
        ?? CreditsRequiredResetsAt
        ?? ClaudeQuotaText.RegainAccessOn(ResultErrorText)
        ?? ClaudeQuotaText.RegainAccessOn(LastErrorText);

    private string FailureDetail()
    {
        if (!string.IsNullOrWhiteSpace(ResultErrorText))
            return ResultErrorText;
        if (!string.IsNullOrWhiteSpace(LastErrorText))
            return LastErrorText;
        if (RejectedWindow() is { } window)
            return $"Claude {window.Window} usage limit reached";
        var status = ApiErrorStatus ?? LastErrorStatus;
        return $"Claude Code: {LastErrorCategory ?? (CreditsRequired ? "credits_required" : "error")}"
            + (status is null ? "" : $" (HTTP {status})");
    }

    private static bool HasQuotaPhrase(string? text) =>
        text is not null && QuotaPhrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Spec 056 req 5.3: reading a reset date from a Claude billing message.</summary>
internal static partial class ClaudeQuotaText
{
    /// <summary>
    /// The date of "… regain access on &lt;date&gt;" in <paramref name="text"/>, read as UTC when it names no offset;
    /// null when the text has none or the date cannot be read.
    /// </summary>
    public static DateTimeOffset? RegainAccessOn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var match = RegainAccessRegex().Match(text);
        if (!match.Success)
            return null;
        var value = match.Groups["date"].Value.Trim().TrimEnd('.', ',', ';')
            .Replace(" at ", " ", StringComparison.OrdinalIgnoreCase);
        if (value.EndsWith(" UTC", StringComparison.OrdinalIgnoreCase) || value.EndsWith(" GMT", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var parsed)
            ? parsed
            : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"regain access on (?<date>[^\r\n]+?)(?:\.\s|\.$|$|\r|\n)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial System.Text.RegularExpressions.Regex RegainAccessRegex();
}

/// <summary>
/// Parses the newline-delimited JSON the Claude Code CLI prints with
/// <c>-p --output-format stream-json --verbose</c>, and turns it into readable output lines.
/// Event shapes: https://code.claude.com/docs/en/headless and the Agent SDK message reference.
/// </summary>
internal static class ClaudeStreamJsonParser
{
    private const int MaxSummaryLength = 200;
    private const string ProviderTag = "claude";
    private const string ContentProperty = "content";
    private const long MaxUnixSeconds = 253_402_300_799;          // 9999-12-31T23:59:59Z
    private const long MaxUnixMilliseconds = 253_402_300_799_999;

    /// <summary>
    /// Updates <paramref name="state"/> from one stdout line and returns the readable lines it
    /// produces: assistant text, one line per tool call, retries and rate-limit warnings.
    /// A line that is not JSON is returned unchanged (ANSI codes stripped).
    /// </summary>
    public static IReadOnlyList<string> ProcessLine(string line, ClaudeStreamState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(line))
            return [];

        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith('{'))
            return [AnsiStripper.Strip(line)];

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            return GetString(root, "type") switch
            {
                "system" => ProcessSystem(root, state),
                "assistant" => ProcessAssistant(root, state),
                "user" => ProcessUser(root, state),
                "result" => ProcessResult(root, state),
                "rate_limit_event" or "rate_limit" => ProcessRateLimit(root, state),
                _ => []
            };
        }
        catch (JsonException)
        {
            return [AnsiStripper.Strip(line)];
        }
    }

    private static IReadOnlyList<string> ProcessSystem(JsonElement root, ClaudeStreamState state)
    {
        switch (GetString(root, "subtype"))
        {
            case "init":
                ProcessInit(root, state);
                return [];

            case "api_retry":
                return ProcessApiRetry(root, state);

            default:
                return [];
        }
    }

    private static void ProcessInit(JsonElement root, ClaudeStreamState state)
    {
        state.TurnInProgress = true;
        state.SessionId = GetString(root, "session_id") ?? state.SessionId;
        state.Model = GetString(root, "model") ?? state.Model;
        if (root.TryGetProperty("mcp_servers", out var mcpServers) && mcpServers.ValueKind == JsonValueKind.Array)
            RecordUnavailableMcpServers(mcpServers, state);
    }

    private static void RecordUnavailableMcpServers(JsonElement mcpServers, ClaudeStreamState state)
    {
        foreach (var server in mcpServers.EnumerateArray())
        {
            var serverName = GetString(server, "name");
            var serverStatus = GetString(server, "status");
            if (serverName is null) continue;
            if (serverStatus == "failed")
                state.UnavailableMcpServers[serverName] = McpServerStatuses.Failed;
            else if (serverStatus == "needs-auth")
                state.UnavailableMcpServers[serverName] = McpServerStatuses.NeedsAuth;
        }
    }

    private static IReadOnlyList<string> ProcessApiRetry(JsonElement root, ClaudeStreamState state)
    {
        var error = GetString(root, "error");
        var status = GetInt(root, "error_status");
        state.LastErrorCategory = error ?? state.LastErrorCategory;
        state.LastErrorStatus = status ?? state.LastErrorStatus;
        var attempt = GetInt(root, "attempt");
        var maxRetries = GetInt(root, "max_retries");
        return [$"⚠ Claude API retry {attempt}/{maxRetries}: {error ?? "unknown"}{(status is null ? "" : $" (HTTP {status})")}"];
    }

    private static List<string> ProcessAssistant(JsonElement root, ClaudeStreamState state)
    {
        state.TurnInProgress = true;
        state.SessionId ??= GetString(root, "session_id");

        // Messages from subagents carry the ID of the tool call that started them.
        var isSubagent = GetString(root, "parent_tool_use_id") is not null;
        if (!isSubagent)
            TrackMainConversationError(root, state);

        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            return [];

        // Subagents run in their own context window; only the main conversation's counts.
        if (!isSubagent)
            TrackContextSize(message, state);

        if (!message.TryGetProperty(ContentProperty, out var content)
            || content.ValueKind != JsonValueKind.Array)
            return [];

        var indent = isSubagent ? "  " : "";
        var lines = new List<string>();
        AppendAssistantContentBlocks(lines, content, indent, state);

        return lines;
    }

    private static void AppendAssistantContentBlocks(
        List<string> lines, JsonElement content, string indent, ClaudeStreamState state)
    {
        foreach (var block in content.EnumerateArray())
        {
            switch (GetString(block, "type"))
            {
                case "text" when GetString(block, "text") is { } text:
                    AppendTextBlock(lines, text, indent);
                    break;

                case "tool_use":
                    AppendToolUseBlock(lines, block, indent, state);
                    break;
            }
        }
    }

    private static void AppendTextBlock(List<string> lines, string text, string indent) =>
        lines.AddRange(text.ReplaceLineEndings("\n").Split('\n').Select(l => indent + l));

    private static void AppendToolUseBlock(
        List<string> lines, JsonElement block, string indent, ClaudeStreamState state)
    {
        var name = GetString(block, "name") ?? "tool";
        var summary = block.TryGetProperty("input", out var input) ? SummarizeToolInput(name, input) : null;
        lines.Add(string.IsNullOrEmpty(summary) ? $"{indent}▶ {name}" : $"{indent}▶ {name}: {summary}");
        var key = ToolKey(name);
        if (key is not null)
        {
            state.ToolCalls[key] = state.ToolCalls.TryGetValue(key, out var existing)
                ? existing with { Calls = existing.Calls + 1 }
                : new McpCallCounts { Calls = 1 };
            if (GetString(block, "id") is { } toolUseId)
                state.CountedToolUseIds[toolUseId] = key;
        }
    }

    /// <summary>
    /// Records the context one model call sent: everything on the input side, cached or not.
    /// Every assistant event of one API message repeats that message's usage, so the maximum,
    /// the first and the last value are all unaffected by the repeats.
    /// </summary>
    private static void TrackContextSize(JsonElement message, ClaudeStreamState state)
    {
        if (!message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return;

        var context = GetLong(usage, "input_tokens")
            + GetLong(usage, "cache_read_input_tokens")
            + GetLong(usage, "cache_creation_input_tokens");
        if (context <= 0)
            return;

        state.StartContextTokens ??= context;
        state.EndContextTokens = context;
        if (context > (state.PeakContextTokens ?? 0))
            state.PeakContextTokens = context;
    }

    /// <summary>
    /// Only the main conversation's API errors describe the call; a main message without one means any
    /// earlier retried error was recovered from.
    /// </summary>
    private static void TrackMainConversationError(JsonElement root, ClaudeStreamState state)
    {
        if (GetString(root, "error") is { } error)
        {
            state.LastErrorCategory = error;
            state.LastErrorText = MessageText(root) ?? state.LastErrorText;
            return;
        }
        state.LastErrorCategory = null;
        state.LastErrorStatus = null;
        state.LastErrorText = null;
    }

    private static IReadOnlyList<string> ProcessResult(JsonElement root, ClaudeStreamState state)
    {
        state.ResultSeen = true;
        state.CountResult();
        state.TurnInProgress = false;
        state.SessionId = GetString(root, "session_id") ?? state.SessionId;
        state.ResultIsError = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
        state.ResultSubtype = GetString(root, "subtype");
        state.ResultText = GetString(root, "result");
        state.ApiErrorStatus = GetInt(root, "api_error_status") ?? state.ApiErrorStatus;
        state.Totals = ParseTotals(root, state.Model);

        if (!state.ResultIsError)
            return [];

        var message = state.ResultText;
        if (string.IsNullOrWhiteSpace(message)
            && root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            message = string.Join("; ", errors.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString()));
        state.ResultErrorText = string.IsNullOrWhiteSpace(message) ? null : message;

        return [$"✖ Claude Code failed ({state.ResultSubtype ?? "error"}): {message}"];
    }

    private static List<string> ProcessRateLimit(JsonElement root, ClaudeStreamState state)
    {
        if (!root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object)
            return [];

        var observedAt = DateTimeOffset.UtcNow;
        var lines = new List<string>();

        // Spec 056 req 5.3: credits_required means the extra-usage credit is used up, not a transient limit.
        if (GetString(info, "errorCode", "error_code") is "credits_required")
        {
            state.CreditsRequired = true;
            state.CreditsRequiredResetsAt = GetUnixTime(info, "resetsAt", "resets_at") ?? state.CreditsRequiredResetsAt;
        }

        // The CLI reports each window's use under unifiedWindows, e.g.
        // {"five_hour":{"utilization":0.73,"resetsAt":…},"seven_day":{…}}, not next to the status.
        var windows = info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object
            ? unified.EnumerateObject().Where(w => w.Value.ValueKind == JsonValueKind.Object).ToDictionary(w => w.Name, w => w.Value)
            : [];

        var status = GetString(info, "status");
        if (status is not null)
        {
            var window = GetString(info, "rateLimitType", "rate_limit_type") ?? "unknown";
            var reported = windows.GetValueOrDefault(window);
            var observation = new AgentRateLimitObservation
            {
                Provider = ProviderTag,
                Window = window,
                Status = status,
                Utilization = GetDouble(info, "utilization") ?? GetWindowUtilization(reported),
                ResetsAt = GetUnixTime(info, "resetsAt", "resets_at") ?? GetWindowResetsAt(reported),
                ObservedAt = observedAt
            };
            state.RateLimits[observation.Window] = observation;
            if (status != "allowed")
                lines.Add(FormatRateLimit(observation));

            // While requests are allowed no window is over its limit, so the others are allowed too.
            if (status == "allowed")
                RecordOtherAllowedWindows(windows, window, observedAt, state);
        }

        var overageStatus = GetString(info, "overageStatus", "overage_status");
        if (overageStatus is not null)
        {
            state.RateLimits[ClaudeStreamState.OverageWindow] = new AgentRateLimitObservation
            {
                Provider = ProviderTag,
                Window = ClaudeStreamState.OverageWindow,
                Status = overageStatus,
                ResetsAt = GetUnixTime(info, "overageResetsAt", "overage_resets_at"),
                ObservedAt = observedAt
            };
        }

        if (status is not null || overageStatus is not null)
            state.RateLimitVersion++;
        return lines;
    }

    private static void RecordOtherAllowedWindows(
        Dictionary<string, JsonElement> windows, string reportedWindow, DateTimeOffset observedAt, ClaudeStreamState state)
    {
        foreach (var (name, usage) in windows)
        {
            if (name == reportedWindow)
                continue;
            state.RateLimits[name] = new AgentRateLimitObservation
            {
                Provider = ProviderTag,
                Window = name,
                Status = "allowed",
                Utilization = GetWindowUtilization(usage),
                ResetsAt = GetWindowResetsAt(usage),
                ObservedAt = observedAt
            };
        }
    }

    private static double? GetWindowUtilization(JsonElement window) =>
        window.ValueKind == JsonValueKind.Object ? GetDouble(window, "utilization") : null;

    private static DateTimeOffset? GetWindowResetsAt(JsonElement window) =>
        window.ValueKind == JsonValueKind.Object ? GetUnixTime(window, "resetsAt", "resets_at") : null;

    private static string FormatRateLimit(AgentRateLimitObservation observation)
    {
        var used = observation.Utilization is { } u ? $", {u.ToString("P0", CultureInfo.InvariantCulture)} used" : "";
        var resets = observation.ResetsAt is { } r ? $", resets {r:u}" : "";
        return $"⚠ Claude subscription limit {observation.Window}: {observation.Status}{used}{resets}";
    }

    /// <summary>
    /// The main model's context window from <c>modelUsage</c>; without an <c>init</c> event naming the
    /// main model, the largest window reported. Null when none is reported.
    /// </summary>
    private static long? ReadContextWindow(JsonElement modelUsage, string? mainModel)
    {
        var windows = modelUsage.EnumerateObject()
            .Select(model => (model.Name, Window: GetLong(model.Value, "contextWindow", "context_window")))
            .Where(model => model.Window > 0)
            .ToList();

        if (mainModel is not null)
            return windows.Where(model => model.Name == mainModel).Select(model => (long?)model.Window).FirstOrDefault();

        return windows.Count > 0 ? windows.Max(model => model.Window) : null;
    }

    private static ClaudeUsageTotals ParseTotals(JsonElement result, string? mainModel)
    {
        var models = new Dictionary<string, ClaudeModelTotals>(StringComparer.Ordinal);
        long? contextWindow = null;
        if ((result.TryGetProperty("modelUsage", out var modelUsage) || result.TryGetProperty("model_usage", out modelUsage))
            && modelUsage.ValueKind == JsonValueKind.Object)
        {
            contextWindow = ReadContextWindow(modelUsage, mainModel);
            foreach (var model in modelUsage.EnumerateObject())
            {
                var m = model.Value;
                models[model.Name] = new ClaudeModelTotals
                {
                    InputTokens = GetLong(m, "inputTokens", "input_tokens"),
                    OutputTokens = GetLong(m, "outputTokens", "output_tokens"),
                    ThinkingTokens = GetLong(m, "thinkingTokens", "thinking_tokens"),
                    CacheReadTokens = GetLong(m, "cacheReadInputTokens", "cache_read_input_tokens"),
                    CacheWriteTokens = GetLong(m, "cacheCreationInputTokens", "cache_creation_input_tokens"),
                    WebSearchRequests = (int)GetLong(m, "webSearchRequests", "web_search_requests"),
                    CostUsd = GetDecimal(m, "costUSD", "cost_usd")
                };
            }
        }

        var totals = new ClaudeUsageTotals
        {
            CostUsd = GetDecimal(result, "total_cost_usd"),
            Turns = (int)GetLong(result, "num_turns"),
            ApiDurationMs = GetLong(result, "duration_api_ms"),
            ContextWindowTokens = contextWindow,
            Models = models
        };

        // modelUsage covers every model call (main loop, subagents, compaction); usage only the
        // main loop. Prefer the former and fall back to the latter on CLI versions without it, or
        // when modelUsage carries no token counts at all.
        var modelTokens = models.Values.Sum(m => m.InputTokens + m.OutputTokens + m.CacheReadTokens + m.CacheWriteTokens);
        if (modelTokens > 0)
        {
            return totals with
            {
                InputTokens = models.Values.Sum(m => m.InputTokens),
                OutputTokens = models.Values.Sum(m => m.OutputTokens),
                ThinkingTokens = models.Values.Sum(m => m.ThinkingTokens),
                CacheReadTokens = models.Values.Sum(m => m.CacheReadTokens),
                CacheWriteTokens = models.Values.Sum(m => m.CacheWriteTokens),
                WebSearchRequests = models.Values.Sum(m => m.WebSearchRequests)
            };
        }

        if (!result.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return totals;

        var webSearches = usage.TryGetProperty("server_tool_use", out var serverToolUse) && serverToolUse.ValueKind == JsonValueKind.Object
            ? (int)GetLong(serverToolUse, "web_search_requests")
            : 0;

        return totals with
        {
            InputTokens = GetLong(usage, "input_tokens"),
            OutputTokens = GetLong(usage, "output_tokens"),
            CacheReadTokens = GetLong(usage, "cache_read_input_tokens"),
            CacheWriteTokens = GetLong(usage, "cache_creation_input_tokens"),
            WebSearchRequests = webSearches
        };
    }

    /// <summary>
    /// Maps a tool name to its <c>server/tool</c> key for counting, or null when the tool is not counted.
    /// </summary>
    internal static string? ToolKey(string name)
    {
        if (name == "WebSearch") return McpToolKeys.WebSearch;
        if (name == "WebFetch") return McpToolKeys.WebFetch;
        if (name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var rest = name["mcp__".Length..];
            var sep = rest.IndexOf("__", StringComparison.Ordinal);
            if (sep < 0) return null;
            var server = rest[..sep];
            var tool = rest[(sep + 2)..];
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(tool)) return null;
            return McpToolKeys.Of(server, tool);
        }
        return null;
    }

    private static IReadOnlyList<string> ProcessUser(JsonElement root, ClaudeStreamState state)
    {
        if (!root.TryGetProperty("message", out var message)
            || !message.TryGetProperty(ContentProperty, out var content)
            || content.ValueKind != JsonValueKind.Array)
            return [];

        foreach (var block in content.EnumerateArray())
        {
            if (!TryGetFailedToolResult(block, state, out var key, out var errorText))
                continue;

            RecordToolFailure(state, key, errorText);
        }
        return [];
    }

    private static bool TryGetFailedToolResult(
        JsonElement block, ClaudeStreamState state, out string key, out string errorText)
    {
        key = string.Empty;
        errorText = string.Empty;

        if (GetString(block, "type") != "tool_result") return false;
        if (!block.TryGetProperty("is_error", out var isErr) || isErr.ValueKind != JsonValueKind.True) return false;
        var toolUseId = GetString(block, "tool_use_id");
        if (toolUseId is null || !state.CountedToolUseIds.TryGetValue(toolUseId, out var countedKey)) return false;

        key = countedKey;
        errorText = ExtractToolResultErrorText(block);
        return true;
    }

    private static string ExtractToolResultErrorText(JsonElement block)
    {
        if (!block.TryGetProperty(ContentProperty, out var c))
            return string.Empty;

        if (c.ValueKind == JsonValueKind.String)
            return c.GetString() ?? string.Empty;

        if (c.ValueKind == JsonValueKind.Array)
            return string.Join("\n", c.EnumerateArray()
                .Where(b => GetString(b, "type") == "text")
                .Select(b => GetString(b, "text") ?? string.Empty));

        return string.Empty;
    }

    private static void RecordToolFailure(ClaudeStreamState state, string key, string errorText)
    {
        var category = McpFailureClassifier.Classify(errorText);
        state.ToolCalls[key] = state.ToolCalls.TryGetValue(key, out var counts)
            ? IncrementFailure(counts, category)
            : IncrementFailure(new McpCallCounts(), category);
        state.ToolFailures.Add((key, category, errorText));
    }

    private static McpCallCounts IncrementFailure(McpCallCounts counts, McpFailureCategory category) =>
        category switch
        {
            McpFailureCategory.Connection => counts with { FailedConnection = counts.FailedConnection + 1 },
            McpFailureCategory.Auth => counts with { FailedAuth = counts.FailedAuth + 1 },
            McpFailureCategory.Unknown => counts with { FailedUnknown = counts.FailedUnknown + 1 },
            _ => counts with { FailedOther = counts.FailedOther + 1 }
        };

    /// <summary>Picks the most telling input field of a tool call for a one-line summary.</summary>
    internal static string? SummarizeToolInput(string toolName, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return null;

        // MCP tools: every scalar argument, so the line shows what the call looked up (e.g. issue_number=4477).
        if (toolName.StartsWith("mcp__", StringComparison.Ordinal))
            return ToolCallSummary.FormatArguments(input);

        string[] preferredKeys = toolName switch
        {
            "Bash" or "PowerShell" => ["command"],
            "Read" or "Write" or "Edit" or "MultiEdit" or "NotebookEdit" => ["file_path", "notebook_path"],
            "Grep" or "Glob" => ["pattern"],
            "WebFetch" => ["url"],
            "WebSearch" => ["query"],
            "Task" or "Agent" => ["description"],
            _ => []
        };

        var value = preferredKeys.Select(k => GetString(input, k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
            ?? input.EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.String)
                .Select(p => p.Value.GetString())
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        if (value is null)
            return null;

        var firstLine = value.ReplaceLineEndings("\n").Split('\n')[0].Trim();
        return firstLine.Length <= MaxSummaryLength ? firstLine : firstLine[..MaxSummaryLength] + "…";
    }

    /// <summary>The text blocks of an assistant event's message, joined; null when it has none.</summary>
    private static string? MessageText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty(ContentProperty, out var content) || content.ValueKind != JsonValueKind.Array)
            return null;
        var text = string.Join(" ", content.EnumerateArray()
            .Where(b => GetString(b, "type") == "text")
            .Select(b => GetString(b, "text"))
            .Where(t => !string.IsNullOrWhiteSpace(t)));
        return text.Length == 0 ? null : text;
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i)
            ? i
            : null;

    private static long GetLong(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number)
                return value.TryGetInt64(out var l) ? l : (long)value.GetDouble();
        }
        return 0;
    }

    private static double? GetDouble(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number)
                return value.GetDouble();
        }
        return null;
    }

    private static decimal? GetDecimal(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number)
                return value.TryGetDecimal(out var d) ? d : (decimal)value.GetDouble();
        }
        return null;
    }

    private static DateTimeOffset? GetUnixTime(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var timestamp) && timestamp > 0)
            {
                // Documented as Unix seconds; tolerate milliseconds rather than throw on them.
                return timestamp > MaxUnixSeconds
                    ? DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(timestamp, MaxUnixMilliseconds))
                    : DateTimeOffset.FromUnixTimeSeconds(timestamp);
            }
            if (value.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                return parsed;
        }
        return null;
    }
}
