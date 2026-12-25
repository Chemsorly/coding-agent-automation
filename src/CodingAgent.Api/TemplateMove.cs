using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api;

/// <summary>
/// Spec 062 7.1, 7.2: a repository moves to another project together with the connections it uses that belong to the
/// project it leaves. The source is the stored project of the template, not the one a request names.
/// </summary>
internal sealed record TemplateMove(PipelineJobTemplate Template, string SourceProjectId, string TargetProjectId, ConnectionState State)
{
    /// <summary>The connections that move along; the store moves the same ones.</summary>
    public IReadOnlyList<ProviderConfig> Connections { get; } = new[]
        {
            Template.RepoProviderId, Template.IssueProviderId, Template.BrainProviderId, Template.PipelineProviderId
        }
        .Select(id => id is null ? null : State.Connections.GetValueOrDefault(id))
        .OfType<ProviderConfig>()
        .Where(connection => ConnectionUseRules.IsOwnedBy(connection, SourceProjectId))
        .DistinctBy(connection => connection.Id, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Why the move is refused, or null: open jobs, a connection others use too, then the rules in the target project.</summary>
    public string? Refusal(OpenWork openWork, IReadOnlyDictionary<string, string>? projectNames)
    {
        var bindings = new[] { Template.RepoProviderId, Template.IssueProviderId }
            .Select(id => State.Connections.GetValueOrDefault(id)).OfType<ProviderConfig>();
        return openWork.MoveRefusal(
                bindings.Concat(Connections).DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase), SourceProjectId, State.Projects)
            ?? Connections.Select(SharedRefusal).FirstOrDefault(refusal => refusal is not null)
            ?? TargetRefusal(projectNames);
    }

    private string? SharedRefusal(ProviderConfig connection)
    {
        var uses = ConnectionReferences.Find(connection.Id, State.Templates.Where(t => t.Id != Template.Id), State.Projects);
        return uses.Count == 0
            ? null
            : $"The connection \"{connection.DisplayName}\" moves with this repository, but is also used by {string.Join(", ", uses)}. {Remedy(connection)}";
    }

    private string Remedy(ProviderConfig connection)
    {
        bool Is(string? id) => string.Equals(id, connection.Id, StringComparison.OrdinalIgnoreCase);
        if (Is(Template.BrainProviderId))
            return "Choose another brain for this repository first.";
        if (Is(Template.PipelineProviderId))
            return "Choose another CI for this repository first.";
        // A template keeps its repository and tracker, so the other template has to go.
        return ConnectionReferences.Find(connection.Id, State.Templates.Where(t => t.Id != Template.Id), []).Count > 0
            ? "Remove the other template first."
            : "Change the epic tracker of the project first.";
    }

    /// <summary>The rules on the state after the move, where the moving connections are the target project's.</summary>
    private string? TargetRefusal(IReadOnlyDictionary<string, string>? projectNames)
    {
        var after = ConnectionUseRules.ById(State.Connections.Values, Connections.Select(c => c.WithOwner(TargetProjectId)));
        return ConnectionUseRules.TemplateRefusal(Template, Template, TargetProjectId, SourceProjectId, after, projectNames)
            ?? TemplateBindingRules.Validate(Template, State.Project(TargetProjectId)!.Id, State.Templates, State.Projects, [.. after.Values]);
    }
}
