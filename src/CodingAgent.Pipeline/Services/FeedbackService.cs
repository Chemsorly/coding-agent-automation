using System.Text.Json;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Parsers;
using Serilog;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Stateless service responsible for parsing agent responses into <see cref="RunFeedback"/> objects,
/// applying validation/truncation, and providing fallback records when parsing fails.
/// </summary>
public sealed class FeedbackService
{
    private readonly ILogger _logger;

    public FeedbackService(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Loads distinct harness and issue category labels from the most recent run summaries.
    /// Returns empty lists if the history service is not available or an error occurs.
    /// </summary>
    public async Task<(IReadOnlyList<string> HarnessCategories, IReadOnlyList<string> IssueCategories)> LoadPreviousCategoriesAsync(
        IPipelineRunHistoryService? historyService, CancellationToken ct = default)
    {
        if (historyService is null)
            return ([], []);

        try
        {
            var allSummaries = await historyService.GetRunHistoryAsync(ct).ConfigureAwait(false);
            var recentSummaries = allSummaries
                // TODO: Add a fallback to the obsolete StartedAt for legacy summaries where StartedAtOffset == default.
                .OrderByDescending(s => s.StartedAtOffset)
                .Take(FeedbackConstraints.MaxRecentRunsForCategories)
                .ToList();

            var harnessCategories = recentSummaries
                .Where(s => s.Feedback?.Harness.Category is not null)
                .Select(s => s.Feedback!.Harness.Category!)
                .Distinct()
                .ToList();

            var issueCategories = recentSummaries
                .Where(s => s.Feedback?.Issue?.Category is not null)
                .Select(s => s.Feedback!.Issue!.Category!)
                .Distinct()
                .ToList();

            return (harnessCategories, issueCategories);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to load previous feedback categories, using empty lists");
            return ([], []);
        }
    }

    /// <summary>
    /// Shared core implementation for collecting structured feedback from the agent.
    /// Executes the full collect-parse-fallback sequence:
    /// <see cref="LoadPreviousCategoriesAsync"/> → build prompt → agent <c>ExecuteAsync</c>
    /// with a timeout-linked CTS → <see cref="ParseFeedbackFromResponse"/> → assigns <c>run.Feedback</c>.
    /// On timeout (OCE where caller <paramref name="ct"/> is not cancelled) produces a fallback via
    /// <see cref="CreateFallbackFeedback"/> without propagating. On pipeline-level cancellation
    /// (OCE where <paramref name="ct"/> is cancelled) re-throws. On any other exception produces a
    /// fallback with the exception message.
    /// </summary>
    /// <remarks>
    /// The preamble output line ("📋 Collecting …") is caller-specific and is NOT emitted here —
    /// emit it at the call site before invoking this method.
    /// Real agent providers absorb their own timeouts via <c>TimeoutHelper.ExecuteWithTimeoutAsync</c>
    /// and return <c>AgentResult</c> rather than throwing. The
    /// <see cref="FeedbackCollectionRequest.FeedbackTimeoutSeconds"/> linked CTS is retained as
    /// defence in depth for providers that do not use that helper.
    /// </remarks>
    internal async Task CollectFeedbackCoreAsync(FeedbackCollectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = request.Run;
        var agentProvider = request.AgentProvider;
        var promptFactory = request.PromptFactory;
        var emitOutputLine = request.EmitOutputLine;
        var outcome = request.Outcome;
        var feedbackTimeoutSeconds = request.FeedbackTimeoutSeconds;
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(agentProvider);
        ArgumentNullException.ThrowIfNull(promptFactory);
        ArgumentNullException.ThrowIfNull(emitOutputLine);

        try
        {
            // The agent has no run history: the API sends the labels with the assignment.
            var categories = run.PreviousFeedbackCategories is { } labels
                ? (labels.Harness, labels.Issue)
                : await LoadPreviousCategoriesAsync(request.HistoryService, ct).ConfigureAwait(false);
            var feedbackPrompt = promptFactory(categories);

            // Create a timeout-linked CTS as defence in depth for providers that do not handle
            // timeouts internally (real providers use TimeoutHelper and return AgentResult).
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(feedbackTimeoutSeconds));

            // A provider rate limit or overload is sent again after TransientRetryDelay. The waits and the
            // attempts run on timeoutCts.Token, so the retries end with the feedback timeout.
            var agentResult = await ProviderBusyRetry.ExecuteAsync(
                (r, _, c) => agentProvider.ExecuteAsync(r, c, line => emitOutputLine(line)),
                new AgentRequest
                {
                    Prompt = feedbackPrompt,
                    WorkspacePath = run.WorkspacePath!,
                    Timeout = TimeSpan.FromSeconds(feedbackTimeoutSeconds),
                    UseResume = true
                },
                request.TransientRetryDelay,
                (result, consecutive, total) =>
                {
                    _logger.Warning(
                        "Pipeline {RunId} feedback: model provider busy ({ErrorCategory}), retry {Attempt}/{MaxRetries} in {DelaySeconds} s ({TotalRetries} in this call)",
                        run.RunId, result.ErrorCategory, consecutive, ProviderBusyRetry.MaxConsecutiveRetries, (int)request.TransientRetryDelay.TotalSeconds, total);
                    emitOutputLine(
                        $"⏳ Model provider busy ({result.ErrorCategory}), retrying in {(int)request.TransientRetryDelay.TotalSeconds} s ({consecutive}/{ProviderBusyRetry.MaxConsecutiveRetries})");
                },
                timeoutCts.Token);

            run.AccumulateTokenUsage(agentResult, phase: "feedback");

            var responseText = string.Join("\n", agentResult.OutputLines);
            run.Feedback = ParseFeedbackFromResponse(responseText, outcome, DateTime.UtcNow);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // Timeout on the feedback call itself — not a pipeline-level cancellation.
            // Guard checks the outer ct (not timeoutCts.Token) because when ct is cancelled,
            // timeoutCts.Token is also cancelled (it is a linked token).
            _logger.Warning(ex, "Pipeline {RunId} failure feedback collection timed out after {Timeout}s",
                run.RunId, feedbackTimeoutSeconds);
            run.Feedback = CreateFallbackFeedback(outcome, "Feedback collection timed out", DateTime.UtcNow);
        }
        catch (OperationCanceledException)
        {
            // Pipeline-level cancellation — re-throw to let the outer handler deal with it.
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Feedback collection failed");
            run.Feedback = CreateFallbackFeedback(outcome, $"Feedback collection failed: {ex.Message}", DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Parses a <see cref="RunFeedback"/> from the agent's response text.
    /// Extracts the first JSON block matching the feedback schema.
    /// Applies truncation to oversized fields and logs warnings.
    /// Returns a degraded <see cref="RunFeedback"/> if parsing fails entirely.
    /// </summary>
    public RunFeedback ParseFeedbackFromResponse(
        string responseText,
        FeedbackOutcome outcome,
        DateTime collectedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(responseText);

        var jsonBlock = JsonBlockExtractor.Extract(responseText, LooksLikeFeedbackJson);

        if (jsonBlock is null)
        {
            _logger.Warning("No JSON feedback block found in agent response ({Length} chars)", responseText.Length);
            return CreateFallbackForMissingJson(outcome, collectedAtUtc);
        }

        try
        {
            var feedback = DeserializeFeedback(jsonBlock, outcome, collectedAtUtc);
            return ApplyTruncation(feedback, outcome);
        }
        catch (JsonException ex)
        {
            _logger.Warning(ex, "Failed to deserialize feedback JSON, attempting partial parse. Raw JSON: {RawJson}", Truncate(jsonBlock, 1000));
            return AttemptPartialParse(jsonBlock, outcome, collectedAtUtc);
        }
    }

    /// <summary>
    /// Creates a fallback <see cref="RunFeedback"/> when the agent call fails or times out.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "Instance API: callers and tests use an instance")]
    public RunFeedback CreateFallbackFeedback(
        FeedbackOutcome outcome,
        string stuckReason,
        DateTime collectedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(stuckReason);

        return new RunFeedback
        {
            Outcome = outcome,
            CollectedAtUtc = collectedAtUtc,
            Harness = new HarnessFeedback
            {
                StuckReason = Truncate(stuckReason, FeedbackConstraints.MaxStringLength)
            },
            Issue = null
        };
    }

    private static bool LooksLikeFeedbackJson(string json)
    {
        // Quick heuristic: check if the JSON contains at least one field name from the schema
        return json.Contains("harness", StringComparison.OrdinalIgnoreCase)
            || json.Contains("issue", StringComparison.OrdinalIgnoreCase)
            || json.Contains("category", StringComparison.OrdinalIgnoreCase)
            || json.Contains("stuckReason", StringComparison.OrdinalIgnoreCase)
            || json.Contains("stuck_reason", StringComparison.OrdinalIgnoreCase)
            || json.Contains("missingContext", StringComparison.OrdinalIgnoreCase)
            || json.Contains("missing_context", StringComparison.OrdinalIgnoreCase)
            || json.Contains("suggestions", StringComparison.OrdinalIgnoreCase);
    }

    private static RunFeedback DeserializeFeedback(string json, FeedbackOutcome outcome, DateTime collectedAtUtc)
    {
        var dto = JsonSerializer.Deserialize<FeedbackDto>(json, PipelineJsonOptions.Lenient);

        if (dto is null)
        {
            throw new JsonException("Deserialized feedback DTO is null");
        }

        var harness = new HarnessFeedback
        {
            Category = dto.Harness?.Category,
            StuckReason = dto.Harness?.StuckReason,
            MissingContext = dto.Harness?.MissingContext?.ToList() ?? [],
            MissingCapabilities = dto.Harness?.MissingCapabilities?.ToList() ?? [],
            PromptIssues = dto.Harness?.PromptIssues?.ToList() ?? [],
            Suggestions = dto.Harness?.Suggestions?.ToList() ?? []
        };

        IssueFeedback? issue = null;
        if (dto.Issue is not null)
        {
            issue = new IssueFeedback
            {
                Category = dto.Issue.Category,
                Description = dto.Issue.Description,
                AffectedFiles = dto.Issue.AffectedFiles?.ToList() ?? [],
                HumanActionNeeded = dto.Issue.HumanActionNeeded
            };
        }

        return new RunFeedback
        {
            Outcome = outcome,
            CollectedAtUtc = collectedAtUtc,
            Harness = harness,
            Issue = issue
        };
    }

    /// <summary>
    /// Attempts partial parsing using JsonDocument when full deserialization fails.
    /// Extracts whatever fields are valid and returns a degraded record.
    /// </summary>
    private RunFeedback AttemptPartialParse(string json, FeedbackOutcome outcome, DateTime collectedAtUtc)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Try to extract harness fields; they might also be at root level
            var harnessSource =
                root.TryGetProperty("harness", out var harnessElement) ||
                root.TryGetProperty("Harness", out harnessElement)
                    ? harnessElement
                    : root;
            var harness = new HarnessFeedback
            {
                Category = TryGetString(harnessSource, "category", "Category"),
                StuckReason = TryGetString(harnessSource, "stuckReason", "StuckReason", "stuck_reason"),
                MissingContext = TryGetStringList(harnessSource, "missingContext", "MissingContext", "missing_context"),
                MissingCapabilities = TryGetStringList(harnessSource, "missingCapabilities", "MissingCapabilities", "missing_capabilities"),
                PromptIssues = TryGetStringList(harnessSource, "promptIssues", "PromptIssues", "prompt_issues"),
                Suggestions = TryGetStringList(harnessSource, "suggestions", "Suggestions")
            };

            string? issueCategory = null;
            string? issueDescription = null;
            List<string> affectedFiles = [];
            string? humanActionNeeded = null;
            var hasIssue = false;

            // Try to extract issue fields
            if (root.TryGetProperty("issue", out var issueElement) ||
                root.TryGetProperty("Issue", out issueElement))
            {
                issueCategory = TryGetString(issueElement, "category", "Category");
                issueDescription = TryGetString(issueElement, "description", "Description");
                affectedFiles = TryGetStringList(issueElement, "affectedFiles", "AffectedFiles", "affected_files");
                humanActionNeeded = TryGetString(issueElement, "humanActionNeeded", "HumanActionNeeded", "human_action_needed");
                hasIssue = issueCategory is not null || issueDescription is not null ||
                           affectedFiles.Count > 0 || humanActionNeeded is not null;
            }

            IssueFeedback? issue = hasIssue
                ? new IssueFeedback
                {
                    Category = issueCategory,
                    Description = issueDescription,
                    AffectedFiles = affectedFiles,
                    HumanActionNeeded = humanActionNeeded
                }
                : null;

            var feedback = new RunFeedback
            {
                Outcome = outcome,
                CollectedAtUtc = collectedAtUtc,
                Harness = harness,
                Issue = issue
            };

            return ApplyTruncation(feedback, outcome);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Partial JSON parse also failed, returning fallback");
            return CreateFallbackForMissingJson(outcome, collectedAtUtc);
        }
    }

    /// <summary>
    /// Applies truncation constraints to all fields of a <see cref="RunFeedback"/>.
    /// Also enforces the StuckReason requirement for Failure outcomes.
    /// </summary>
    internal RunFeedback ApplyTruncation(RunFeedback feedback, FeedbackOutcome outcome)
    {
        var harness = new HarnessFeedback
        {
            Category = TruncateField(feedback.Harness.Category, FeedbackConstraints.MaxCategoryLength, "Harness.Category"),
            StuckReason = TruncateField(feedback.Harness.StuckReason, FeedbackConstraints.MaxStringLength, "Harness.StuckReason"),
            MissingContext = TruncateList(feedback.Harness.MissingContext, FeedbackConstraints.MaxMissingContextItems, FeedbackConstraints.MaxStringLength, "Harness.MissingContext"),
            MissingCapabilities = TruncateList(feedback.Harness.MissingCapabilities, FeedbackConstraints.MaxMissingCapabilitiesItems, FeedbackConstraints.MaxStringLength, "Harness.MissingCapabilities"),
            PromptIssues = TruncateList(feedback.Harness.PromptIssues, FeedbackConstraints.MaxPromptIssuesItems, FeedbackConstraints.MaxStringLength, "Harness.PromptIssues"),
            Suggestions = TruncateList(feedback.Harness.Suggestions, FeedbackConstraints.MaxSuggestionsItems, FeedbackConstraints.MaxStringLength, "Harness.Suggestions")
        };

        // Enforce StuckReason for Failure outcome
        if (outcome == FeedbackOutcome.Failure && string.IsNullOrEmpty(harness.StuckReason))
        {
            harness = new HarnessFeedback
            {
                Category = harness.Category,
                StuckReason = "Agent did not produce structured feedback",
                MissingContext = harness.MissingContext,
                MissingCapabilities = harness.MissingCapabilities,
                PromptIssues = harness.PromptIssues,
                Suggestions = harness.Suggestions
            };
        }

        IssueFeedback? issue = null;
        if (feedback.Issue is not null)
        {
            issue = new IssueFeedback
            {
                Category = TruncateField(feedback.Issue.Category, FeedbackConstraints.MaxCategoryLength, "Issue.Category"),
                Description = TruncateField(feedback.Issue.Description, FeedbackConstraints.MaxStringLength, "Issue.Description"),
                AffectedFiles = TruncateList(feedback.Issue.AffectedFiles, FeedbackConstraints.MaxAffectedFilesItems, FeedbackConstraints.MaxStringLength, "Issue.AffectedFiles"),
                HumanActionNeeded = TruncateField(feedback.Issue.HumanActionNeeded, FeedbackConstraints.MaxStringLength, "Issue.HumanActionNeeded")
            };
        }

        return new RunFeedback
        {
            Outcome = outcome,
            CollectedAtUtc = feedback.CollectedAtUtc,
            Harness = harness,
            Issue = issue
        };
    }

    private static RunFeedback CreateFallbackForMissingJson(FeedbackOutcome outcome, DateTime collectedAtUtc)
    {
        var stuckReason = outcome == FeedbackOutcome.Failure
            ? "Agent did not produce structured feedback"
            : null;

        return new RunFeedback
        {
            Outcome = outcome,
            CollectedAtUtc = collectedAtUtc,
            Harness = new HarnessFeedback
            {
                StuckReason = stuckReason
            },
            Issue = null
        };
    }

    private string? TruncateField(string? value, int maxLength, string fieldName)
    {
        if (value is null)
            return null;

        if (value.Length <= maxLength)
            return value;

        _logger.Warning("Truncating {FieldName} from {OriginalLength} to {MaxLength} characters",
            fieldName, value.Length, maxLength);
        return value[..maxLength];
    }

    private List<string> TruncateList(IReadOnlyList<string> items, int maxItems, int maxStringLength, string fieldName)
    {
        if (items.Count > maxItems)
        {
            _logger.Warning("Truncating {FieldName} from {OriginalCount} to {MaxCount} items",
                fieldName, items.Count, maxItems);
            items = items.Take(maxItems).ToList();
        }

        return items
            .Select((item, i) =>
            {
                if (item.Length <= maxStringLength) return item;
                _logger.Warning("Truncating {FieldName}[{Index}] from {OriginalLength} to {MaxLength} characters",
                    fieldName, i, item.Length, maxStringLength);
                return item[..maxStringLength];
            })
            .ToList();
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static string? TryGetString(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        return null;
    }

    private static List<string> TryGetStringList(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array)
                return ExtractStringArray(prop);
        }
        return [];
    }

    private static List<string> ExtractStringArray(JsonElement arrayElement)
    {
        var list = new List<string>();
        foreach (var item in arrayElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var str = item.GetString();
                if (str is not null)
                    list.Add(str);
            }
        }
        return list;
    }

    /// <summary>
    /// Internal DTO for lenient deserialization of the agent's JSON feedback block.
    /// Positional records: System.Text.Json binds the JSON properties to the constructor parameters
    /// (case-insensitively via <see cref="PipelineJsonOptions.Lenient"/>), so no setters are needed.
    /// </summary>
    private sealed record FeedbackDto(HarnessDto? Harness, IssueDto? Issue);

    private sealed record HarnessDto(
        string? Category,
        string? StuckReason,
        List<string>? MissingContext,
        List<string>? MissingCapabilities,
        List<string>? PromptIssues,
        List<string>? Suggestions);

    private sealed record IssueDto(
        string? Category,
        string? Description,
        List<string>? AffectedFiles,
        string? HumanActionNeeded);
}
