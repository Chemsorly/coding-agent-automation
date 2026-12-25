using System.Diagnostics.CodeAnalysis;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Connections;

/// <summary>What the editor hands to a fields component; the names are those of <see cref="ConnectionFieldsBase"/>.</summary>
public sealed record ConnectionFieldsContext(
    IReadOnlyDictionary<string, string> Settings,
    EventCallback<IReadOnlyDictionary<string, string>> SettingsChanged,
    bool ShowBaseBranch)
{
    public IReadOnlyList<UiRepository> Repositories { get; init; } = [];
    public string SelectedRepository { get; init; } = "";
    public EventCallback<string> SelectedRepositoryChanged { get; init; }
    public bool LoadingRepositories { get; init; }
    public EventCallback OnFetchRepositories { get; init; }
}

/// <summary>The fields component of each provider type. A new provider type adds its own here.</summary>
public static class ConnectionFieldComponents
{
    public static IReadOnlyDictionary<string, RenderFragment<ConnectionFieldsContext>> All { get; } =
        new Dictionary<string, RenderFragment<ConnectionFieldsContext>>
        {
            [ProviderTypes.GitHub] = Show<GitHubConnectionFields>(),
            [ProviderTypes.GitLab] = Show<GitLabConnectionFields>(),
        };

    /// <summary>
    /// Renders <typeparamref name="TFields"/>. The type is an argument, not a value in the map, so that the trimmed client
    /// keeps its members.
    /// </summary>
    public static RenderFragment<ConnectionFieldsContext> Show<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TFields>()
        where TFields : ConnectionFieldsBase => context => builder =>
        {
            builder.OpenComponent<TFields>(0);
            builder.AddComponentParameter(1, nameof(ConnectionFieldsBase.Settings), context.Settings);
            builder.AddComponentParameter(2, nameof(ConnectionFieldsBase.SettingsChanged), context.SettingsChanged);
            builder.AddComponentParameter(3, nameof(ConnectionFieldsBase.ShowBaseBranch), context.ShowBaseBranch);
            builder.AddComponentParameter(4, nameof(ConnectionFieldsBase.Repositories), context.Repositories);
            builder.AddComponentParameter(5, nameof(ConnectionFieldsBase.SelectedRepository), context.SelectedRepository);
            builder.AddComponentParameter(6, nameof(ConnectionFieldsBase.SelectedRepositoryChanged), context.SelectedRepositoryChanged);
            builder.AddComponentParameter(7, nameof(ConnectionFieldsBase.LoadingRepositories), context.LoadingRepositories);
            builder.AddComponentParameter(8, nameof(ConnectionFieldsBase.OnFetchRepositories), context.OnFetchRepositories);
            builder.CloseComponent();
        };
}
