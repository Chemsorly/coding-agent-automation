using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Notifications;
using Microsoft.AspNetCore.SignalR;
using ILogger = Serilog.ILogger;

namespace CodingAgent.AgentGateway;

/// <summary>Triage operations of the agent hub.</summary>
public interface IHubTriageOperations
{
    /// <summary>
    /// Records the result an agent reports for its own triage run. The triage is found from the run's
    /// WorkItem record, never from what the agent sends.
    /// </summary>
    Task RecordResultAsync(JobId jobId, string resultJson, CancellationToken ct);

    /// <summary>
    /// True when the job is a triage run. Fails closed: a job whose run and WorkItem cannot be found counts as
    /// a triage run, so callers that refuse triage runs refuse it too.
    /// </summary>
    Task<bool> IsTriageRunAsync(JobId jobId, CancellationToken ct);
}

/// <inheritdoc cref="IHubTriageOperations"/>
public sealed class HubTriageOperations : IHubTriageOperations
{
    private readonly IAgentHubFacade _facade;
    private readonly ITriageStore _store;
    private readonly ILogger _logger;
    private readonly INotificationPublisher? _notifications;

    public HubTriageOperations(IAgentHubFacade facade, ITriageStore store, ILogger logger,
        INotificationPublisher? notifications = null)
    {
        ArgumentNullException.ThrowIfNull(facade);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _facade = facade;
        _store = store;
        _logger = logger;
        _notifications = notifications;
    }

    /// <inheritdoc/>
    public async Task RecordResultAsync(JobId jobId, string resultJson, CancellationToken ct)
    {
        var record = await _facade.GetWorkItemRunRecordAsync(jobId, ct);
        if (record is null || record.TaskType != WorkItemTaskType.Triage)
        {
            _logger.Warning("ReportTriageResult refused for job {JobId}: it is not a triage run", jobId.Value);
            throw new HubException($"Job {jobId.Value} is not a triage run");
        }

        if (record.ProjectId is not { } projectId)
            throw new HubException($"Triage job {jobId.Value} has no project");

        var parsed = TriageResultParser.Parse(resultJson);
        if (parsed.Result is null)
        {
            _logger.Warning("ReportTriageResult refused for job {JobId}: {Error}", jobId.Value, parsed.Error);
            throw new HubException($"The triage result of job {jobId.Value} could not be read: {parsed.Error}");
        }

        // Validate again here: the agent pod's validation is not a boundary the stored record can rely on
        var templates = (await _facade.LoadTemplatesForProjectAsync(projectId.ToString("D"), ct)).Where(t => t.Enabled).ToList();
        var executor = templates.FirstOrDefault(t => t.RepoProviderId == record.RepoProviderConfigId)?.Name;
        var validated = TriageResultValidator.Validate(parsed.Result, templates.Select(t => t.Name).ToList(), executor);
        if (validated.Result is null)
        {
            _logger.Warning("ReportTriageResult refused for job {JobId}: {Error}", jobId.Value, validated.Error);
            throw new HubException($"The triage result of job {jobId.Value} is not valid: {validated.Error}");
        }

        var run = _facade.GetRun(jobId);
        var report = new TriageResultReport
        {
            WorkItemId = jobId.Value,
            ProjectId = projectId.ToString("D"),
            Source = TriageConstants.IsOperatorTriage(record.IssueProviderConfigId) ? TriageSource.Operator : TriageSource.Issue,
            KeyProviderConfigId = record.IssueProviderConfigId,
            KeyIdentifier = record.IssueIdentifier,
            IssueTitle = run?.IssueTitle,
            IssueUrl = run?.IssueUrl,
            StartedAt = run?.StartedAtOffset ?? DateTimeOffset.UtcNow,
            Result = validated.Result,
        };

        try
        {
            var saved = await _store.RecordResultAsync(report, ct);
            _logger.Information(
                "Recorded triage result for job {JobId} on triage {TriageId}: {Verdict}, {Checks} checks, {Drafts} drafts",
                jobId.Value, saved.Id, validated.Result.Verdict, validated.Result.Investigated.Count, validated.Result.Drafts.Count);
            PublishTriageNotification(saved, run?.ProjectName);
        }
        catch (InvalidOperationException ex)
        {
            _logger.Error(ex, "ReportTriageResult failed for job {JobId}", jobId.Value);
            throw new HubException($"The triage of job {jobId.Value} could not be recorded: {ex.Message}");
        }
    }

    /// <summary>
    /// Spec 059 DD3: a recorded result that leaves the triage waiting for a person (NeedsReview or NeedsInput) publishes
    /// triage.needs_you. Never throws, so the InvalidOperationException catch around it cannot misreport a publish
    /// failure as a failed save.
    /// </summary>
    private void PublishTriageNotification(TriageRecord saved, string? projectName)
    {
        if (_notifications is null)
            return;
        try
        {
            if (NotificationEventFactory.ForTriage(saved, projectName, saved.UpdatedAt) is { } notification)
                _notifications.Publish(notification);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Triage {TriageId}: notification not published", saved.Id);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> IsTriageRunAsync(JobId jobId, CancellationToken ct)
    {
        if (_facade.GetRun(jobId) is { } run)
            return run.RunType == PipelineRunType.Triage;

        var record = await _facade.GetWorkItemRunRecordAsync(jobId, ct);
        return record is null || record.TaskType == WorkItemTaskType.Triage;
    }
}
