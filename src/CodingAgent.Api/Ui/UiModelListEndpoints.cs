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
        settings.MapPost("/models/{tool}/update", UpdateModels);
        return settings;
    }

    /// <summary>
    /// POST /api/ui/settings/models/{tool}/update — runs a model-fetch Job for the tool and stores its list: 200 with the
    /// list, 400 for an unknown tool, 409 while another update of the tool runs, 502 with the reason as a JSON string.
    /// </summary>
    internal static async Task<IResult> UpdateModels(string tool, ModelListUpdateService updates, CancellationToken ct)
    {
        if (AgentToolCatalog.Find(tool) is not { } agentTool)
            return TypedResults.BadRequest($"Unknown agent tool '{tool}'");

        var result = await updates.UpdateAsync(agentTool.Id, ct);
        if (result.Busy)
            return TypedResults.Conflict($"An update of {agentTool.DisplayName} models is running.");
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
            var toolByProfile = profiles.ToDictionary(
                p => p.Id,
                p => toolsByKey.TryGetValue(p.JobTemplateKey(), out var providerType) ? AgentToolCatalog.Find(providerType)?.Id : null,
                StringComparer.Ordinal);
            var models = unlisted(id => toolByProfile.GetValueOrDefault(id), await modelLists.LoadAllAsync(ct));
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
