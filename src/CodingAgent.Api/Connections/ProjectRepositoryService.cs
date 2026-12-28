using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Api.Connections;

/// <summary>
/// Adds a repository to a project: its connections and its template in one save, or nothing (spec 062 DD6). The providers
/// are asked before the lock is taken; under it the stored rows are read again.
/// </summary>
internal sealed class ProjectRepositoryService(
    IConfigurationStore store, IConnectionStore connections, ConnectionLock connectionLock, ConnectionProof proof, ConnectionLog log,
    IProviderFactory providers)
{
    /// <summary>Short enough that the names of its connections stay within their limit.</summary>
    private const int MaxNameLength = 100;

    /// <summary>The same for an ID that does not exist and for one the user may not use.</summary>
    internal const string NotFoundText = "The project or a connection you chose does not exist. Reload the page.";

    /// <summary>The stored template, or why nothing was stored.</summary>
    private sealed record Outcome(PipelineJobTemplate? Stored, IResult? Refused);

    public async Task<IResult> AddAsync(string projectId, UiAddRepositoryRequest request, IUserAccess access, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(projectId) is not { } project)
            return TypedResults.NotFound(NotFoundText);
        var (labels, invalid) = StackLabelRules.Normalize(request.StackLabels);
        if ((NameRefusal(request.Name) ?? invalid) is { } refusal)
            return Refuse(null, refusal);
        if (!MayUseBrain(request.BrainId, state, project, access))
            return TypedResults.NotFound(NotFoundText);

        var (parts, refused) = new RepositoryParts(request, state, project, access, proof, log).Resolve();
        if (refused is not null)
            return refused.ToResult();
        if (await FailedCheckAsync(parts, access, ct) is { } failed)
            return failed;

        var template = Template(request, parts, labels) with { BrainProviderId = state.StoredId(request.BrainId) };
        var outcome = await connectionLock.RunAsync(
            () => SaveAsync(template, project.Id, parts, access, ct), () => new Outcome(null, ConnectionLockExtensions.Busy()), ct);
        if (outcome.Stored is null)
            return outcome.Refused!;
        var tracker = parts.Single(p => p.Part == UiRepositoryPart.IssueTracker).Connection;
        return TypedResults.Ok(new UiAddedRepository(template.Id, request.CreateLabels ? await CreateLabelsAsync(tracker, template, ct) : null));
    }

    private async Task<Outcome> SaveAsync(
        PipelineJobTemplate template, string projectId, IReadOnlyList<RepositoryPart> parts, IUserAccess access, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(projectId) is not { } project)
            return new Outcome(null, TypedResults.NotFound(NotFoundText));
        // What was checked is what is stored: another owner or key since then needs another check.
        if (parts.Any(p => p.Source is not null && !IsUnchanged(p.Source, state)))
            return new Outcome(null, ConnectionLockExtensions.Busy());

        var added = parts.Where(p => p.IsNew).ToList();
        var rules = new ProjectConnectionRules(state, project, access);
        foreach (var part in added.Where(p => p.Connection.OwnerProjectId is not null))
        {
            if (rules.DuplicateRefusal(part.Connection) is { } duplicate)
                return new Outcome(null, Refuse(part.Part, duplicate));
        }
        if (TemplateRefusal(template, project, added.Aggregate(state, (s, p) => s.With(p.Connection)), access) is { } refused)
            return new Outcome(null, refused);

        await connections.AddAsync(added.Select(p => p.Connection).ToList(), template, project.Id, ct);
        foreach (var connection in added.Select(p => p.Connection))
            log.Change(connection, ConnectionLog.Added, UiNotificationEndpoints.CurrentUser(access), connection.OwnerProjectId);
        return new Outcome(template, null);
    }

    private static IResult? TemplateRefusal(PipelineJobTemplate template, PipelineProject project, ConnectionState after, IUserAccess access)
    {
        var refusal = ConnectionUseRules.TemplateRefusal(template, null, project.Id, null, after.Connections, after.NamesFor(access))
            ?? TemplateBindingRules.Validate(
                template, project.Id, after.Templates, after.Projects, [.. after.Connections.Values], ProjectConnectionRules.MayName(after, access));
        if (refusal is not null)
            return Refuse(null, refusal);
        return !access.IsGlobalAdmin
            && EpicTrackerRules.RepositoryTrackerRefusal(template.IssueProviderId, project.Id, after.Projects, after.Connections) is { } epics
            ? Refuse(UiRepositoryPart.IssueTracker, epics)
            : null;
    }

    private async Task<IResult?> FailedCheckAsync(IReadOnlyList<RepositoryPart> parts, IUserAccess access, CancellationToken ct)
    {
        var toCheck = parts.Where(p => p.NeedsCheck).ToList();
        var checks = await Task.WhenAll(toCheck.Select(p => proof.CheckAsync(p.Connection, access, ct)));
        return toCheck.Zip(checks).Where(c => !c.Second.Success).Select(c => Refuse(c.First.Part, c.Second.Message)).FirstOrDefault();
    }

    /// <summary>The labels can be created again from the Pipelines tab, so a failure does not undo the repository.</summary>
    private async Task<string?> CreateLabelsAsync(ProviderConfig tracker, PipelineJobTemplate template, CancellationToken ct)
    {
        var reason = "the tracker did not accept all of them.";
        try
        {
            await using var provider = providers.CreateIssueProvider(tracker);
            if (await provider.EnsureAgentLabelsAsync(AgentLabelNeeds.ForTracker(tracker.Id, [template], []), ct))
                return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Repository added, but the agent labels of connection {ConnectionId} could not be created", tracker.Id);
            reason = ex.Message;
        }
        return $"The repository was added, but its agent labels were not created: {reason}";
    }

    /// <summary>A brain is global, or the project's own; anything else does not exist for the form.</summary>
    private bool MayUseBrain(string? brainId, ConnectionState state, PipelineProject project, IUserAccess access)
    {
        if (string.IsNullOrEmpty(brainId))
            return true;
        if (!state.Connections.TryGetValue(brainId, out var brain))
            return false;
        if (brain.OwnerProjectId is null || ConnectionUseRules.IsOwnedBy(brain, project.Id))
            return brain is { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Brain };
        log.RequestRefused(ConnectionLog.ForeignConnection, UiNotificationEndpoints.CurrentUser(access), project.Id);
        return false;
    }

    private static bool IsUnchanged(ProviderConfig source, ConnectionState state) =>
        state.Connections.TryGetValue(source.Id, out var now)
        && RepositoryParts.IsSameOwner(now, source) && ProjectConnectionService.HasSameSettings(now, source);

    private static PipelineJobTemplate Template(UiAddRepositoryRequest request, IReadOnlyList<RepositoryPart> parts, IReadOnlyList<string> labels)
    {
        string? IdOf(UiRepositoryPart part) => parts.FirstOrDefault(p => p.Part == part)?.Connection.Id;
        return new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = request.Name.Trim(),
            RepoProviderId = IdOf(UiRepositoryPart.Repository)!,
            IssueProviderId = IdOf(UiRepositoryPart.IssueTracker)!,
            PipelineProviderId = IdOf(UiRepositoryPart.Ci),
            BrainReadOnly = request.BrainReadOnly,
            RequiredLabels = labels.Count == 0 ? null : labels,
            ImplementationEnabled = request.ImplementationEnabled,
            ReviewEnabled = request.ReviewEnabled,
            DecompositionEnabled = request.DecompositionEnabled,
            TriageEnabled = request.TriageEnabled,
            HousekeepingEnabled = request.HousekeepingEnabled,
            Enabled = true,
        };
    }

    private static string? NameRefusal(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Name is required.";
        return name.Trim().Length > MaxNameLength || name.Any(char.IsControl)
            ? $"Name can have at most {MaxNameLength} characters and no control characters."
            : null;
    }

    private static IResult Refuse(UiRepositoryPart? part, string message) => TypedResults.BadRequest(new UiRepositoryRefusal(part, message));
}
