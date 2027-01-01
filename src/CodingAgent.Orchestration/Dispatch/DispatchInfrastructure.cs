using CodingAgent.Api.Client;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.Dispatch;

/// <summary>
/// Aggregate that bundles shared dispatch-path dependencies used by
/// <see cref="DispatchOrchestrationService"/>.
/// Reduces constructor parameter count by grouping services that always travel together:
/// provider config building, profile resolution, token vending, and label operations.
/// <para>
/// Also hosts <see cref="PrepareDispatchCoreAsync"/> — the single consolidated method
/// for the shared dispatch preparation sequence (QG/reviewer resolution, issue context,
/// provider config preparation, and pipeline config resolution).
/// <see cref="DispatchOrchestrationService"/> delegates to this method.
/// </para>
/// <para>
/// Registered as a singleton in DI. Consumers access individual services via properties.
/// </para>
/// </summary>
public class DispatchInfrastructure
{
    public ITokenVendingService TokenVending { get; }
    public IProviderFactory ProviderFactory { get; }
    public ILabelService LabelService { get; }
    public DispatchResolutionService Resolution { get; }

    /// <summary>
    /// Optional: used for agent-error staleness detection. Null in test/local contexts.
    /// </summary>
    private readonly IPipelineApiWorkItemClient? _workItemClient;

    public DispatchInfrastructure(
        ITokenVendingService tokenVending,
        IProviderFactory providerFactory,
        ILabelService labelService,
        DispatchResolutionService resolution,
        IPipelineApiWorkItemClient? workItemClient = null)
    {
        ArgumentNullException.ThrowIfNull(tokenVending);
        ArgumentNullException.ThrowIfNull(providerFactory);
        ArgumentNullException.ThrowIfNull(labelService);
        ArgumentNullException.ThrowIfNull(resolution);

        TokenVending = tokenVending;
        ProviderFactory = providerFactory;
        LabelService = labelService;
        Resolution = resolution;
        _workItemClient = workItemClient;
    }

    /// <summary>
    /// Protected constructor for test subclasses that override <see cref="PrepareDispatchCoreAsync"/>.
    /// Dependencies are not used when the method is fully overridden, so null values are accepted
    /// without validation.
    /// </summary>
    protected DispatchInfrastructure()
    {
        TokenVending = null!;
        ProviderFactory = null!;
        LabelService = null!;
        Resolution = null!;
    }

    // ── Provider Config Building (inlined from ProviderConfigBuilder) ──────────────

    /// <summary>
    /// Builds the list of provider configs to send to the agent.
    /// Excludes issue provider configs (agents don't get issue access).
    /// The repository config is enriched with the five repository settings
    /// (RequiredLabels, Secrets, SetupSteps, SteeringContent, BlacklistedPaths)
    /// from the template that owns the repository.
    /// <paramref name="agentConfig"/> is the agent provider config built from the routed profile and route (spec 053
    /// DD5), added as given; null at dispatch time, where the agent receives none yet.
    /// </summary>
    internal async Task<IReadOnlyList<ProviderConfig>> BuildAgentProviderConfigsAsync(
        ProviderConfigId repoProviderId,
        ProviderConfig? agentConfig,
        string? brainProviderId,
        string? pipelineProviderId,
        ILogger logger,
        CancellationToken ct)
    {
        var configs = new List<ProviderConfig>();

        var templates = await Resolution.ConfigStore.LoadAllTemplatesAsync(ct);

        var repoConfigs = await Resolution.ConfigStore.LoadProviderConfigsAsync(ProviderKind.Repository, ct);
        var repoConfig = await ProviderConfigResolver.ResolveAsync(
            Resolution.ConfigStore, repoProviderId.Value, ProviderKind.Repository, repoConfigs, required: true, logger, ct);
        configs.Add(RepositorySettings.WithTemplateSettings(
            repoConfig!, RepositorySettings.TemplateFor(repoProviderId.Value, templates)));

        if (agentConfig is not null)
            configs.Add(agentConfig);

        var brainConfig = await ResolveOptionalProviderConfigAsync(brainProviderId, ProviderKind.Repository, repoConfigs, logger, ct);
        if (brainConfig is not null)
            configs.Add(brainConfig);

        if (!string.IsNullOrEmpty(pipelineProviderId))
        {
            var pipelineConfigs = await Resolution.ConfigStore.LoadProviderConfigsAsync(ProviderKind.Pipeline, ct);
            var pipelineConfig = await ResolveOptionalProviderConfigAsync(pipelineProviderId, ProviderKind.Pipeline, pipelineConfigs, logger, ct);
            if (pipelineConfig is not null)
                configs.Add(pipelineConfig);
        }

        return configs.AsReadOnly();
    }

    /// <summary>
    /// Resolves the repository configs for <paramref name="additionalRepoProviderIds"/>, skipping
    /// empty ids, duplicates, and <paramref name="excludedIds"/> (the job's own repository and brain,
    /// which are already in the job's configs).
    /// </summary>
    private async Task<IReadOnlyList<ProviderConfig>> ResolveAdditionalRepoConfigsAsync(
        IEnumerable<string> additionalRepoProviderIds,
        IEnumerable<string?> excludedIds,
        ILogger logger,
        CancellationToken ct)
    {
        var configs = new List<ProviderConfig>();
        var repoConfigs = await Resolution.ConfigStore.LoadProviderConfigsAsync(ProviderKind.Repository, ct);
        var addedIds = excludedIds.OfType<string>().ToHashSet();

        foreach (var additionalId in additionalRepoProviderIds)
        {
            if (string.IsNullOrEmpty(additionalId) || !addedIds.Add(additionalId))
                continue; // skip null/empty or duplicates

            var additionalConfig = await ProviderConfigResolver.ResolveAsync(
                Resolution.ConfigStore, additionalId, ProviderKind.Repository, repoConfigs, required: false, logger, ct);
            if (additionalConfig is not null)
                configs.Add(additionalConfig);
        }

        return configs;
    }

    private async Task<ProviderConfig?> ResolveOptionalProviderConfigAsync(
        string? providerId, ProviderKind kind,
        IReadOnlyList<ProviderConfig> existingConfigs,
        ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(providerId))
            return null;

        return await ProviderConfigResolver.ResolveAsync(
            Resolution.ConfigStore, providerId, kind, existingConfigs, required: false, logger, ct);
    }

    // ── Project epic context ─────────────────────────────────────────────────────

    /// <summary>
    /// Builds the <see cref="DecompositionProjectContext"/> of a project epic (1E-006): the project's
    /// repositories the agent may route sub-issues to, and clone. Returns null when the project has
    /// no usable template or the templates cannot be loaded. See <see cref="BuildRepositoryTargets"/>.
    /// </summary>
    internal virtual async Task<DecompositionProjectContext?> BuildProjectEpicContextAsync(
        PipelineProject project, ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(project.Id) || project.TemplateIds is not { Count: > 0 })
            return null;

        try
        {
            var allTemplates = await Resolution.ConfigStore.LoadAllTemplatesAsync(ct);
            var repositories = BuildRepositoryTargets(project, allTemplates, logger);

            if (repositories.Count == 0)
                return null;

            return new DecompositionProjectContext
            {
                ProjectName = project.Name,
                Repositories = repositories
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex,
                "DispatchInfrastructure: failed to build DecompositionProjectContext for project {ProjectId}",
                project.Id);
            return null;
        }
    }

    /// <summary>
    /// The project's other repositories for the project review: the project's enabled templates (see
    /// <see cref="BuildRepositoryTargets"/>) without the run's own repository, each repository once. Empty when the
    /// project has no other repository or its templates cannot be loaded; the project reviewers then review without
    /// clones.
    /// </summary>
    internal virtual async Task<IReadOnlyList<RepositoryTarget>> BuildProjectReviewRepositoriesAsync(
        PipelineProject project, string ownRepoProviderId, ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(project.Id) || project.TemplateIds is not { Count: > 0 })
            return [];

        try
        {
            var allTemplates = await Resolution.ConfigStore.LoadAllTemplatesAsync(ct);
            return OtherRepositories(project, allTemplates, ownRepoProviderId, logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex,
                "DispatchInfrastructure: failed to list project {ProjectId}'s repositories for the project review; it runs without clones",
                project.Id);
            return [];
        }
    }

    /// <summary>The longest the read of an issue's epic may delay a claim. Settable for tests.</summary>
    internal TimeSpan EpicScopeReadTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The epic an implementation run's issue is a part of, with its parts as the tracker shows them now. Best effort:
    /// null when the issue is no part of an epic, the epic has no other part, or the tracker cannot be read in time.
    /// The parts carry no description: the prompts need only their titles.
    /// </summary>
    internal virtual async Task<EpicScope?> ReadParentEpicScopeAsync(
        string issueProviderConfigId, IssueIdentifier part, ILogger logger, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(EpicScopeReadTimeout);

            var issueConfig = await Resolution.ConfigStore
                .GetProviderConfigByIdAsync(issueProviderConfigId, ProviderKind.Issue, timeout.Token);
            if (issueConfig is null)
                return null;

            await using var issueProvider = ProviderFactory.CreateIssueProvider(issueConfig);
            // WaitAsync as well: a provider's blocking call does not stop on the token.
            var scope = await issueProvider.GetParentEpicScopeAsync(part, timeout.Token).WaitAsync(timeout.Token);
            if (scope is null || scope.Parts.Count < 2)
                return null;

            logger.Information("Issue {IssueIdentifier} is one of {EpicPartCount} parts of epic {EpicUrl}",
                part.Value, scope.Parts.Count, scope.Url);
            scope = await OutsideText.FilterAsync(issueProvider, scope, logger, timeout.Token);
            return scope with { Parts = scope.Parts.Select(p => p with { Description = "" }).ToList() };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.Warning(ex, "Could not read the epic of issue {IssueIdentifier}; the run starts without its scope boundary", part.Value);
            return null;
        }
    }

    /// <summary>The most characters of a part's description an epic review gets.</summary>
    internal const int MaxEpicPartDescriptionChars = 4_000;

    /// <summary>
    /// The epic an epic review is about, with its parts. Not best effort: without the parts the agent cannot do the
    /// review, so a failure propagates, and the agent asks for its assignment again.
    /// </summary>
    internal virtual async Task<EpicScope> ReadEpicScopeAsync(
        string issueProviderConfigId, IssueDetail epic, CancellationToken ct)
    {
        var issueConfig = await Resolution.ConfigStore.GetProviderConfigByIdAsync(issueProviderConfigId, ProviderKind.Issue, ct)
            ?? throw new InvalidOperationException($"The tracker of epic {epic.Identifier} is not configured");

        await using var issueProvider = ProviderFactory.CreateIssueProvider(issueConfig);
        var parts = await issueProvider.ListEpicPartsAsync(epic.Identifier, ct);
        if (parts.Count == 0)
            throw new InvalidOperationException($"Epic {epic.Identifier} has no linked parts any more");

        var scope = new EpicScope
        {
            Identifier = epic.Identifier,
            Title = epic.Title,
            Url = epic.Url,
            IsAuthorVerified = epic.IsAuthorVerified,
            Parts = parts.Select(CutDescription).ToList()
        };
        // The epic itself was checked when the work was claimed.
        return (await OutsideText.FilterAsync(issueProvider, scope, Serilog.Log.Logger, ct)) with { Title = epic.Title };
    }

    private static EpicPart CutDescription(EpicPart part)
    {
        if (part.Description.Length <= MaxEpicPartDescriptionChars)
            return part;

        // Never between the two halves of a surrogate pair
        var cut = char.IsHighSurrogate(part.Description[MaxEpicPartDescriptionChars - 1])
            ? MaxEpicPartDescriptionChars - 1
            : MaxEpicPartDescriptionChars;
        return part with { Description = part.Description[..cut] + "\n\n…(cut)" };
    }

    /// <summary>The repositories of the project's enabled templates other than <paramref name="ownRepoProviderId"/>, each once.</summary>
    internal static List<RepositoryTarget> OtherRepositories(
        PipelineProject project, IReadOnlyList<PipelineJobTemplate> allTemplates, string ownRepoProviderId, ILogger logger) =>
        BuildRepositoryTargets(project, allTemplates, logger)
            .Where(r => !string.IsNullOrEmpty(r.RepoProviderId)
                && !string.Equals(r.RepoProviderId, ownRepoProviderId, StringComparison.Ordinal))
            .DistinctBy(r => r.RepoProviderId)
            .ToList();

    /// <summary>
    /// Lists the project's enabled templates as routing targets, in project order (by name). A template's name is
    /// the routing key the agent writes (<c>targetRepository</c>), so a template is left out when its name
    /// is empty or an earlier template in the project already uses it (possible only for templates saved before
    /// <see cref="TemplateBindingRules"/> were enforced).
    /// </summary>
    internal static List<RepositoryTarget> BuildRepositoryTargets(
        PipelineProject project, IReadOnlyList<PipelineJobTemplate> allTemplates, ILogger logger)
    {
        var templatesById = allTemplates.ToLookup(t => t.Id);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var repositories = new List<RepositoryTarget>();

        foreach (var template in project.TemplateIds.Distinct().SelectMany(id => templatesById[id]))
        {
            if (!template.Enabled)
                continue;

            if (string.IsNullOrWhiteSpace(template.Name) || !names.Add(template.Name))
            {
                logger.Warning(
                    "DispatchInfrastructure: template {TemplateId} is left out of project {ProjectId}'s repository list: its name '{TemplateName}' is empty or already used by an earlier template",
                    template.Id, project.Id, LogSanitizer.SanitizeForLog(template.Name));
                continue;
            }

            repositories.Add(new RepositoryTarget
            {
                TemplateName = template.Name,
                IssueProviderId = template.IssueProviderId,
                RepoProviderId = template.RepoProviderId,
                Description = string.Empty,
                DecompositionEnabled = template.DecompositionEnabled,
                Labels = []
            });
        }

        return repositories;
    }

    // ── Issue Context Building (inlined from IssueContextBuilder) ─────────────────

    /// <summary>
    /// Builds the context of a review from the pull request it is about. A review's subject is a pull
    /// request in the repository, not an issue in the tracker: in GitLab, and whenever the tracker is a
    /// different system than the repository, issue #N and pull request !N are different things. So the
    /// pull request's own title and description stand in for the issue, and there are no issue comments,
    /// no existing analysis and no staleness signals.
    /// </summary>
    internal IssueContextResult BuildPullRequestContext(IssueDetail pullRequest)
    {
        IReadOnlyList<ImageReference> images = [];
        try
        {
            images = ExtractImages(pullRequest.Description, [], pullRequest.Identifier);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex,
                "BuildPullRequestContext: image extraction failed for pull request {Identifier} — continuing with empty image list",
                pullRequest.Identifier);
        }

        var detail = new IssueDetail
        {
            Identifier = pullRequest.Identifier,
            Title = pullRequest.Title,
            Description = pullRequest.Description,
            Labels = pullRequest.Labels,
            Images = images,
            Url = pullRequest.Url,
            IsAuthorVerified = pullRequest.IsAuthorVerified
        };
        return new IssueContextResult(
            detail,
            new IssueDescriptionParser().Parse(
                detail.IsAuthorVerified ? detail.Description : AgentTextNormalizer.Normalize(detail.Description)),
            [],
            ExistingAnalysis: null, ForceRefreshAnalysis: false, StalenessSignal: null, RefreshCount: 0);
    }

    /// <summary>
    /// Pre-fetches issue details, comments, and detects existing analysis with staleness signals
    /// (gate_rejection, gate_wont_do, agent_error_since). Returns <c>null</c> if the issue
    /// provider config is not found.
    /// With <paramref name="onlyAccepted"/>, text by authors outside the repository counts only as it was when a person
    /// accepted the issue (<see cref="IssueAcceptance"/>, <paramref name="acceptedAt"/>): newer comments are left out, and
    /// an issue that is not accepted, or was edited since, throws <see cref="IssueNotAcceptedException"/>.
    /// </summary>
    internal async Task<IssueContextResult?> BuildIssueContextAsync(
        IssueIdentifier issueIdentifier,
        ProviderConfigId issueProviderId,
        CancellationToken ct,
        bool newestComments = false,
        bool onlyAccepted = false,
        DateTimeOffset? acceptedAt = null)
    {
        var issueConfig = await Resolution.ConfigStore
            .GetProviderConfigByIdAsync(issueProviderId.Value, ProviderKind.Issue, ct);
        if (issueConfig is null)
            return null;

        IssueDetail issueDetail;
        ParsedIssue parsedIssue;
        IReadOnlyList<IssueComment> issueComments;
        await using (var issueProvider = ProviderFactory.CreateIssueProvider(issueConfig))
        {
            issueDetail = await issueProvider.GetIssueAsync(issueIdentifier, ct);
            parsedIssue = new IssueDescriptionParser().Parse(
                issueDetail.IsAuthorVerified ? issueDetail.Description : AgentTextNormalizer.Normalize(issueDetail.Description));
            var allComments = await issueProvider.ListCommentsAsync(issueIdentifier, ct);
            if (onlyAccepted)
                allComments = await KeepAcceptedAsync(issueProvider, issueDetail, allComments, acceptedAt, ct);
            // Cap at 50 comments per kind, per REQ-4.4 (the newest ones when asked: a triage needs the latest feedback)
            const int maxCommentsPerKind = 50;
            if (allComments.Count <= maxCommentsPerKind)
                issueComments = allComments;
            else if (newestComments)
                issueComments = IssueCommentCaps.TakeLastPerKind(allComments, maxCommentsPerKind);
            else
                issueComments = IssueCommentCaps.TakeFirstPerKind(allComments, maxCommentsPerKind);
        }

        // Extract images from body + comments.
        // Non-fatal: a malformed attachment must not permanently block dispatch.
        IReadOnlyList<ImageReference> images = [];
        try
        {
            images = ExtractImages(issueDetail.Description, issueComments, issueIdentifier);
        }
        catch (Exception ex)
        {
            // TODO: use injected ILogger instead of the global static Serilog.Log.Warning — the
            // static call makes this untestable without swapping Log.Logger globally, and silently
            // drops the warning in contexts where Log.Logger has not been configured. All other
            // callers in this class accept ILogger as a parameter; align this catch block once
            // BuildIssueContextAsync receives an ILogger parameter.
            Serilog.Log.Warning(ex,
                "BuildIssueContextAsync: image extraction failed for {IssueIdentifier} — continuing with empty image list",
                issueIdentifier);
        }
        issueDetail = issueDetail.WithImages(images);

        var (existingAnalysis, forceRefreshAnalysis, stalenessSignal) =
            await DetectAnalysisStalenessAsync(issueComments, issueIdentifier, issueProviderId, ct);

        // Body-hash staleness check (body_changed signal).
        // AnalysisBodyHash.Extract returns null for legacy comments without an embedded hash,
        // so this is silently skipped for those — no false positives.
        // The !forceRefreshAnalysis guard ensures body_changed does not override a higher-priority
        // signal (gate_rejection, gate_wont_do, agent_error_since).
        if (!forceRefreshAnalysis && existingAnalysis is not null)
        {
            var embeddedHash = AnalysisBodyHash.Extract(existingAnalysis);
            if (embeddedHash is not null)
            {
                var currentHash = AnalysisBodyHash.Compute(issueDetail.Description);
                if (embeddedHash != currentHash)
                {
                    forceRefreshAnalysis = true;
                    stalenessSignal = "body_changed";
                }
            }
        }

        return new IssueContextResult(
            issueDetail, parsedIssue, issueComments,
            existingAnalysis, forceRefreshAnalysis, stalenessSignal, 0);
    }

    /// <summary>
    /// Detects whether an existing analysis is stale by inspecting gate-rejection / gate-wont-do
    /// signals from comments and (if a work-item client is available) agent-error history.
    /// Mirrors <see cref="CheckCommitCountStalenessAsync"/> which was also extracted to reduce
    /// cognitive complexity (S3776).
    /// </summary>
    internal async Task<(string? ExistingAnalysis, bool ForceRefresh, string? StalenessSignal)>
        DetectAnalysisStalenessAsync(
            IReadOnlyList<IssueComment> issueComments,
            IssueIdentifier issueIdentifier,
            ProviderConfigId issueProviderId,
            CancellationToken ct)
    {
        string? existingAnalysis = null;
        bool forceRefreshAnalysis = false;
        string? stalenessSignal = null;
        DateTime analysisTime = default;

        var analysisComment = issueComments
            .Where(c => c.HasVerifiedMarker(CommentMarkers.AnalysisHeader))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefault();

        if (analysisComment is not null)
        {
            existingAnalysis = analysisComment.Body;
            analysisTime = AnalysisCommentTime.Of(analysisComment, DateTime.UtcNow);
            var gateRejection = issueComments
                .Where(c => c.HasVerifiedMarker(CommentMarkers.GateRejection))
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefault();
            var gateWontDo = issueComments
                .Where(c => c.HasVerifiedMarker(CommentMarkers.GateWontDo))
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefault();
            if (gateRejection?.CreatedAt > analysisTime)
            {
                forceRefreshAnalysis = true;
                stalenessSignal = "gate_rejection";
            }
            else if (gateWontDo?.CreatedAt > analysisTime)
            {
                forceRefreshAnalysis = true;
                stalenessSignal = "gate_wont_do";
            }
            // Agent-error-since check (1F-001): if the agent errored since the last analysis,
            // force a fresh analysis run. Uses the work item client to query the DB via the API.
            // Note: checked after the if/else-if chain so forceRefreshAnalysis is guaranteed false here.
        }

        // analysisComment is not null (not existingAnalysis is not null) — preserves the intent
        // that GetStalenessAsync is only called when a source analysis comment actually exists.
        if (!forceRefreshAnalysis && _workItemClient is not null && analysisComment is not null)
        {
            try
            {
                var staleness = await _workItemClient.GetStalenessAsync(
                    issueIdentifier.Value, issueProviderId.Value, analysisTime, ct);
                if (staleness?.HasAgentErrorSince == true)
                {
                    forceRefreshAnalysis = true;
                    stalenessSignal = "agent_error_since";
                }
            }
            catch (Exception ex)
            {
                // Non-fatal: if the staleness check fails, proceed without forcing refresh.
                Serilog.Log.Warning(ex,
                    "DispatchInfrastructure: agent-error staleness check failed for {IssueIdentifier}; proceeding without refresh",
                    issueIdentifier);
            }
        }

        return (existingAnalysis, forceRefreshAnalysis, stalenessSignal);
    }

    /// <summary>
    /// The comments a run may read. Asks the tracker only when somebody outside the repository wrote the issue or a
    /// comment, and after both were read, so that an edit made in between shows.
    /// </summary>
    private static async Task<IReadOnlyList<IssueComment>> KeepAcceptedAsync(
        IIssueProvider issueProvider, IssueDetail issue, IReadOnlyList<IssueComment> comments, DateTimeOffset? acceptedAt,
        CancellationToken ct)
    {
        if (issue.IsAuthorVerified && comments.All(c => c.IsVerified != false))
            return comments;
        if (await issueProvider.GetAcceptanceAsync(issue.Identifier, ct) is not { } acceptance)
            return comments;
        if (!issue.IsAuthorVerified && acceptance.Refusal(acceptedAt) is { } refusal)
            throw new IssueNotAcceptedException(refusal);

        var kept = comments.Where(c => c.IsVerified != false || acceptance.Covers(c, acceptedAt)).ToList();
        if (kept.Count < comments.Count)
            Serilog.Log.Information(
                "Issue {IssueIdentifier}: left out {CommentCount} comment(s) by authors outside the repository, written after the issue was accepted",
                issue.Identifier, comments.Count - kept.Count);
        return kept;
    }

    /// <summary>
    /// Extracts image references from an issue body and its comments.
    /// Virtual so that test subclasses can override it to simulate extraction failure
    /// without requiring <see cref="IssueImageExtractor"/> to be mockable.
    /// </summary>
    protected virtual IReadOnlyList<ImageReference> ExtractImages(
        string description,
        IReadOnlyList<IssueComment> comments,
        IssueIdentifier issueIdentifier)
    {
        return new IssueImageExtractor().Extract(description, comments, issueIdentifier, ImageSourceKind.Issue);
    }

    /// <summary>
    /// Holds the pre-fetched issue context needed to build a <see cref="JobAssignmentMessage"/>
    /// or a <see cref="DispatchPreparationResult"/>. Produced by <see cref="BuildIssueContextAsync"/>.
    /// </summary>
    internal sealed record IssueContextResult(
        IssueDetail IssueDetail,
        ParsedIssue ParsedIssue,
        IReadOnlyList<IssueComment> IssueComments,
        string? ExistingAnalysis,
        bool ForceRefreshAnalysis,
        string? StalenessSignal,
        int RefreshCount);

    // ── Consolidated Dispatch Preparation ─────────────────────────────────────────

    /// <summary>
    /// Consolidated dispatch preparation logic used by <see cref="DispatchOrchestrationService"/>.
    /// <para>
    /// Performs the full shared sequence: resolve quality gates → resolve reviewers →
    /// build issue context → prepare provider configs → resolve pipeline configuration →
    /// evaluate staleness signals.
    /// </para>
    /// </summary>
    /// <returns>
    /// A tuple containing all resolved dispatch artifacts, or <c>null</c> if issue context
    /// building failed (provider config not found).
    /// </returns>
    internal virtual async Task<(
        IReadOnlyList<QualityGateConfiguration> QualityGates,
        IReadOnlyList<ReviewerConfiguration> Reviewers,
        IssueContextResult IssueContext,
        IReadOnlyList<ProviderConfig> ProviderConfigs,
        PipelineConfiguration Config,
        bool ForceRefresh,
        string? StalenessSignal,
        int RefreshCount)?> PrepareDispatchCoreAsync(
        DispatchCoreRequest request,
        CancellationToken ct)
    {
        var issueIdentifier = request.IssueIdentifier;
        var issueProviderId = request.IssueProviderId;
        var repoProviderId = request.RepoProviderId;
        var brainProviderId = request.BrainProviderId;
        var pipelineProviderId = request.PipelineProviderId;
        var project = request.Project;
        var logger = request.Logger;
        // ── Step 1: Resolve quality gate and reviewer configurations from the stack labels (claim only) ──
        IReadOnlyList<QualityGateConfiguration> resolvedQgcs = request.StackLabels is { } stackLabels
            ? await Resolution.ResolveQualityGatesAsync(stackLabels, ct)
            : [];
        IReadOnlyList<ReviewerConfiguration> resolvedReviewerConfigs = request.StackLabels is { } reviewerLabels
            ? await Resolution.ResolveReviewersAsync(reviewerLabels, ct)
            : [];

        // ── Step 2: Build issue context (pre-fetch details, comments, basic staleness) ──
        // A review is about a pull request, so its context comes from the pull request, never from the tracker.
        var issueContext = request.PullRequest is { } pullRequest
            ? BuildPullRequestContext(pullRequest)
            : await BuildIssueContextAsync(issueIdentifier, issueProviderId, ct, request.NewestComments,
                request.OnlyAccepted, request.AcceptedAt);
        if (issueContext is null)
        {
            logger.Error("Issue provider config '{ConfigId}' not found", issueProviderId);
            return null;
        }

        // ── Step 3: Prepare provider configs and resolve pipeline configuration ──
        // Build raw configs first so BrainReadOnly is resolved before tokens are vended.
        // PipelineConfigurationResolver only reads the repo blacklist from provider configs;
        // vending (which adds Token/TokenExpiresAt and removes PrivateKeyBase64) does not change
        // the blacklist, so passing raw configs is safe.
        var rawConfigs = await BuildAgentProviderConfigsAsync(
            repoProviderId, request.AgentConfig, brainProviderId, pipelineProviderId, logger, ct);

        var config = await PipelineConfigurationResolver.ResolveAsync(
            Resolution.ConfigStore.LoadPipelineConfigAsync,
            Resolution.ConfigStore.LoadAllTemplatesAsync,
            project, repoProviderId, rawConfigs, ct);

        // Vend tokens: the repository token gets the run type's scope (only a run that pushes may write); the brain
        // config gets a read-only token when BrainReadOnly is resolved true.
        IReadOnlySet<string>? readOnlyConfigIds = config.BrainReadOnly && !string.IsNullOrEmpty(brainProviderId)
            ? new HashSet<string>(StringComparer.Ordinal) { brainProviderId }
            : null;
        var vendedConfigs = await TokenVending.PrepareAgentConfigsAsync(
            rawConfigs, repoProviderId.Value, request.RepoTokenScope, ct, readOnlyConfigIds);

        // Append read-only clone configs for additional project repositories (unchanged path).
        IReadOnlyList<ProviderConfig> providerConfigs = vendedConfigs;
        if (request.AdditionalRepoProviderIds is not null)
        {
            var additionalConfigs = await ResolveAdditionalRepoConfigsAsync(
                request.AdditionalRepoProviderIds,
                excludedIds: [repoProviderId.Value, brainProviderId],
                logger, ct);
            var cloneConfigs = await TokenVending.PrepareReadOnlyCloneConfigsAsync(additionalConfigs, ct);
            providerConfigs = [.. vendedConfigs, .. cloneConfigs];
        }

        // ── Step 4: Carry forward staleness signals from issue context ──
        var forceRefresh = issueContext.ForceRefreshAnalysis;
        var stalenessSignal = issueContext.StalenessSignal;
        var refreshCount = issueContext.RefreshCount;

        // ── Step 4.5: Commit-count staleness (1F-001) ──
        if (!forceRefresh && issueContext.ExistingAnalysis is not null && config.AnalysisCommitThreshold > 0)
        {
            // rawConfigs, not providerConfigs: the exchanged configs have no App private key, and this check creates a
            // provider in this process.
            (forceRefresh, stalenessSignal) = await CheckCommitCountStalenessAsync(
                issueContext, repoProviderId, rawConfigs, config.AnalysisCommitThreshold, request.Logger, ct);
        }

        return (resolvedQgcs, resolvedReviewerConfigs, issueContext, providerConfigs, config,
            forceRefresh, stalenessSignal, refreshCount);
    }

    /// <summary>
    /// Checks whether enough commits have landed since the last analysis to force a refresh.
    /// Extracted from <see cref="PrepareDispatchCoreAsync"/> to reduce cognitive complexity (S3776).
    /// Returns the updated (forceRefresh, stalenessSignal) pair.
    /// </summary>
    internal async Task<(bool ForceRefresh, string? StalenessSignal)> CheckCommitCountStalenessAsync(
        IssueContextResult issueContext,
        ProviderConfigId repoProviderId,
        IReadOnlyList<ProviderConfig> providerConfigs,
        int analysisCommitThreshold,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var repoConfig = providerConfigs.FirstOrDefault(c => c.Id == repoProviderId.Value);
            if (repoConfig is null) return (false, null);

            await using var repoProvider = ProviderFactory.CreateRepositoryProvider(repoConfig);
            if (repoProvider is not Pipeline.Interfaces.IRepositoryAnalyticsProvider analyticsProvider)
                return (false, null);

            var latestAnalysisComment = issueContext.IssueComments
                .Where(c => c.HasVerifiedMarker(CommentMarkers.AnalysisHeader))
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefault();

            if (latestAnalysisComment is null) return (false, null);

            var commitCount = await analyticsProvider.GetCommitCountSinceAsync(
                AnalysisCommentTime.Of(latestAnalysisComment, DateTime.UtcNow), ct);
            if (commitCount >= analysisCommitThreshold)
                return (true, "commit_threshold");

            return (false, null);
        }
        catch (Exception ex)
        {
            logger.Warning(ex,
                "DispatchInfrastructure: commit-count staleness check failed; proceeding without refresh");
            return (false, null);
        }
    }
}
