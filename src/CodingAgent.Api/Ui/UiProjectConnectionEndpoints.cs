using CodingAgent.Api.Connections;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 062 DD4: the connections a project owns and its repositories, for the admins of that project. The policy lets in any admin; each handler
/// demands admin on the project of the path, and only that project decides what the request may name.
/// </summary>
internal static class UiProjectConnectionEndpoints
{
    public static RouteGroupBuilder MapUiProjectConnectionEndpoints(this RouteGroupBuilder settings)
    {
        var project = settings.MapGroup("/projects/{projectId}");
        project.MapGet("/connections", GetConnections);
        project.MapPost("/connections", AddConnection);
        project.MapPut("/connections/{connectionId}", ChangeConnection);
        project.MapDelete("/connections/{connectionId}", DeleteConnection).RequireConnectionLock();
        project.MapPost("/connections/check", CheckConnection);
        project.MapPost("/connections/repositories", ListRepositories);
        project.MapPost("/connections/{connectionId}/agent-labels", EnsureAgentLabels);
        project.MapPost("/repositories", AddRepository);
        project.MapPut("/repositories/{templateId}/binding", SaveBinding).RequireConnectionLock();
        project.MapDelete("/repositories/{templateId}", RemoveRepository).RequireConnectionLock();
        project.MapPut("/epic-tracker", SetEpicTracker).RequireConnectionLock();
        return settings;
    }

    /// <summary>GET …/connections — what the Connections tab and the forms of the project show.</summary>
    internal static async Task<IResult> GetConnections(
        string projectId, IUserAccess access, IConfigurationStore store, ConnectionProof proof, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return await ProjectConnectionsPage.LoadAsync(projectId, store, proof.AllowedAddresses, access, ct) is { } page
            ? TypedResults.Ok(page)
            : TypedResults.NotFound();
    }

    /// <summary>POST …/connections — adds a connection the project owns; the ID and the owner in the body are ignored.</summary>
    internal static Task<IResult> AddConnection(
        string projectId, [FromBody] ProviderConfig draft, IUserAccess access, ProjectConnectionService service, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.AddAsync(projectId, draft, access, ct);
    }

    /// <summary>PUT …/connections/{connectionId} — changes an owned connection.</summary>
    internal static Task<IResult> ChangeConnection(
        string projectId, string connectionId, [FromBody] ProviderConfig draft, IUserAccess access, ProjectConnectionService service,
        CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.ChangeAsync(projectId, connectionId, draft, access, ct);
    }

    /// <summary>DELETE …/connections/{connectionId} — refused while a repository, the epic tracker or a job uses it.</summary>
    internal static Task<IResult> DeleteConnection(
        string projectId, string connectionId, IUserAccess access, ProjectConnectionService service, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.DeleteAsync(projectId, connectionId, access, ct);
    }

    /// <summary>POST …/connections/check — whether the form's connection works and has the rights its runs need.</summary>
    internal static async Task<IResult> CheckConnection(
        string projectId, [FromBody] UiConnectionCheckRequest request, IUserAccess access, ProjectConnectionService service, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return request.Draft is null
            ? TypedResults.BadRequest("The connection is missing.")
            : await service.CheckAsync(projectId, request.ConnectionId, request.Draft, access, ct);
    }

    /// <summary>
    /// POST …/connections/repositories — the repositories the entered GitHub App can reach. A stored key is never used: the
    /// list would show what else the app of a handed-over connection can see.
    /// </summary>
    internal static async Task<IResult> ListRepositories(
        string projectId, [FromBody] ProviderConfig draft, IUserAccess access, IProjectStore projects, ConnectionProof proof,
        GitHubValidationService gitHub, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        if (await projects.GetProjectByIdAsync(projectId, ct) is null)
            return TypedResults.NotFound();
        if (draft.ProviderType != ProviderTypes.GitHub)
            return TypedResults.BadRequest("Only a GitHub App can list its repositories.");
        if ((ConnectionDraftRules.Validate(draft, namesRepository: false) ?? proof.ServerRefusal(draft, projectId, access)) is { } refused)
            return TypedResults.BadRequest(refused);
        var entered = ConnectionDraftRules.ToStore(draft);
        return entered.Settings.ContainsValue(UiSecretMask.Mask)
            ? TypedResults.BadRequest("Enter the credentials again. A stored credential does not list repositories.")
            : await UiProviderEndpoints.ListRepositoriesAsync(entered, gitHub, ct);
    }

    /// <summary>POST …/connections/{connectionId}/agent-labels — creates the agent labels on an owned tracker.</summary>
    internal static async Task<IResult> EnsureAgentLabels(
        string projectId, string connectionId, IUserAccess access, ProjectConnectionService service, IProviderConfigStore store,
        IProviderFactory providers, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return await service.FindOwnedAsync(projectId, connectionId, access, ct) is { Kind: ProviderKind.Issue } tracker
            ? await UiProviderEndpoints.EnsureAgentLabels(tracker.Id, store, providers, ct)
            : TypedResults.NotFound();
    }

    /// <summary>POST …/repositories — adds a repository with its connections; a refusal names the part of the form.</summary>
    internal static Task<IResult> AddRepository(
        string projectId, [FromBody] UiAddRepositoryRequest request, IUserAccess access, ProjectRepositoryService service, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.AddAsync(projectId, request, access, ct);
    }

    /// <summary>PUT …/repositories/{templateId}/binding — brain, brain read-only, CI, stack labels and Enabled.</summary>
    internal static Task<IResult> SaveBinding(
        string projectId, string templateId, [FromBody] UiRepositoryBinding binding, IUserAccess access, ProjectBindingService service,
        CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.SaveBindingAsync(projectId, templateId, binding, access, ct);
    }

    /// <summary>DELETE …/repositories/{templateId} — for a repository whose repository connection the project owns.</summary>
    internal static Task<IResult> RemoveRepository(
        string projectId, string templateId, IUserAccess access, ProjectBindingService service, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.RemoveAsync(projectId, templateId, ct);
    }

    /// <summary>PUT …/epic-tracker — a tracker the project owns, or none.</summary>
    internal static Task<IResult> SetEpicTracker(
        string projectId, [FromBody] UiEpicTrackerRequest request, IUserAccess access, ProjectBindingService service, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        return service.SetEpicTrackerAsync(projectId, request.ConnectionId, access, ct);
    }
}
