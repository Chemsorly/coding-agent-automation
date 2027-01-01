using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.SignalR;

namespace CodingAgent.AgentGateway;

public sealed partial class AgentHub
{
    // ── Decomposition issue operations (proxied through orchestrator) ──

    /// <summary>
    /// Creates a new issue via the run's configured <see cref="IIssueProvider"/>.
    /// Called by the agent's <c>OrchestratorProxy.CreateIssueAsync</c>.
    /// Only a decomposition run may call it (see <see cref="RefuseIssueCreationOutsideDecompositionAsync"/>).
    /// Agent-supplied labels are filtered through <see cref="AgentLabels.FilterForIssueCreation"/>:
    /// only <c>agent:next</c>, <c>agent:generated</c>, and non-agent labels are forwarded.
    /// All other <c>agent:*</c> labels (including <c>agent:epic-approved</c>) are dropped.
    /// </summary>
    [RequiresActiveJob]
    public async Task<CreatedIssueResult> RequestCreateIssue(JobId jobId, string title, string body, IReadOnlyList<string> labels)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(labels);

        await RefuseIssueCreationOutsideDecompositionAsync(jobId);

        var filteredLabels = FilterLabelsForIssueCreation(labels, jobId.Value);
        var run = _facade.GetRun(jobId);
        if (run is null)
            _logger.Debug("No in-memory run for job {JobId}; a created issue is not linked to an epic", jobId.Value);
        return await ExecuteWithIssueProviderAsync<CreatedIssueResult>(jobId.Value, "create issue",
            async (provider, ct) =>
            {
                var created = await provider.CreateIssueAsync(title, body, filteredLabels, ct);
                // Same tracker as the epic: the provider that created the issue also links it.
                await TryLinkSubIssueToEpicAsync(run, provider, created, jobId);
                return created;
            });
    }

    /// <summary>
    /// Creates a new issue via a specific issue provider (for cross-repo decomposition routing).
    /// Called by the agent's <c>OrchestratorProxy.CreateIssueForProviderAsync</c> when the
    /// decomposed issue's <c>targetRepository</c> resolves to a different template's issue provider.
    /// Only a decomposition run may call it (see <see cref="RefuseIssueCreationOutsideDecompositionAsync"/>).
    /// Agent-supplied labels are filtered through <see cref="AgentLabels.FilterForIssueCreation"/>:
    /// only <c>agent:next</c>, <c>agent:generated</c>, and non-agent labels are forwarded.
    /// All other <c>agent:*</c> labels (including <c>agent:epic-approved</c>) are dropped.
    /// </summary>
    [RequiresActiveJob]
    public async Task<CreatedIssueResult> RequestCreateIssueForProvider(
        JobId jobId, string issueProviderConfigId, string title, string body, IReadOnlyList<string> labels)
    {
        ArgumentNullException.ThrowIfNull(issueProviderConfigId);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(labels);

        await RefuseIssueCreationOutsideDecompositionAsync(jobId);

        var (run, issueConfig) = await LoadProviderForCrossRepoAsync(jobId, issueProviderConfigId, "routing");

        var filteredLabels = FilterLabelsForIssueCreation(labels, jobId.Value);
        await using var issueProvider = _facade.CreateIssueProvider(issueConfig);
        try
        {
            // TODO: Thread a SignalR connection-lifetime CancellationToken here instead of CancellationToken.None.
            // A SignalR disconnect will not be observed until this await completes. Tracked in LoadProviderForCrossRepoAsync.
            var created = await issueProvider.CreateIssueAsync(title, body, filteredLabels, CancellationToken.None);
            // The epic's tracker may differ from the tracker the issue was created in (project epic).
            var epicProvider = issueProviderConfigId == run.IssueProviderConfigId ? issueProvider : null;
            await TryLinkSubIssueToEpicAsync(run, epicProvider, created, jobId);
            return created;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "RequestCreateIssueForProvider failed for job {JobId}, provider {ProviderId}",
                jobId.Value, issueProviderConfigId);
            throw new HubException($"Failed to create issue for job {jobId.Value} via provider {issueProviderConfigId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Refuses issue creation unless the job is a decomposition run: the only caller is the step that creates the
    /// sub-issues of a plan a person approved (<c>CreateSubIssuesStep</c>). Any other run, triage included, could
    /// otherwise create <c>agent:next</c> work that no person asked for. The in-memory run decides when there is one
    /// (it tells the phases apart, and only phase 2 creates issues); otherwise the work item's task type does. Fails
    /// closed when neither is found.
    /// </summary>
    private async Task RefuseIssueCreationOutsideDecompositionAsync(JobId jobId)
    {
        string? refusal;
        if (_facade.GetRun(jobId) is { } run)
        {
            refusal = run.RunType == PipelineRunType.Decomposition ? null : $"Job {jobId.Value} is a {Describe(run.RunType)} run";
        }
        else
        {
            WorkItemRunRecord? record;
            try
            {
                record = await _facade.GetWorkItemRunRecordAsync(jobId, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex, "Issue creation for job {JobId}: the work item could not be read", jobId.Value);
                // "Failed to ..." marks the error as transient for the agent's retry pipeline.
                throw new HubException($"Failed to verify the run type of job {jobId.Value}: the work item store is unavailable");
            }

            refusal = record switch
            {
                null => $"No active run or work item found for job {jobId.Value}",
                { TaskType: WorkItemTaskType.Decomposition } => null,
                _ => $"Job {jobId.Value} is a {record.TaskType.ToString().ToLowerInvariant()} run",
            };
        }

        if (refusal is null)
            return;

        _logger.Warning("Issue creation refused: {Refusal}; only a decomposition run may create issues", refusal);
        throw new HubException($"{refusal}; only a decomposition run may create issues");

        static string Describe(PipelineRunType runType) => runType == PipelineRunType.DecompositionAnalysis
            ? "decomposition analysis"
            : runType.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// Best-effort: links an issue that a decomposition run just created to the run's epic as a native sub-issue
    /// (<see cref="IIssueProvider.AddSubIssueAsync"/>). Never throws: a failed link must not fail the creation,
    /// because the agent would retry it and create a duplicate. Only <see cref="PipelineRunType.Decomposition"/>
    /// runs link.
    /// </summary>
    /// <param name="epicProvider">A provider for the epic's tracker, or null to create one from the run's issue provider config.</param>
    private async Task TryLinkSubIssueToEpicAsync(
        PipelineRun? run, IIssueProvider? epicProvider, CreatedIssueResult created, JobId jobId)
    {
        if (run is null || run.RunType != PipelineRunType.Decomposition || string.IsNullOrEmpty(created.Url))
            return;

        // A local copy: the local function below cannot see that run is not null here (CS8602).
        var epicIdentifier = run.IssueIdentifier;

        try
        {
            if (epicProvider is not null)
            {
                await LinkAsync(epicProvider);
                return;
            }

            var epicConfig = await _facade.GetProviderConfigByIdAsync(
                run.IssueProviderConfigId, ProviderKind.Issue, CancellationToken.None);
            if (epicConfig is null)
            {
                _logger.Warning("Epic tracker config {ProviderId} not found; sub-issue {SubIssueUrl} not linked (job {JobId})",
                    run.IssueProviderConfigId, created.Url, jobId.Value);
                return;
            }

            await using var ownedProvider = _facade.CreateIssueProvider(epicConfig);
            await LinkAsync(ownedProvider);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Could not link sub-issue {SubIssueUrl} to epic {EpicIdentifier} (job {JobId}); the sub-issue is kept",
                created.Url, epicIdentifier.Value, jobId.Value);
        }

        async Task LinkAsync(IIssueProvider provider)
        {
            var linked = await provider.AddSubIssueAsync(epicIdentifier, created.Url, CancellationToken.None);
            if (linked)
                _logger.Information("Linked sub-issue {SubIssueUrl} to epic {EpicIdentifier} (job {JobId})",
                    created.Url, epicIdentifier.Value, jobId.Value);
            else
                _logger.Debug("Issue provider has no native sub-issues; {SubIssueUrl} not linked (job {JobId})",
                    created.Url, jobId.Value);
        }
    }

    /// <summary>
    /// Lists open issues via a specific issue provider (for cross-repo deduplication in project epic reruns).
    /// Called by the agent's <c>OrchestratorProxy.ListOpenIssuesForProviderAsync</c> when
    /// <c>DecompositionStep</c> reads already-created sub-issues from template trackers.
    /// Applies the same scope check as <see cref="RequestCreateIssueForProvider"/>: the run's own
    /// tracker is always permitted; a different tracker requires a project epic in scope.
    /// </summary>
    [RequiresActiveJob]
    public async Task<PagedResult<IssueSummary>> RequestListOpenIssuesForProvider(
        JobId jobId, string issueProviderConfigId, int page, int pageSize, IReadOnlyList<string>? labels)
    {
        ArgumentNullException.ThrowIfNull(issueProviderConfigId);

        var (_, issueConfig) = await LoadProviderForCrossRepoAsync(jobId, issueProviderConfigId, "listing");

        await using var issueProvider = _facade.CreateIssueProvider(issueConfig);
        try
        {
            return await OutsideText.FilterAsync(issueProvider,
                await issueProvider.ListOpenIssuesAsync(page, pageSize, labels, CancellationToken.None), _logger, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "RequestListOpenIssuesForProvider failed for job {JobId}, provider {ProviderId}",
                jobId.Value, issueProviderConfigId);
            throw new HubException($"Failed to list open issues for job {jobId.Value} via provider {issueProviderConfigId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Lists closed issues via a specific issue provider, as context for a triage.
    /// Called by the agent's <c>OrchestratorProxy.ListClosedIssuesForProviderAsync</c>.
    /// Applies the same scope check as <see cref="RequestCreateIssueForProvider"/>.
    /// </summary>
    [RequiresActiveJob]
    public async Task<PagedResult<IssueSummary>> RequestListClosedIssuesForProvider(
        JobId jobId, string issueProviderConfigId, int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since)
    {
        ArgumentNullException.ThrowIfNull(issueProviderConfigId);

        var (_, issueConfig) = await LoadProviderForCrossRepoAsync(jobId, issueProviderConfigId, "listing");

        await using var issueProvider = _facade.CreateIssueProvider(issueConfig);
        try
        {
            // Context only, so an unknown author reads as unverified instead of costing a request
            return await OutsideText.FilterAsync(issueProvider,
                await issueProvider.ListClosedIssuesAsync(page, pageSize, labels, since, lookUpAuthors: false, CancellationToken.None),
                _logger, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "RequestListClosedIssuesForProvider failed for job {JobId}, provider {ProviderId}",
                jobId.Value, issueProviderConfigId);
            throw new HubException($"Failed to list closed issues for job {jobId.Value} via provider {issueProviderConfigId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Filters agent-supplied labels for issue creation. Keeps <c>agent:next</c>,
    /// <c>agent:generated</c>, and non-agent labels. Drops all other <c>agent:*</c> labels
    /// (including <c>agent:epic-approved</c>, <c>agent:epic</c>, and status labels such as
    /// <c>agent:state:done</c> and <c>agent:state:in-progress</c>) and logs a warning for each dropped label.
    /// </summary>
    private IReadOnlyList<string> FilterLabelsForIssueCreation(IReadOnlyList<string> labels, string jobId)
    {
        var filtered = AgentLabels.FilterForIssueCreation(labels);

        // Log a warning for every label that was removed.
        // TODO: The warning loop below duplicates the classification logic of FilterForIssueCreation
        // (re-checking All.Contains / AllowedOnCreation.Contains independently). If FilterForIssueCreation
        // changes its rules the logged warnings will silently drift from the set of actually-dropped labels.
        // A simpler and more maintainable approach is to log labels.Except(filtered) which is guaranteed to
        // stay in sync: foreach (var dropped in labels.Except(filtered)) _logger.Warning(...).
        foreach (var label in labels.Where(l => !string.IsNullOrEmpty(l) && AgentLabels.All.Contains(l) && !AgentLabels.AllowedOnCreation.Contains(l)))
        {
            _logger.Warning(
                "RequestCreateIssue: dropping disallowed agent label '{Label}' from issue creation (job {JobId})",
                label, jobId);
        }

        return filtered;
    }

    /// <summary>
    /// Resolves the active run and the named issue provider config, then verifies that the provider
    /// is in scope for the job (own tracker is always allowed; a different tracker requires a project
    /// epic — see <see cref="IsInProjectEpicScopeAsync"/>).
    /// </summary>
    /// <param name="operationDescription">Short label used in error messages, e.g. "routing" or "listing".</param>
    /// <returns>The active run and the resolved provider config.</returns>
    /// <exception cref="HubException">Thrown when the run is not found, the provider config is missing,
    /// or the provider is outside the job's project-epic scope.</exception>
    private async Task<(PipelineRun Run, ProviderConfig IssueConfig)> LoadProviderForCrossRepoAsync(
        JobId jobId, string issueProviderConfigId, string operationDescription)
    {
        var run = _facade.GetRun(jobId);
        if (run is null)
            throw new HubException($"No active run found for job {jobId.Value}");

        // TODO: Thread a SignalR connection-lifetime CancellationToken through these async I/O calls
        // instead of CancellationToken.None. A disconnect during scope-check will not be observed
        // until the awaits complete. Applies to LoadProviderConfigsAsync, GetProjectByIdAsync, and
        // LoadTemplatesForProjectAsync (via IsInProjectEpicScopeAsync).
        var issueConfigs = await _facade.LoadProviderConfigsAsync(ProviderKind.Issue, CancellationToken.None);
        var issueConfig = issueConfigs.TryGetProviderConfig(issueProviderConfigId);
        if (issueConfig is null)
            throw new HubException($"Issue provider config '{SanitizeForLog(issueProviderConfigId)}' not found for cross-repo {operationDescription} in job {jobId.Value}");

        // Scope check: the run's own tracker is always in scope. Any other tracker is in scope only for
        // a project epic (see IsInProjectEpicScopeAsync); a repo epic, or a run without a project, may
        // only use its own tracker.
        if (issueProviderConfigId != run.IssueProviderConfigId
            && !await IsInProjectEpicScopeAsync(run, issueProviderConfigId))
        {
            throw new HubException($"Provider '{SanitizeForLog(issueProviderConfigId)}' is not in the scope of job {jobId.Value}: only a project epic may access the trackers of its project's templates");
        }

        return (run, issueConfig);
    }

    /// <summary>
    /// Whether <paramref name="run"/> may access a tracker other than its own. Only a project epic's
    /// decomposition may: a <see cref="PipelineRunType.Decomposition"/> run bound to its project's
    /// epic tracker, operating in the tracker of an enabled template of that project.
    /// Other runs bound to the same tracker may not.
    /// </summary>
    private async Task<bool> IsInProjectEpicScopeAsync(PipelineRun run, string issueProviderConfigId)
    {
        // A triage reads the open issues of every enabled tracker of its project (it can never create issues:
        // RefuseIssueCreationOutsideDecompositionAsync runs before this check).
        if (run.RunType == PipelineRunType.Triage && !string.IsNullOrEmpty(run.ProjectId))
        {
            var projectTemplates = await _facade.LoadTemplatesForProjectAsync(run.ProjectId, CancellationToken.None);
            return projectTemplates.Any(t => t.Enabled && t.IssueProviderId == issueProviderConfigId);
        }

        if (run.RunType != PipelineRunType.Decomposition || string.IsNullOrEmpty(run.ProjectId))
            return false;

        var project = await _facade.GetProjectByIdAsync(run.ProjectId, CancellationToken.None);
        if (project is null || !project.IsEpicTracker(run.IssueProviderConfigId))
            return false;

        var templates = await _facade.LoadTemplatesForProjectAsync(run.ProjectId, CancellationToken.None);
        return templates.Any(t => t.Enabled && t.IssueProviderId == issueProviderConfigId);
    }

    /// <summary>
    /// Lists open issues with optional label filtering via the run's configured <see cref="IIssueProvider"/>.
    /// Called by the agent's <c>OrchestratorProxy.ListOpenIssuesAsync</c>.
    /// </summary>
    [RequiresActiveJob]
    public async Task<PagedResult<IssueSummary>> RequestListOpenIssues(JobId jobId, int page, int pageSize, IReadOnlyList<string>? labels)
    {
        try
        {
            return await ExecuteWithIssueProviderAsync<PagedResult<IssueSummary>>(jobId.Value, "list open issues",
                async (provider, ct) => await OutsideText.FilterAsync(
                    provider, await provider.ListOpenIssuesAsync(page, pageSize, labels, ct), _logger, ct));
        }
        catch (HubException)
        {
            // TODO: If ProviderConfigResolver.ResolveRequiredAsync ever stops logging at Error for
            // the config-not-found path, this catch arm would silently swallow the diagnostic (the
            // HubException is re-thrown but no re-log is emitted here). Consider adding a narrowed
            // re-log if that internal contract cannot be relied upon.
            // (DotNetSpecialist/Correctness review — AgentHub.Decomposition.cs:220)
            //
            // ExecuteWithIssueProviderAsync or ResolveIssueProviderForRunAsync already logged this.
            // More precisely: ExecuteWithIssueProviderAsync logs at Error before re-throwing;
            // ResolveIssueProviderForRunAsync logs at Error for the "no active run" path; and
            // ProviderConfigResolver.ResolveRequiredAsync (called inside ResolveIssueProviderForRunAsync)
            // logs at Error for the config-not-found path before throwing InvalidOperationException,
            // which ResolveIssueProviderForRunAsync wraps as HubException(ex.Message) — so Error is
            // always emitted before the HubException surfaces here.
            // Re-throw unchanged so CreateSignalRPipeline's "Failed to " predicate fires.
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex,
                "RequestListOpenIssues unexpected failure for job {JobId} (page={Page}, pageSize={PageSize})",
                jobId.Value, page, pageSize);
            throw new HubException(
                $"RequestListOpenIssues failed for job {jobId.Value} (page={page}, pageSize={pageSize}): {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Lists closed issues with optional label filtering and date cutoff via the run's configured <see cref="IIssueProvider"/>.
    /// Called by the agent's <c>OrchestratorProxy.ListClosedIssuesAsync</c> during decomposition runs
    /// to include recently-closed sibling issues in agent context.
    /// </summary>
    [RequiresActiveJob]
    public async Task<PagedResult<IssueSummary>> RequestListClosedIssues(JobId jobId, int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since)
    {
        try
        {
            return await ExecuteWithIssueProviderAsync<PagedResult<IssueSummary>>(jobId.Value, "list closed issues",
                async (provider, ct) => await OutsideText.FilterAsync(
                    provider, await provider.ListClosedIssuesAsync(page, pageSize, labels, since, ct), _logger, ct));
        }
        catch (HubException)
        {
            // ExecuteWithIssueProviderAsync or ResolveIssueProviderForRunAsync already logged this.
            // Re-throw unchanged so CreateSignalRPipeline's "Failed to " predicate fires.
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex,
                "RequestListClosedIssues unexpected failure for job {JobId} (page={Page}, pageSize={PageSize})",
                jobId.Value, page, pageSize);
            throw new HubException(
                $"RequestListClosedIssues failed for job {jobId.Value} (page={page}, pageSize={pageSize}): {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Gets full issue details by identifier via the run's configured <see cref="IIssueProvider"/>.
    /// Called by the agent's <c>OrchestratorProxy.GetIssueAsync</c>.
    /// Logs a warning when the requested identifier differs from the run's own issue (audit trail for 1G-006).
    /// </summary>
    [RequiresActiveJob]
    public async Task<IssueDetail> RequestGetIssue(JobId jobId, string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        // Security audit (1G-006): log when an agent reads an issue other than its own.
        // This is not blocked — decomposition and cross-repo workflows legitimately read
        // related issues — but it is logged at Debug level for auditability.
        var run = _facade.GetRun(jobId);
        if (run is not null
            && !string.IsNullOrEmpty(run.IssueIdentifier)
            && !string.Equals(identifier, run.IssueIdentifier, StringComparison.Ordinal))
        {
            _logger.Debug(
                "RequestGetIssue: agent {AgentId} reading issue '{RequestedIdentifier}' " +
                "(own issue: '{OwnIdentifier}', job {JobId})",
                SanitizeForLog(run.AgentId), SanitizeForLog(identifier), SanitizeForLog(run.IssueIdentifier), jobId.Value);
        }

        try
        {
            return await ExecuteWithIssueProviderAsync<IssueDetail>(jobId.Value, $"get issue '{identifier}'",
                async (provider, ct) => await ReadableAsync(jobId, provider, await provider.GetIssueAsync(identifier, ct), ct));
        }
        catch (HubException)
        {
            // ExecuteWithIssueProviderAsync or ResolveIssueProviderForRunAsync /
            // ProviderConfigResolver.ResolveRequiredAsync already logged this at Error.
            // Re-throw unchanged so CreateSignalRPipeline's "Failed to " predicate fires.
            throw;
        }
        catch (Exception ex)
        {
            // Non-HubException paths: genuinely unexpected failures not covered by the inner helpers.
            _logger.Error(ex,
                "RequestGetIssue unexpected failure for job {JobId}, identifier '{Identifier}'",
                jobId.Value, SanitizeForLog(identifier));
            throw new HubException(
                $"RequestGetIssue failed for job {jobId.Value}, identifier '{SanitizeForLog(identifier)}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Lists all comments on an issue via the run's configured <see cref="IIssueProvider"/>.
    /// Called by the agent's <c>OrchestratorProxy.ListCommentsAsync</c>.
    /// </summary>
    [RequiresActiveJob]
    public async Task<IReadOnlyList<IssueComment>> RequestListComments(JobId jobId, string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        try
        {
            return await ExecuteWithIssueProviderAsync<IReadOnlyList<IssueComment>>(jobId.Value, $"list comments for issue '{identifier}'",
                async (provider, ct) => await ReadableAsync(jobId, provider, identifier, await provider.ListCommentsAsync(identifier, ct), ct));
        }
        catch (HubException)
        {
            // ExecuteWithIssueProviderAsync or ResolveIssueProviderForRunAsync already logged this.
            // Re-throw unchanged so CreateSignalRPipeline's "Failed to " predicate fires.
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex,
                "RequestListComments unexpected failure for job {JobId}, identifier '{Identifier}'",
                jobId.Value, SanitizeForLog(identifier));
            throw new HubException(
                $"RequestListComments failed for job {jobId.Value}, identifier '{SanitizeForLog(identifier)}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Updates an existing comment by ID via the run's configured <see cref="IIssueProvider"/>.
    /// Called by the agent's <c>OrchestratorProxy.UpdateCommentAsync</c> to refresh the analysis, plan or triage
    /// comment it posted on its own issue.
    /// The issue is the run's own, never the caller's: an <paramref name="issueId"/> that names another issue is
    /// refused. The provider then edits the comment only if it is on that issue and the pipeline's own account wrote it.
    /// </summary>
    [RequiresActiveJob]
    public async Task RequestUpdateComment(JobId jobId, string issueId, string commentId, string body)
    {
        ArgumentNullException.ThrowIfNull(issueId);
        ArgumentNullException.ThrowIfNull(commentId);
        ArgumentNullException.ThrowIfNull(body);

        var ownIssue = await ResolveOwnIssueIdentifierAsync(jobId);
        if (!string.Equals(issueId, ownIssue, StringComparison.Ordinal))
        {
            _logger.Warning(
                "RequestUpdateComment refused for job {JobId}: issue '{RequestedIssue}' is not the run's issue '{OwnIssue}'",
                jobId.Value, SanitizeForLog(issueId), SanitizeForLog(ownIssue));
            throw new HubException($"Job {jobId.Value} may only update comments on its own issue");
        }

        await ExecuteWithIssueProviderAsync(jobId.Value, $"update comment '{commentId}' on issue '{ownIssue}'",
            (provider, ct) =>
            {
                // No paramName: this lambda's parameters are (provider, ct); the message names the comment ID.
                if (!long.TryParse(commentId, out var parsedCommentId))
                    throw new ArgumentException(
                        $"Invalid comment identifier: '{commentId}'. Expected a numeric comment ID.");
                return provider.UpdateCommentAsync(ownIssue, parsedCommentId, body, ct);
            });
    }

    /// <summary>
    /// The run's own issue: the in-memory run's, or the work item's when this replica holds no run.
    /// </summary>
    /// <exception cref="HubException">Neither the run nor its work item is found.</exception>
    private async Task<string> ResolveOwnIssueIdentifierAsync(JobId jobId)
    {
        if (_facade.GetRun(jobId) is { } run)
            return run.IssueIdentifier;

        var meta = await _facade.GetWorkItemIssueMetadataAsync(jobId, CancellationToken.None);
        return meta?.IssueIdentifier
            ?? throw new HubException($"No active run or work item found for job {jobId.Value}");
    }

    /// <summary>
    /// The issue as the run may read it. Its own issue must still be as a person accepted it: the run cannot work without
    /// the text, so a refusal fails the call. Any other issue is context and comes without a text nobody accepted.
    /// </summary>
    private async Task<IssueDetail> ReadableAsync(JobId jobId, IIssueProvider provider, IssueDetail issue, CancellationToken ct)
    {
        if (issue.IsAuthorVerified)
            return issue;

        var record = await _facade.GetWorkItemRunRecordAsync(jobId, ct);
        if (!string.Equals(record?.IssueIdentifier, issue.Identifier, StringComparison.Ordinal))
            return await OutsideText.FilterAsync(provider, issue, _logger, ct);

        var acceptance = await provider.GetAcceptanceAsync(issue.Identifier, ct);
        return acceptance?.Refusal(record!.AcceptedAt) is { } refusal ? throw new IssueNotAcceptedException(refusal) : issue;
    }

    /// <summary>The comments as the run may read them: without those by outside authors that no person accepted.</summary>
    private async Task<IReadOnlyList<IssueComment>> ReadableAsync(
        JobId jobId, IIssueProvider provider, string identifier, IReadOnlyList<IssueComment> comments, CancellationToken ct)
    {
        if (comments.All(c => c.IsVerified != false) || await provider.GetAcceptanceAsync(identifier, ct) is not { } acceptance)
            return comments;

        var record = await _facade.GetWorkItemRunRecordAsync(jobId, ct);
        var acceptedAt = string.Equals(record?.IssueIdentifier, identifier, StringComparison.Ordinal) ? record!.AcceptedAt : null;
        return comments.Where(c => c.IsVerified != false || acceptance.Covers(c, acceptedAt)).ToList();
    }
}
