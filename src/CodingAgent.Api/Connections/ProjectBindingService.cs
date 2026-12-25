using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Connections;

/// <summary>
/// What an admin of a project sets on the repositories and the epic tracker of the project (spec 062 DD4). The routes hold
/// the connection lock.
/// </summary>
internal sealed class ProjectBindingService(IConfigurationStore store, TemplateSaveServices templates, ConnectionLog log)
{
    private const string NotFoundText = "This repository does not exist in the project. Reload the page.";

    /// <summary>Saves the binding of a repository through the normal template save, so every rule of that save holds.</summary>
    public async Task<IResult> SaveBindingAsync(
        string projectId, string templateId, UiRepositoryBinding binding, IUserAccess access, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (Find(state, projectId, templateId) is not ({ } project, { } stored))
            return TypedResults.NotFound(NotFoundText);
        var (labels, invalid) = StackLabelRules.Normalize(binding.StackLabels);
        if (invalid is not null)
            return TypedResults.BadRequest(invalid);

        LogForeign(binding.BrainId, stored.BrainProviderId, state, project, access, isGlobalAllowed: true);
        if (OwnedOnlyRefusal(ConnectionField.Ci, binding.CiId, stored.PipelineProviderId, state, project, access) is { } refused)
            return TypedResults.BadRequest(refused);

        var template = stored with
        {
            BrainProviderId = state.StoredId(binding.BrainId),
            BrainReadOnly = binding.BrainReadOnly,
            PipelineProviderId = state.StoredId(binding.CiId),
            RequiredLabels = labels.Count == 0 ? null : labels,
            Enabled = access.IsGlobalAdmin || OwnsRepositoryAndTracker(stored, project.Id, state) ? binding.Enabled : stored.Enabled,
        };
        if (!access.IsGlobalAdmin && template.Enabled && !stored.Enabled
            && EpicTrackerRules.RepositoryTrackerRefusal(template.IssueProviderId, project.Id, state.Projects, state.Connections) is { } epics)
            return TypedResults.BadRequest(epics);
        return await ConfigEndpoints.SaveTemplate(project.Id, template, store, templates, access, ct);
    }

    /// <summary>Removes a repository whose repository connection the project owns. Its connections and runs stay.</summary>
    public async Task<IResult> RemoveAsync(string projectId, string templateId, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (Find(state, projectId, templateId) is not ({ } project, { } stored))
            return TypedResults.NotFound(NotFoundText);
        if (!ConnectionUseRules.IsOwnedBy(state.Connections.GetValueOrDefault(stored.RepoProviderId), project.Id))
            return TypedResults.BadRequest("Only a global admin can remove this repository, because the project does not own its repository connection.");
        await store.DeleteTemplateAsync(project.Id, new TemplateId(stored.Id), ct);
        return TypedResults.Ok();
    }

    public async Task<IResult> SetEpicTrackerAsync(string projectId, string? connectionId, IUserAccess access, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(projectId) is not { } project)
            return TypedResults.NotFound(NotFoundText);
        if (IsSame(connectionId, project.EpicIssueProviderId))
            return TypedResults.Ok();
        var refused = OwnedOnlyRefusal(ConnectionField.EpicTracker, connectionId, project.EpicIssueProviderId, state, project, access)
            ?? EpicTrackerRules.EpicTrackerRefusal(
                connectionId, project.Id, state.Projects, state.Connections, access.IsGlobalAdmin ? null : state.Templates);
        if (refused is not null)
            return TypedResults.BadRequest(refused);
        await store.SaveProjectAsync(project with { EpicIssueProviderId = state.StoredId(connectionId) }, ct);
        return TypedResults.Ok();
    }

    /// <summary>Whether a project admin decides if the repository is worked on: the project owns what the agents use there.</summary>
    public static bool OwnsRepositoryAndTracker(PipelineJobTemplate template, string projectId, ConnectionState state) =>
        ConnectionUseRules.IsOwnedBy(state.Connections.GetValueOrDefault(template.RepoProviderId), projectId)
        && ConnectionUseRules.IsOwnedBy(state.Connections.GetValueOrDefault(template.IssueProviderId), projectId);

    /// <summary>
    /// Why the project cannot choose this connection, or null: only the global admin gives a global one to a CI or epic
    /// tracker field. The stored value may stay, whoever set it.
    /// </summary>
    private string? OwnedOnlyRefusal(
        ConnectionField field, string? id, string? storedId, ConnectionState state, PipelineProject project, IUserAccess access)
    {
        if (string.IsNullOrEmpty(id) || IsSame(id, storedId))
            return null;
        LogForeign(id, storedId, state, project, access, isGlobalAllowed: false);
        // To these routes a global connection looks like one that does not exist.
        var own = state.Connections.Values.Where(c => ConnectionUseRules.IsOwnedBy(c, project.Id));
        return ConnectionUseRules.Refusal(field, id, project.Id, ConnectionUseRules.ById(own));
    }

    private void LogForeign(
        string? id, string? storedId, ConnectionState state, PipelineProject project, IUserAccess access, bool isGlobalAllowed)
    {
        if (string.IsNullOrEmpty(id) || IsSame(id, storedId) || !state.Connections.TryGetValue(id, out var connection)
            || ConnectionUseRules.IsOwnedBy(connection, project.Id) || (isGlobalAllowed && connection.OwnerProjectId is null))
            return;
        log.RequestRefused(ConnectionLog.ForeignConnection, UiNotificationEndpoints.CurrentUser(access), project.Id);
    }

    private static (PipelineProject? Project, PipelineJobTemplate? Template) Find(ConnectionState state, string projectId, string templateId)
    {
        var project = state.Project(projectId);
        var isIn = project?.TemplateIds.Contains(templateId, StringComparer.OrdinalIgnoreCase) == true;
        return (project, isIn ? state.Templates.FirstOrDefault(t => IsSame(t.Id, templateId)) : null);
    }

    private static bool IsSame(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
}
