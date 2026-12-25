using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 051 2.1c: provider configs and the provider operations of Settings, admin only. The web host
/// no longer holds provider credentials: reads return them masked (D4), and every operation takes the
/// form as a draft whose masked values the API fills from the stored config with the same ID
/// (<see cref="UiSecretMask.Restore(ProviderConfig, ProviderConfig?)"/>), so the GitHub and GitLab
/// calls run here with the real credentials.
/// </summary>
internal static class UiProviderEndpoints
{
    public static RouteGroupBuilder MapUiProviderEndpoints(this RouteGroupBuilder settings)
    {
        settings.MapGet("/provider-configs", GetProviderConfigs);
        settings.MapPut("/provider-configs", SaveProviderConfig).RequireConnectionLock();
        settings.MapDelete("/provider-configs/{id}", ConfigEndpoints.DeleteProviderConfig).RequireConnectionLock();
        settings.MapPut("/provider-configs/owner", SetOwner).RequireConnectionLock();

        settings.MapPost("/provider-configs/check", Check);
        settings.MapPost("/provider-configs/actions-access", CheckActionsAccess);
        settings.MapPost("/provider-configs/repositories", ListRepositories);
        settings.MapPost("/provider-configs/initialize", Initialize);
        settings.MapGet("/provider-configs/{id}/agent-labels", HasAgentLabels);
        settings.MapPost("/provider-configs/{id}/agent-labels", EnsureAgentLabels);
        return settings;
    }

    internal static async Task<IResult> GetProviderConfigs(ProviderKind kind, IProviderConfigStore store, CancellationToken ct) =>
        TypedResults.Ok((await store.LoadProviderConfigsAsync(kind, ct)).Select(UiSecretMask.Redact).ToList());

    /// <summary>
    /// PUT …/provider-configs — saves the draft. With <paramref name="copyFrom"/>, a new config takes
    /// its masked credentials from that stored provider (Settings creates the related issue,
    /// repository and pipeline providers of a repository this way); the URL rule applies to it too, and the new config
    /// gets that provider's owner, whatever the body says. The owner of a stored config never changes here.
    /// </summary>
    internal static async Task<IResult> SaveProviderConfig(
        [FromBody] ProviderConfig draft, IConfigurationStore store, IUserAccess access, ConnectionLog log, CancellationToken ct,
        string? copyFrom = null, ProviderKind? copyFromKind = null)
    {
        var current = await store.GetProviderConfigByIdAsync(draft.Id, draft.Kind, ct);
        var source = current is null && copyFrom is not null && copyFromKind is { } sourceKind
            ? await store.GetProviderConfigByIdAsync(copyFrom, sourceKind, ct)
            : null;
        draft = draft.WithOwner((current ?? source ?? draft).OwnerProjectId);
        if (await OwnerOrRoleRefusalAsync(draft, current, store, ct) is { } refused)
            return TypedResults.BadRequest(refused);

        var stored = current ?? source;
        var (config, error) = UiSecretMask.Restore(draft, stored);
        if (config is null) return TypedResults.BadRequest(error);

        // Repository providers no longer store the five repository-settings fields (issue #3575):
        // they live on the pipeline job template. The UI form does not expose these fields, but they
        // can appear in `config` because UiSecretMask.Restore fills them from the stored copy of a
        // pre-migration provider. Strip them only when the stored record already carried them
        // (migration case); for new providers the draft's values come from the caller and
        // ConfigEndpoints.SaveProviderConfig will reject them as required by the acceptance criterion.
        if (config.Kind == ProviderKind.Repository && stored is not null)
        {
            var storedHasSettings = stored.RequiredLabels is { Count: > 0 }
                || stored.Secrets is { Count: > 0 }
                || stored.SetupSteps is { Count: > 0 }
                || !string.IsNullOrEmpty(stored.SteeringContent)
                || stored.BlacklistedPaths is { Count: > 0 };

            if (storedHasSettings)
            {
                config = new ProviderConfig
                {
                    BlacklistedPaths = null,
                    DisplayName = config.DisplayName,
                    Id = config.Id,
                    Kind = config.Kind,
                    ProviderType = config.ProviderType,
                    RepositoryRole = config.RepositoryRole,
                    RequiredLabels = null,
                    Secrets = null,
                    Settings = config.Settings,
                    SetupSteps = null,
                    SteeringContent = null,
                    OwnerProjectId = config.OwnerProjectId,
                };
            }
        }

        var result = await ConfigEndpoints.SaveProviderConfig(config, store, ct);
        if (result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
        {
            log.Change(config, current is null ? ConnectionLog.Added : ConnectionLog.Changed,
                UiNotificationEndpoints.CurrentUser(access), config.OwnerProjectId);
        }
        return result;
    }

    /// <summary>A new connection's owner must exist, and a repository in use does not become a brain, nor the reverse.</summary>
    private static async Task<string?> OwnerOrRoleRefusalAsync(
        ProviderConfig draft, ProviderConfig? current, IConfigurationStore store, CancellationToken ct)
    {
        if (current is null)
        {
            return draft.OwnerProjectId is { Length: > 0 } owner && await store.GetProjectByIdAsync(owner, ct) is null
                ? $"Project {owner} does not exist."
                : null;
        }
        if (current.RepositoryRole == draft.RepositoryRole)
            return null;
        var uses = ConnectionReferences.Find(draft.Id, await store.LoadAllTemplatesAsync(ct), await store.LoadProjectsAsync(ct));
        return uses.Count == 0 ? null : ConnectionReferences.RoleRefusalText(current.DisplayName, uses);
    }

    /// <summary>
    /// PUT …/provider-configs/owner — gives the connections to a project, or makes them global (spec 062 1.3). All or none: a
    /// connection that another project or a job still uses is named, and nothing changes.
    /// </summary>
    internal static async Task<IResult> SetOwner(
        [FromBody] UiConnectionOwnerRequest request, IConfigurationStore store, IConnectionStore connections, OpenWorkReader openWork,
        IUserAccess access, ConnectionLog log, CancellationToken ct)
    {
        if (request.ConnectionIds is not { Count: > 0 })
            return TypedResults.BadRequest("No connection is named.");
        var state = await ConnectionState.LoadAsync(store, ct);
        var owner = state.Project(request.ProjectId);
        if (request.ProjectId is not null && owner is null)
            return TypedResults.BadRequest($"Project {request.ProjectId} does not exist.");
        if (request.ConnectionIds.FirstOrDefault(id => id is null || !state.Connections.ContainsKey(id)) is { } missing)
            return TypedResults.BadRequest($"Connection {missing} does not exist.");

        var changing = request.ConnectionIds.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => state.Connections[id])
            .Where(c => owner is null ? c.OwnerProjectId is not null : !ConnectionUseRules.IsOwnedBy(c, owner.Id))
            .ToList();
        var open = await openWork.ReadAsync(ct);
        var refusals = changing.Select(c => OwnerRefusal(c, owner?.Id, state, open)).OfType<string>().ToList();
        if (refusals.Count > 0)
            return TypedResults.BadRequest(string.Join(" ", refusals));

        await connections.SetOwnerAsync(changing.Select(c => c.Id).ToList(), owner?.Id, ct);
        foreach (var connection in changing)
            log.Change(connection, ConnectionLog.OwnerChanged, UiNotificationEndpoints.CurrentUser(access), owner?.Id);
        return TypedResults.Ok();
    }

    private static string? OwnerRefusal(ProviderConfig connection, string? newOwnerId, ConnectionState state, OpenWork open)
    {
        if (newOwnerId is not null
            && ConnectionUseRules.BlockingUses(connection.Id, newOwnerId, state.Templates, state.Projects) is { Count: > 0 } uses)
            return $"\"{connection.DisplayName}\" is also used by {string.Join(", ", uses)}. Only one project can own a connection.";
        return open.OwnerRefusal(connection, newOwnerId);
    }

    /// <summary>POST …/check — the credentials (and, when given, the repository or project) work.</summary>
    internal static async Task<IResult> Check(
        [FromBody] ProviderConfig draft, IProviderConfigStore store,
        GitHubValidationService gitHub, GitLabValidationService gitLab, CancellationToken ct)
    {
        var (config, error) = await ResolveAsync(draft, store, ct);
        if (config is null)
            return TypedResults.BadRequest(error);

        switch (config.ProviderType)
        {
            case ProviderTypes.GitHub:
                if (!TryGetInstallationId(config, out var installationId))
                    return TypedResults.Ok(new UiProviderCheck(false, InstallationIdMessage));
                var (success, message) = await gitHub.ValidateAppCredentialsAsync(
                    Setting(config, ProviderSettingKeys.ApiUrl), Setting(config, ProviderSettingKeys.ClientId), installationId,
                    Setting(config, ProviderSettingKeys.PrivateKeyBase64), ct,
                    config.Settings.GetValueOrDefault(ProviderSettingKeys.Owner), config.Settings.GetValueOrDefault(ProviderSettingKeys.Repo));
                return TypedResults.Ok(new UiProviderCheck(success, message));

            case ProviderTypes.GitLab:
                var apiUrl = config.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl) is { Length: > 0 } url ? url : ProviderSettingKeys.DefaultGitLabApiUrl;
                var result = await gitLab.ValidateAsync(
                    apiUrl, Setting(config, ProviderSettingKeys.AccessToken), Setting(config, ProviderSettingKeys.ProjectId), ct);
                return TypedResults.Ok(result.Success
                    ? new UiProviderCheck(true, $"Connected to {result.ProjectPath} (access: {result.AccessLevel})")
                    : new UiProviderCheck(false, result.ErrorMessage ?? "GitLab rejected the credentials."));

            default:
                return TypedResults.BadRequest($"There is no credential check for {config.ProviderType} providers.");
        }
    }

    /// <summary>POST …/actions-access — the GitHub App can read the repository's workflow runs.</summary>
    internal static async Task<IResult> CheckActionsAccess(
        [FromBody] ProviderConfig draft, IProviderConfigStore store, GitHubValidationService gitHub, CancellationToken ct)
    {
        var (config, error) = await ResolveAsync(draft, store, ct);
        if (config is null)
            return TypedResults.BadRequest(error);
        if (!TryGetInstallationId(config, out var installationId))
            return TypedResults.Ok(new UiProviderCheck(false, InstallationIdMessage));

        var (success, message) = await gitHub.ValidateActionsAccessAsync(
            Setting(config, ProviderSettingKeys.ApiUrl), Setting(config, ProviderSettingKeys.ClientId), installationId,
            Setting(config, ProviderSettingKeys.PrivateKeyBase64),
            Setting(config, ProviderSettingKeys.Owner), Setting(config, ProviderSettingKeys.Repo), ct);
        return TypedResults.Ok(new UiProviderCheck(success, message));
    }

    /// <summary>POST …/repositories — the repositories a GitHub App installation can access; 400 with the reason when the credentials fail.</summary>
    internal static async Task<IResult> ListRepositories(
        [FromBody] ProviderConfig draft, IProviderConfigStore store, GitHubValidationService gitHub, CancellationToken ct)
    {
        var (config, error) = await ResolveAsync(draft, store, ct);
        if (config is null)
            return TypedResults.BadRequest(error);
        if (!TryGetInstallationId(config, out var installationId))
            return TypedResults.BadRequest(InstallationIdMessage);

        var apiUrl = Setting(config, ProviderSettingKeys.ApiUrl);
        var clientId = Setting(config, ProviderSettingKeys.ClientId);
        var privateKey = Setting(config, ProviderSettingKeys.PrivateKeyBase64);
        var (success, message) = await gitHub.ValidateAppCredentialsAsync(apiUrl, clientId, installationId, privateKey, ct);
        if (!success)
            return TypedResults.BadRequest(message);

        var repositories = await gitHub.ListRepositoriesWithAppAsync(apiUrl, clientId, installationId, privateKey, ct);
        return TypedResults.Ok(repositories.Select(r => new UiRepository(r.FullName, r.Owner, r.Name)).ToList());
    }

    /// <summary>POST …/initialize — checks access and creates the agent labels; 400 with the reason when access fails.</summary>
    internal static async Task<IResult> Initialize(
        [FromBody] ProviderConfig draft, IProviderConfigStore store, IProviderFactory providers, CancellationToken ct)
    {
        var (config, error) = await ResolveAsync(draft, store, ct);
        if (config is null)
            return TypedResults.BadRequest(error);

        return await RunIssueProviderAsync(config, providers, async provider =>
        {
            var labelsCreated = await provider.InitializeAsync(ct);
            return new UiProviderCheck(labelsCreated, labelsCreated
                ? "Repository initialized successfully."
                : "Credentials validated but some labels could not be created.");
        });
    }

    /// <summary>GET …/{id}/agent-labels — whether the stored issue provider's repository has the agent labels.</summary>
    internal static async Task<IResult> HasAgentLabels(string id, IProviderConfigStore store, IProviderFactory providers, CancellationToken ct) =>
        await store.GetProviderConfigByIdAsync(id, ProviderKind.Issue, ct) is { } config
            ? await RunIssueProviderAsync(config, providers, async provider => await provider.HasAgentLabelsAsync(ct))
            : TypedResults.NotFound();

    /// <summary>POST …/{id}/agent-labels — creates the agent labels; true when all of them exist afterwards.</summary>
    internal static async Task<IResult> EnsureAgentLabels(string id, IProviderConfigStore store, IProviderFactory providers, CancellationToken ct) =>
        await store.GetProviderConfigByIdAsync(id, ProviderKind.Issue, ct) is { } config
            ? await RunIssueProviderAsync(config, providers, async provider => await provider.EnsureAgentLabelsAsync(ct))
            : TypedResults.NotFound();



    private const string InstallationIdMessage = "Installation ID must be a valid number.";

    private static async Task<(ProviderConfig? Config, string? Error)> ResolveAsync(ProviderConfig draft, IProviderConfigStore store, CancellationToken ct)
    {
        var stored = await store.GetProviderConfigByIdAsync(draft.Id, draft.Kind, ct);
        return UiSecretMask.Restore(draft, stored);
    }

    /// <summary>Runs <paramref name="operation"/> on a provider built from <paramref name="config"/>; a provider failure is a 400 with its message.</summary>
    private static async Task<IResult> RunIssueProviderAsync<T>(ProviderConfig config, IProviderFactory providers, Func<IIssueProvider, Task<T>> operation)
    {
        try
        {
            await using var provider = providers.CreateIssueProvider(config);
            return TypedResults.Ok(await operation(provider));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TypedResults.BadRequest(ex.Message);
        }
    }

    private static bool TryGetInstallationId(ProviderConfig config, out long installationId) =>
        long.TryParse(config.Settings.GetValueOrDefault(ProviderSettingKeys.InstallationId), out installationId);

    private static string Setting(ProviderConfig config, string key) => config.Settings.GetValueOrDefault(key) ?? "";
}
