using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using System.Diagnostics;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.Dispatch;

/// <summary>
/// Standalone dispatch orchestration service.
/// Performs: issue fetching, label swapping, and provider config preparation. The API routes the work item to an
/// agent profile when it creates it, and resolves the quality gates and reviewers when an agent claims it (spec 053).
/// </summary>
/// <remarks>
/// Run materialisation (creating the in-memory <see cref="PipelineRun"/> in
/// <see cref="IOrchestratorRunService"/>) was moved to the Pipeline API's
/// <c>POST /api/work-items</c> handler (Req 1a.1 Option A). This service no longer
/// registers runs in a local run registry.
/// </remarks>
public sealed class DispatchOrchestrationService : IDispatchOrchestrationService
{
    private readonly DispatchInfrastructure _infra;
    private readonly IWorkDistributor _workDistributor;
    private readonly IProviderConfigStore _providerConfigStore;
    private readonly ILogger _logger;

    public DispatchOrchestrationService(
        DispatchOrchestrationServiceDependencies deps,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(logger);

        _infra = deps.Infra;
        _workDistributor = deps.WorkDistributor;
        _providerConfigStore = deps.ProviderConfigStore;
        _logger = logger;
    }

    /// <summary>
    /// Performs full orchestration for an implementation issue dispatch:
    /// fetches issue, swaps labels, resolves profile/QGs, creates run, prepares provider configs.
    /// </summary>
    /// <param name="issueIdentifier">The issue to dispatch.</param>
    /// <param name="issueProviderId">Issue provider config ID.</param>
    /// <param name="repoProviderId">Repository provider config ID.</param>
    /// <param name="brainProviderId">Optional brain provider config ID.</param>
    /// <param name="pipelineProviderId">Optional pipeline provider config ID.</param>
    /// <param name="initiatedBy">Who initiated the dispatch.</param>
    /// <param name="project">The project context for this dispatch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Preparation result or null if orchestration failed.</returns>
    public async Task<DispatchPreparationResult?> PrepareAsync(
        OrchestratorPreparationRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.IssueIdentifier.Value);
        ArgumentNullException.ThrowIfNull(request.InitiatedBy);
        ArgumentNullException.ThrowIfNull(request.Project);

        try
        {
            return await PrepareCoreAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error(ex,
                "Orchestration failed for issue {IssueIdentifier}", request.IssueIdentifier);
            return null;
        }
    }

    private async Task<DispatchPreparationResult?> PrepareCoreAsync(
        OrchestratorPreparationRequest request,
        CancellationToken ct)
    {
        var issueIdentifier = request.IssueIdentifier;
        var issueProviderId = request.IssueProviderId;
        var repoProviderId = request.RepoProviderId;
        var brainProviderId = request.BrainProviderId;
        var pipelineProviderId = request.PipelineProviderId;
        var project = request.Project;

        // Shared dispatch preparation: issue context, config, token vending, staleness. The route, the stack labels'
        // quality gates and reviewers, and the agent config are resolved by the API: the route when it creates the
        // work item, the rest when an agent claims it (spec 053 DD1, DD7). The tokens vended here never reach the
        // agent (the work item's payload is identity only); they get the run type's scope all the same.
        var preparation = await _infra.PrepareDispatchCoreAsync(
            new DispatchCoreRequest(
                StackLabels: null, issueIdentifier, issueProviderId,
                repoProviderId, AgentConfig: null, brainProviderId, pipelineProviderId,
                project, _logger, RepositoryTokenScopes.ForRun(request.RunType, consolidationType: null),
                PullRequest: request.PullRequest),
            ct);
        if (preparation is null)
            return null;

        var (resolvedQgcs, resolvedReviewerConfigs, issueContext, providerConfigs, config,
            forceRefresh, stalenessSignal, refreshCount) = preparation.Value;

        // Build the run locally for metadata propagation — NOT registered in any in-memory
        // registry. The API's POST /api/work-items handler calls PipelineRunFactory.CreateFromWorkItem
        // and registers it in the API's IOrchestratorRunService (Req 1a.1 Option A).
        var run = BuildLocalRun(request);

        if (run is null)
        {
            _logger.Warning(
                "Failed to create dispatched run for issue {IssueIdentifier}",
                issueIdentifier);
            return null;
        }

        // Set project context and resolved metadata on the run
        run.ProjectId = project.Id;
        run.ProjectName = project.Name;
        run.PipelineProviderConfigId = pipelineProviderId;
        run.IssueTitle = issueContext.IssueDetail.Title;

        return new DispatchPreparationResult
        {
            QualityGateConfigs = resolvedQgcs,
            ReviewerConfigs = resolvedReviewerConfigs,
            ProviderConfigs = providerConfigs,
            PipelineConfiguration = config,
            IssueDetail = issueContext.IssueDetail,
            ParsedIssue = issueContext.ParsedIssue,
            IssueComments = issueContext.IssueComments,
            ExistingAnalysis = issueContext.ExistingAnalysis,
            ForceRefreshAnalysis = forceRefresh,
            StalenessSignal = stalenessSignal,
            AnalysisRefreshCount = refreshCount,
            CreatedRun = run,
            Project = project,
            McpServers = project.McpServers,
            TraceContext = PipelineTelemetry.CaptureTraceContext("DispatchOrchestration")
        };
    }

    /// <summary>
    /// Constructs a <see cref="PipelineRun"/> for metadata propagation only — it is NOT registered
    /// in any in-memory run registry. The API registers the run when the WorkItem is persisted.
    /// </summary>
    /// <summary>
    /// Builds the run whose metadata is serialised into the WorkItem payload. It carries no agent: the API routes
    /// the work item when it creates it (spec 053 DD1).
    ///
    /// <c>BrainProviderConfigId</c> is load-bearing, not decorative: <c>AgentHubFacade</c> reads it
    /// back out of the payload to answer <c>RequestTokenRefresh(ProviderKind.Brain)</c>, and throws
    /// <c>HubException</c> when it is absent. Omitting it here — as this method did when it
    /// replaced <c>DispatchRunCreationService.ResolveAndCreateRunAsync</c>, which did set it —
    /// left brain sync unable to obtain a token on any dispatch, even though the brain provider's
    /// config (token included) was resolved and embedded in the same payload.
    /// </summary>
    private static PipelineRun? BuildLocalRun(OrchestratorPreparationRequest request)
    {
        var runId = Guid.NewGuid().ToString();
        try
        {
            // Shared fields declared once; Build captures them once and sets RunType from the argument.
            // Note: PipelineRunCreationParams is a sealed class (not a record) so `with` expressions
            // are unavailable — a local function is the idiomatic alternative.
            PipelineRunCreationParams Build(PipelineRunType runType) => new PipelineRunCreationParams
            {
                RunId = runId,
                IssueIdentifier = request.IssueIdentifier,
                IssueTitle = string.Empty,
                IssueProviderConfigId = request.IssueProviderId.Value,
                RepoProviderConfigId = request.RepoProviderId.Value,
                RunType = runType,
                InitiatedBy = request.InitiatedBy,
                BrainProviderConfigId = request.BrainProviderId
            };

            // Intentional behavior change (issue #3344): previously the _ arm hardcoded
            // Build(PipelineRunType.Implementation), mis-typing Consolidation requests as
            // Implementation. Passing Build(request.RunType) routes Consolidation correctly.
            return PipelineRun.CreateForRunType(Build(request.RunType));
        }
        catch
        {
            return null;
        }
    }

    // ── IDispatchOrchestrationService implementation ─────────────────────

    /// <inheritdoc />
    public async Task<JobDistributionRequest?> PrepareDistributionRequestAsync(
        ImplementationDispatchOrchestrationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await PrepareAsync(
            new OrchestratorPreparationRequest(
                request.IssueIdentifier, request.IssueProviderId, request.RepoProviderId,
                request.BrainProviderId, request.PipelineProviderId, request.InitiatedBy,
                request.Project, request.RunType),
            ct);

        if (result is null)
            return null;

        var distributionRequest = MapToRequest(result, request.TaskType, request.RunType, _logger);
        if (request.RunType != PipelineRunType.Implementation)
            return distributionRequest;

        IReadOnlyList<LinkedIssueContext> linkedIssueContexts;
        try
        {
            linkedIssueContexts = await FetchIssueRunLinkedIssueContextsAsync(request.IssueProviderId, result.IssueDetail, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Linked issues are optional context: a failure here (config store, provider creation) must not stop a dispatch.
            _logger.Warning(ex,
                "Failed to collect linked issues for issue {IssueIdentifier} (non-fatal, dispatching without them)",
                result.IssueDetail.Identifier);
            PipelineTelemetry.DispatchLinkedIssueFetchFailed.Add(1);
            linkedIssueContexts = Array.Empty<LinkedIssueContext>();
        }

        return linkedIssueContexts.Count > 0
            ? distributionRequest with { LinkedIssueContexts = linkedIssueContexts }
            : distributionRequest;
    }

    /// <inheritdoc />
    public async Task<JobDistributionRequest?> PrepareReviewDistributionRequestAsync(
        ReviewDispatchRequest reviewRequest,
        PipelineProject project,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reviewRequest);
        ArgumentNullException.ThrowIfNull(project);
        if (!reviewRequest.RunType.IsPullRequestRun())
        {
            throw new ArgumentException(
                $"A {reviewRequest.RunType} run is not about a pull request: expected Review or Rework.",
                nameof(reviewRequest));
        }

        // A pull request is identified by its repository and number, an issue by its tracker and number.
        // In GitLab, and whenever the tracker is a different system than the repository, pull request !N and
        // issue #N are different things, so the work item of a review or rework is keyed by the repository and its
        // context comes from the pull request. The tracker is only read for the issues the pull request links to.
        var pullRequest = new IssueDetail
        {
            Identifier = reviewRequest.PrIdentifier,
            Title = reviewRequest.PrTitle,
            Description = reviewRequest.PrDescription ?? "",
            Labels = [],
            Url = reviewRequest.PrUrl,
            IsAuthorVerified = reviewRequest.PrAuthorVerified
        };
        var result = await PrepareAsync(
            new OrchestratorPreparationRequest(
                reviewRequest.PrIdentifier,
                reviewRequest.RepoProviderId,
                reviewRequest.RepoProviderId,
                reviewRequest.BrainProviderId,
                reviewRequest.PipelineProviderId,
                reviewRequest.InitiatedBy,
                project, reviewRequest.RunType, pullRequest),
            ct);

        if (result is null) return null;

        var linkedIssueContexts = await FetchLinkedIssueContextsAsync(reviewRequest, ct);

        var taskType = reviewRequest.RunType == PipelineRunType.Rework ? WorkItemTaskType.Rework : WorkItemTaskType.Review;
        var request = MapToRequest(result, taskType, reviewRequest.RunType, _logger);
        return request with
        {
            LinkedPullRequest = new LinkedPullRequest
            {
                Url = reviewRequest.PrUrl,
                BranchName = reviewRequest.PrBranchName,
                IsDraft = false,
                Number = reviewRequest.PrNumber
            },
            ReviewPrTargetBranch = reviewRequest.PrTargetBranch,
            ReviewPrDescription = reviewRequest.PrDescription,
            ReviewPrAuthor = reviewRequest.PrAuthor,
            ReviewPrAuthorVerified = reviewRequest.PrAuthorVerified,
            LinkedIssueContexts = linkedIssueContexts.Count > 0 ? linkedIssueContexts : null
        };
    }

    /// <summary>
    /// Parses closing-keyword and GitHub issue URL references from the PR title and description,
    /// fetches each referenced issue from the issue provider, and returns them as
    /// <see cref="LinkedIssueContext"/> records for inclusion in the dispatch payload, the closing references first.
    /// <para>
    /// Uses <see cref="IssueReferenceParser.ParseAllClosingKeywords"/> which covers both GitLab base
    /// forms (<c>Closes/Fixes/Resolves #N</c>) and all GitHub verb forms
    /// (<c>close/closes/closed</c>, <c>fix/fixes/fixed</c>, <c>resolve/resolves/resolved</c> with
    /// <c>#N</c> or <c>GH-N</c>), and <see cref="IssueReferenceParser.ParseIssueUrls"/> which
    /// recognizes full GitHub issue URLs (<c>https://github.com/owner/repo/issues/N</c>).
    /// Does NOT use <see cref="IssueReferenceParser.ParseIssueReferences"/>
    /// to avoid over-matching standalone <c>#N</c> patterns in inline code and markdown links.
    /// </para>
    /// <para>
    /// A closing keyword can also name the issue's repository (<c>owner/repo#N</c> or an issue URL), as the
    /// pipeline writes it when the tracker is not the code repository
    /// (<see cref="IssueReferenceParser.ParseQualifiedClosingReferences"/>). Such a reference links the tracker's
    /// issue only when it points to that issue's URL.
    /// </para>
    /// <para>
    /// Non-fatal: individual <see cref="IIssueProvider.GetIssueAsync"/> failures are caught and
    /// logged as warnings. The dispatch proceeds with whichever issues were successfully fetched.
    /// Returns an empty list when no closing references or issue URLs are detected or all fetches fail.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<LinkedIssueContext>> FetchLinkedIssueContextsAsync(
        ReviewDispatchRequest reviewRequest,
        CancellationToken ct)
    {
        // Parse closing-keyword references from title and description using all verb forms
        // (base GitLab forms + all GitHub verb forms including past tense).
        // PrTitle is required string (non-nullable); PrDescription is string? — both parsing methods
        // handle null/empty safely via their internal IsNullOrWhiteSpace guard.
        var keywordIssueNumbers = new HashSet<string>(StringComparer.Ordinal);
        IssueReferenceParser.ParseAllClosingKeywords(reviewRequest.PrTitle, keywordIssueNumbers);
        IssueReferenceParser.ParseAllClosingKeywords(reviewRequest.PrDescription, keywordIssueNumbers);

        // Parse full GitHub issue URLs (https://github.com/owner/repo/issues/N).
        // Kept separate from keyword numbers so we can tag OTEL counters by source.
        var urlIssueNumbers = new HashSet<string>(StringComparer.Ordinal);
        IssueReferenceParser.ParseIssueUrls(reviewRequest.PrTitle, urlIssueNumbers);
        IssueReferenceParser.ParseIssueUrls(reviewRequest.PrDescription, urlIssueNumbers);

        // Which repository the tracker is shows only on a loaded issue, so these are compared after the fetch.
        var qualifiedReferences = IssueReferenceParser.ParseQualifiedClosingReferences(reviewRequest.PrTitle)
            .Concat(IssueReferenceParser.ParseQualifiedClosingReferences(reviewRequest.PrDescription))
            .ToLookup(reference => reference.Number, StringComparer.Ordinal);

        // Combine the sources for the cap check and fetch loop, closing references first: the caps drop from the end.
        var allIssueNumbers = keywordIssueNumbers
            .Concat(qualifiedReferences.Select(group => group.Key))
            .Concat(urlIssueNumbers)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (allIssueNumbers.Count == 0)
            return Array.Empty<LinkedIssueContext>();

        // Caps to prevent latency spikes from adversarial PR descriptions. A number can link nothing (a reference to
        // another repository, a failed lookup), so linked issues and lookups are bounded separately.
        // Note: HashSet iteration order is not deterministic across CLR versions — when
        // allIssueNumbers.Count > MaxLinkedIssues, different issues of one source may be fetched on different runs.
        // Consider sorting each source to make truncation deterministic, and log which issue numbers were dropped.
        const int MaxLinkedIssues = 5;
        const int MaxLinkedIssueLookups = 15;
        if (allIssueNumbers.Count > MaxLinkedIssues)
        {
            _logger.Warning(
                "FetchLinkedIssueContextsAsync: PR has {Count} closing-keyword/URL references, linking at most {Max} issues from at most {MaxLookups} lookups",
                allIssueNumbers.Count, MaxLinkedIssues, MaxLinkedIssueLookups);
        }

        // Note: reviewRequest.IssueProviderId.Value is accessed unconditionally here.
        // ProviderConfigId can be default-initialized (empty string) via JSON deserialization or
        // direct struct construction, bypassing the implicit-conversion ArgumentException guard.
        // Add ArgumentException.ThrowIfNullOrEmpty(reviewRequest.IssueProviderId.Value) before this
        // call, consistent with DispatchRunCreationService.cs:58, to surface misconfiguration early.
        // Load the issue provider config. If not found, return empty (non-fatal).
        var issueConfig = await _providerConfigStore
            .GetProviderConfigByIdAsync(reviewRequest.IssueProviderId.Value, ProviderKind.Issue, ct);
        if (issueConfig is null)
        {
            _logger.Warning(
                "FetchLinkedIssueContextsAsync: issue provider config '{ConfigId}' not found; skipping linked issue fetch",
                reviewRequest.IssueProviderId.Value);
            return Array.Empty<LinkedIssueContext>();
        }

        var results = new List<LinkedIssueContext>();

        // Create one provider instance for the entire batch fetch — consistent with
        // DispatchInfrastructure.BuildIssueContextAsync pattern.
        await using var issueProvider = _infra.ProviderFactory.CreateIssueProvider(issueConfig);

        foreach (var issueNumber in allIssueNumbers.Take(MaxLinkedIssueLookups))
        {
            if (results.Count == MaxLinkedIssues)
                break;

            var issue = await TryFetchLinkedIssueAsync(issueProvider, issueNumber, ct);
            if (issue is not null
                && IsLinked(issue, issueNumber, qualifiedReferences[issueNumber], keywordIssueNumbers, urlIssueNumbers))
                results.Add(ToLinkedIssueContext(issue));
        }

        // Emit resolved counter per source — only when at least one issue was successfully fetched
        // for that source. keyword wins: a number found by both parsers counts as keyword-sourced.
        // NOTE: [WARNING] Source attribution assumes r.Identifier (from GetIssueAsync) matches the
        // raw digit string stored in keywordIssueNumbers/urlIssueNumbers. This holds for the GitHub
        // provider (returns issue.Number.ToString()), but a provider that prefixes identifiers (e.g.
        // "GH-99", "owner/repo#99") would cause both keywordResolved and urlResolved to be 0, silently
        // suppressing the counter even when issues were successfully fetched. A more robust approach
        // would track (issueNumber, source) in a Dictionary<string, string> keyed by the original
        // request string and look up source by issueNumber at emit time, avoiding the Identifier round-trip.
        // NOTE: [WARNING] DispatchLinkedIssuesResolved is only emitted when count > 0 for a given source.
        // Absent counters in Prometheus are indistinguishable from unregistered counters, which can
        // confuse alerting rules using absent(). The docs note this behaviour; operators should be aware
        // that a zero-emission is not the same as a metric not firing.
        var keywordResolved = results.Count(r => keywordIssueNumbers.Contains(r.Identifier));
        var urlResolved = results.Count(r => urlIssueNumbers.Contains(r.Identifier)
                                              && !keywordIssueNumbers.Contains(r.Identifier));
        if (keywordResolved > 0)
            PipelineTelemetry.DispatchLinkedIssuesResolved.Add(keywordResolved,
                new TagList { new KeyValuePair<string, object?>("source", PipelineTelemetry.LinkedIssueSource.ClosingKeyword) });
        if (urlResolved > 0)
            PipelineTelemetry.DispatchLinkedIssuesResolved.Add(urlResolved,
                new TagList { new KeyValuePair<string, object?>("source", PipelineTelemetry.LinkedIssueSource.IssueUrl) });

        // The agent takes the first issue as the review's primary one, so a mere mention must not precede a closing
        // reference. The sort is stable.
        return results.OrderBy(r => keywordIssueNumbers.Contains(r.Identifier) ? 0 : 1).ToList();
    }

    /// <summary>
    /// Whether the loaded issue is linked. A qualified reference that points to it counts as a closing keyword,
    /// and its number is added to <paramref name="keywordIssueNumbers"/>. A qualified reference to another
    /// repository links nothing by itself.
    /// </summary>
    private static bool IsLinked(
        IssueDetail issue,
        string issueNumber,
        IEnumerable<QualifiedIssueReference> qualifiedReferences,
        HashSet<string> keywordIssueNumbers,
        HashSet<string> urlIssueNumbers)
    {
        if (qualifiedReferences.Any(reference => reference.PointsTo(issue.Url)))
            keywordIssueNumbers.Add(issueNumber);

        return keywordIssueNumbers.Contains(issueNumber) || urlIssueNumbers.Contains(issueNumber);
    }

    /// <summary>
    /// Fetches one linked issue. Returns null when the fetch fails: the failure is logged and counted, and
    /// dispatch goes on (a 404 or a rate limit on one linked issue must not abort dispatch).
    /// </summary>
    private async Task<IssueDetail?> TryFetchLinkedIssueAsync(
        IIssueProvider issueProvider, string issueNumber, CancellationToken ct)
    {
        try
        {
            var issue = await issueProvider.GetIssueAsync(issueNumber, ct);
            return await MayBeLinkedAsync(issueProvider, issue, ct) ? issue : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Failed to fetch linked issue #{IssueNumber} (non-fatal, skipping)", issueNumber);
            // NOTE: [WARNING] DispatchLinkedIssueFetchFailed emission is not covered by any unit test.
            // The acceptance criterion requires this counter to be verified. Add a test that injects a
            // GetIssueAsync failure and asserts the counter increments (e.g. via IMeterFactory or a
            // metric listener shim consistent with the project's OTEL test infrastructure).
            // NOTE: [WARNING] In the review dispatch, foreign numbers missing from the tracker also count as
            // `DispatchLinkedIssueFetchFailed`: which repository the tracker is shows only on a loaded issue.
            PipelineTelemetry.DispatchLinkedIssueFetchFailed.Add(1);
            return null;
        }
    }

    /// <summary>An issue by an author outside the repository that no person accepted is not given to the run.</summary>
    private async Task<bool> MayBeLinkedAsync(IIssueProvider issueProvider, IssueDetail issue, CancellationToken ct)
    {
        if (await OutsideText.MayBeReadAsync(issueProvider, issue, _logger, ct))
            return true;

        _logger.Information("Linked issue #{IssueNumber} is left out: its author is outside the repository, and no person has approved it", issue.Identifier);
        return false;
    }

    private static LinkedIssueContext ToLinkedIssueContext(IssueDetail issue) => new()
    {
        Identifier = issue.Identifier,
        Title = issue.Title,
        Description = issue.Description,
        IsAuthorVerified = issue.IsAuthorVerified
    };

    /// <summary>Most linked issues included for one implementation run, the parent counted (same cap as review).</summary>
    private const int MaxIssueRunLinkedIssues = 5;

    /// <summary>Tag name of <c>pipeline.dispatch.linked_issues_resolved</c>.</summary>
    private const string SourceTag = "source";

    /// <summary>
    /// Collects optional context for an implementation run: the issue's native parent first
    /// (<see cref="IIssueProvider.GetParentIssueAsync"/>), then the issues its description mentions
    /// (<see cref="IssueReferenceParser.ParseMentionedIssueNumbersInOrder"/>), so that parent and mentioned
    /// issues together stay within <see cref="MaxIssueRunLinkedIssues"/> results. The issue itself and
    /// duplicates are skipped. A failed lookup is logged and counted, and dispatch goes on with what was fetched.
    /// </summary>
    private async Task<IReadOnlyList<LinkedIssueContext>> FetchIssueRunLinkedIssueContextsAsync(
        ProviderConfigId issueProviderId, IssueDetail issue, CancellationToken ct)
    {
        var issueConfig = await _providerConfigStore
            .GetProviderConfigByIdAsync(issueProviderId.Value, ProviderKind.Issue, ct);
        if (issueConfig is null)
        {
            _logger.Warning(
                "Issue provider config '{ConfigId}' not found; skipping linked issue fetch for issue {IssueIdentifier}",
                issueProviderId.Value, issue.Identifier);
            return Array.Empty<LinkedIssueContext>();
        }

        var results = new List<LinkedIssueContext>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { issue.Identifier };

        await using var issueProvider = _infra.ProviderFactory.CreateIssueProvider(issueConfig);

        var parentResolved = 0;
        try
        {
            var parent = await issueProvider.GetParentIssueAsync(issue.Identifier, ct);
            if (parent is not null && await MayBeLinkedAsync(issueProvider, parent, ct) && seen.Add(parent.Identifier))
            {
                results.Add(ToLinkedIssueContext(parent));
                parentResolved = 1;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Failed to fetch the parent of issue {IssueIdentifier} (non-fatal, skipping)", issue.Identifier);
            PipelineTelemetry.DispatchLinkedIssueFetchFailed.Add(1);
        }

        var candidates = IssueReferenceParser.ParseMentionedIssueNumbersInOrder(issue.Description)
            .Where(seen.Add)
            .Take(MaxIssueRunLinkedIssues - results.Count)
            .ToList();

        var mentionedResolved = 0;
        foreach (var issueNumber in candidates)
        {
            var linked = await TryFetchLinkedIssueAsync(issueProvider, issueNumber, ct);
            if (linked is null)
                continue;
            results.Add(ToLinkedIssueContext(linked));
            mentionedResolved++;
        }

        if (parentResolved > 0)
            PipelineTelemetry.DispatchLinkedIssuesResolved.Add(parentResolved,
                new TagList { new KeyValuePair<string, object?>(SourceTag, PipelineTelemetry.LinkedIssueSource.Parent) });
        if (mentionedResolved > 0)
            PipelineTelemetry.DispatchLinkedIssuesResolved.Add(mentionedResolved,
                new TagList { new KeyValuePair<string, object?>(SourceTag, PipelineTelemetry.LinkedIssueSource.IssueBody) });

        return results;
    }

    /// <inheritdoc />
    public async Task<JobDistributionRequest?> PrepareDecompositionDistributionRequestAsync(
        DecompositionDispatchOrchestrationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Project);

        var result = await PrepareAsync(
            new OrchestratorPreparationRequest(
                request.EpicIdentifier, request.IssueProviderId, request.RepoProviderId,
                request.BrainProviderId, null, request.InitiatedBy,
                request.Project, request.PhaseType),
            ct);

        if (result is null) return null;

        var jobRequest = MapToRequest(result, WorkItemTaskType.Decomposition, request.PhaseType, _logger);

        // The scope comes from the tracker the epic lives in. A project epic (in the project's epic
        // tracker) may route sub-issues to every template's tracker, so it gets the project's repo list;
        // a repo epic gets none, so its sub-issues stay in its own tracker.
        var projectScope = request.Project.IsEpicTracker(request.IssueProviderId.Value);
        return jobRequest with
        {
            DecompositionSource = projectScope ? "project-level" : "template-level",
            ProjectContext = projectScope ? await _infra.BuildProjectEpicContextAsync(request.Project, _logger, ct) : null
        };
    }

    /// <inheritdoc />
    public async Task<JobDistributionRequest?> PrepareTriageDistributionRequestAsync(
        TriageDispatchOrchestrationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Project);

        var result = await PrepareAsync(
            new OrchestratorPreparationRequest(
                request.IssueIdentifier, request.IssueProviderId, request.RepoProviderId,
                request.BrainProviderId, null, request.InitiatedBy,
                request.Project, PipelineRunType.Triage),
            ct);

        if (result is null) return null;

        // A triage reads every enabled repository of its project, wherever the issue was reported
        // (decisions.md: triage scope); the assignment enricher rebuilds the list at claim time.
        return MapToRequest(result, WorkItemTaskType.Triage, PipelineRunType.Triage, _logger) with
        {
            ProjectContext = await _infra.BuildProjectEpicContextAsync(request.Project, _logger, ct)
        };
    }

    /// <summary>
    /// Maps a <see cref="DispatchPreparationResult"/> to a <see cref="JobDistributionRequest"/>.
    /// </summary>
    private static JobDistributionRequest MapToRequest(
        DispatchPreparationResult result,
        WorkItemTaskType taskType,
        PipelineRunType runType,
        ILogger logger)
    {
        // No agent selector, profile or agent config: the API routes the work item when it creates it (spec 053 DD1).
        return new JobDistributionRequest
        {
            IssueIdentifier = result.IssueDetail.Identifier,
            IssueProviderConfigId = result.CreatedRun.IssueProviderConfigId,
            RepoProviderConfigId = result.CreatedRun.RepoProviderConfigId,
            BrainProviderConfigId = result.CreatedRun.BrainProviderConfigId,
            PipelineProviderConfigId = result.CreatedRun.PipelineProviderConfigId,
            InitiatedBy = result.CreatedRun.InitiatedBy ?? InitiatedByConstants.Rehydrated,
            AcceptedAt = result.CreatedRun.InitiatedBy == InitiatedByConstants.Manual ? DateTimeOffset.UtcNow : null,
            TaskType = taskType,
            TimeoutSeconds = (int)result.PipelineConfiguration.AgentTimeout.TotalSeconds,
            ProjectId = ParseProjectId(result.Project.Id, logger),
            ProjectName = result.Project.Name,
            RunType = runType,
            IssueDetail = result.IssueDetail,
            ParsedIssue = result.ParsedIssue,
            IssueComments = result.IssueComments,
            ExistingAnalysis = result.ExistingAnalysis,
            ForceRefreshAnalysis = result.ForceRefreshAnalysis,
            StalenessSignal = result.StalenessSignal,
            AnalysisRefreshCount = result.AnalysisRefreshCount,
            ProviderConfigs = result.ProviderConfigs,
            PipelineConfiguration = result.PipelineConfiguration,
            QualityGateConfigs = result.QualityGateConfigs,
            ReviewerConfigs = result.ReviewerConfigs,
            McpServers = result.McpServers,
            TraceContext = result.TraceContext,
            RunId = result.CreatedRun.RunId,
            ProjectSteeringContent = result.Project.SteeringContent,
            RepoSteeringContent = result.ProviderConfigs
                .TryGetProviderConfig(result.CreatedRun.RepoProviderConfigId)?.SteeringContent,
        };
    }

    /// <inheritdoc />
    public async Task<DispatchOutcome> DistributeAndFinalizeAsync(JobDistributionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await _workDistributor.DistributeAsync(request, ct);
        // Spec 062 DD3: a refusal changes no label. The tracker the job names may be another project's now, whose loop would
        // start a run on a queue label.
        if (result.Refused)
            return new DispatchOutcome(false, false, result.ErrorMessage) { Refused = true };
        if (!result.Success)
        {
            await RevertFailedDistributionAsync(request, ct);
            return new DispatchOutcome(false, false, result.ErrorMessage);
        }

        if (result.Queued)
        {
            // Pending enqueue path: the WorkItem is queued, not yet dispatched — no K8s Job running.
            // Per the DistributionResult.Queued contract the issue MUST stay agent:next: swapping to
            // agent:state:in-progress here would mark every queued issue in-progress while it only waits in
            // the queue. The swap is deferred until an agent actually picks up the run — in K8s
            // dispatch mode that is AgentHub.RegisterAgent (the agent connecting with an ActiveJob).
            // Dedup is unaffected: a Pending WorkItem already counts as active
            // (PipelineConstants.ActiveWorkItemStatuses), so the loop will not re-dispatch the issue.
            //
            // AlreadyExists: propagate the flag so callers (DispatchScheduler) can distinguish a
            // 409 duplicate-skip from a genuine Pending enqueue and handle budget/telemetry correctly.
            return new DispatchOutcome(true, true, null) { AlreadyExists = result.AlreadyExists };
        }

        // Synchronous dispatch path (non-Pending): item is already Dispatched (K8s Job running).
        // Confirm the label swap to agent:state:in-progress.
        await ConfirmDistributionLabelAsync(request, ct);

        return new DispatchOutcome(true, false, null);
    }

    /// <inheritdoc />
    // NOTE: [WARNING] The async/await wrapper here adds an unnecessary state machine allocation on every call.
    // The private overload already returns a Task directly (no async state machine), so this
    // overload could drop async/await and return the private overload's Task as-is.
    public async Task ConfirmDistributionLabelAsync(JobDistributionRequest request, CancellationToken ct)
        => await ConfirmDistributionLabelAsync(request, swallowCancellation: false, ct);

    /// <param name="swallowCancellation">
    /// When <c>true</c>, <see cref="OperationCanceledException"/> is also swallowed.
    /// Use on the Pending-enqueue path where the WorkItem is already committed to the DB —
    /// the best-effort reasoning applies fully (there is nothing safe to revert).
    /// </param>
    private Task ConfirmDistributionLabelAsync(
        JobDistributionRequest request, bool swallowCancellation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Best-effort: the agent already has the job at this point. If the label swap fails
        // (GitHub API error), we log a warning but do NOT propagate the exception — otherwise
        // PipelineLoopService treats it as a failed dispatch (FailedCount++) even though the
        // agent is actively working. Note: IRunLifecycleManager.AgentAcceptedRunAsync also
        // performs this swap (best-effort) in a concurrent dispatch path, so this call
        // is a safety net / idempotent confirmation.
        _logger.Information(
            "Orchestration: confirming distribution — swapping label to agent:state:in-progress for issue {IssueIdentifier}",
            request.IssueIdentifier);

        var (providerConfigId, targetKind) = LabelTarget(request);
        return _infra.LabelService.TrySwapLabelAsync(new LabelSwapContext(
            providerConfigId, request.IssueIdentifier, AgentLabels.InProgress,
            targetKind, _logger,
            "DispatchOrchestrationService.ConfirmDistributionLabelAsync", ct)
        {
            SwallowCancellation = swallowCancellation
        });
    }

    public Task RevertFailedDistributionAsync(JobDistributionRequest request, CancellationToken ct)
    {
        // Revert the label back to the queue label that was on the issue before dispatch (QueueLabels.For).
        // Note: OCE propagates (swallowCancellation defaults false) — if the dispatch token is
        // cancelled the revert should stop, not silently succeed.
        var revertLabel = QueueLabels.For(request.RunType) ?? AgentLabels.Next;
        _logger.Warning(
            "Reverting failed distribution for issue {IssueIdentifier}: swapping label back to {RevertLabel} (runType={RunType})",
            request.IssueIdentifier, revertLabel, request.RunType);
        var (providerConfigId, targetKind) = LabelTarget(request);
        return _infra.LabelService.TrySwapLabelAsync(
            providerConfigId, request.IssueIdentifier, revertLabel,
            targetKind, _logger,
            "DispatchOrchestrationService.RevertFailedDistributionAsync", ct);
        // Note: in-memory run cleanup is no longer done here. The run is owned by the API's
        // IOrchestratorRunService; the API will remove it when the WorkItem transitions to a
        // terminal state via POST /api/work-items/{id}/status (Req 1a.1 Option A).
    }

    /// <summary>
    /// Where a work item's labels live: a review's or rework's on its pull request in the repository, every other
    /// work item's on its issue in the tracker. Labelling issue #N for a pull request would label an unrelated
    /// issue wherever pull requests and issues are numbered separately, as in GitLab.
    /// </summary>
    private static (string ProviderConfigId, LabelTargetKind TargetKind) LabelTarget(JobDistributionRequest request) =>
        request.TaskType.IsPullRequestWork()
            ? (request.RepoProviderConfigId, LabelTargetKind.PullRequest)
            : (request.IssueProviderConfigId, LabelTargetKind.Issue);

    /// <summary>
    /// Parses a project ID string to <see cref="Guid"/>. Returns <c>null</c> and logs a warning
    /// when the value is not a valid UUID so operators can detect misconfigured or legacy project stores.
    /// </summary>
    private static Guid? ParseProjectId(string? projectId, ILogger logger)
    {
        if (projectId is null)
            return null;

        if (Guid.TryParse(projectId, out var guid))
            return guid;

        logger.Warning("Project.Id {ProjectId} is not a valid UUID — ProjectId will be set to null on the dispatch request. Check the project configuration for data inconsistencies.", projectId);
        return null;
    }
}
