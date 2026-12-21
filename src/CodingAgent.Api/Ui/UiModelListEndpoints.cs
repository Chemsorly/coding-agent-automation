using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 058 DD3, req 2.2, 4.5: the model list update under Settings (global admin) and the log line of a routing save
/// whose models are not on their tool's list. The update replaces <c>GET /api/ui/settings/models</c>, a GET that started
/// a Job (F9).
/// </summary>
internal static class UiModelListEndpoints
{
    public static RouteGroupBuilder MapUiModelListEndpoints(this RouteGroupBuilder settings)
    {
        settings.MapPost("/models/{credential}/update", UpdateModels);
        return settings;
    }

    /// <summary>
    /// POST /api/ui/settings/models/{credential}/update — runs a model-fetch Job and stores the list of the credential's
    /// list key (<c>opencode:&lt;backend&gt;</c> updates the one OpenCode list): 200 with the list, 400 for a credential
    /// that is not valid, 409 while another update of the same list runs, 502 with the reason as a JSON string.
    /// </summary>
    internal static async Task<IResult> UpdateModels(string credential, ModelListUpdateService updates, CancellationToken ct)
    {
        if (!AgentCredentials.IsValid(credential))
            return TypedResults.BadRequest($"Unknown agent credential '{LogSanitizer.SanitizeForLog(credential)}'.");

        var listKey = AgentModelLists.ListKeyOf(credential);
        var result = await updates.UpdateAsync(listKey, ct);
        if (result.Busy)
            return TypedResults.Conflict($"An update of the {AgentCredentials.DisplayName(listKey)} model list is running.");
        return result.Error is null
            ? TypedResults.Ok(result.List)
            : TypedResults.Json(result.Error, statusCode: StatusCodes.Status502BadGateway);
    }

    /// <summary>
    /// Req 4.5, 8.3, DD9: logs a saved routing table's (or repository rows') models that are not on their tool's stored
    /// list, so a later failing run can be traced to the save. Never fails the save.
    /// </summary>
    internal static async Task LogUnlistedAsync(
        Func<Func<string, string?>, IReadOnlyList<AgentModelList>, IReadOnlyList<UnlistedModel>> unlisted,
        IReadOnlyList<AgentProfile> profiles, JobTemplateStore templates, AgentModelListStore modelLists,
        Serilog.ILogger log, CancellationToken ct)
    {
        try
        {
            var toolsByKey = templates.ToolsByKey();
            var listKeyByProfile = profiles.ToDictionary(
                p => p.Id,
                p => AgentCredentials.For(p, toolsByKey) is { } credential ? AgentModelLists.ListKeyOf(credential) : null,
                StringComparer.Ordinal);
            var models = unlisted(id => listKeyByProfile.GetValueOrDefault(id), await modelLists.LoadAllAsync(ct));
            if (models.Count > 0)
                log.Information("Routing saved with models not on their tool's list: {@UnlistedModels}", models);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warning(ex, "Could not check the saved routing against the model lists");
        }
    }
}

/// <summary>
/// Spec 058 req 4.5, 8.3, DD9: the log line of a routing save (global table or a repository's rows) whose models are
/// not on their tool's list, as a service so the save endpoints log through one place a test can replace.
/// </summary>
internal sealed class UnlistedModelLog(AgentModelListStore modelLists, Serilog.ILogger log)
{
    /// <summary>Logs the unlisted models of a saved table; <paramref name="templateId"/> names a repository's rows.</summary>
    public Task LogAsync(
        Func<Func<string, string?>, IReadOnlyList<AgentModelList>, IReadOnlyList<UnlistedModel>> unlisted,
        IReadOnlyList<AgentProfile> profiles, JobTemplateStore templates, string? templateId, CancellationToken ct) =>
        UiModelListEndpoints.LogUnlistedAsync(
            unlisted, profiles, templates, modelLists,
            templateId is null ? log : log.ForContext("TemplateId", templateId), ct);
}
