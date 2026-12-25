using CodingAgent.Contracts.Ui;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Connections;

/// <summary>
/// The parameters every fields component of a provider type has, so that <see cref="ConnectionPartEditor"/> can show any of
/// them. A fields component holds no state: the values, and the repositories a provider can list, belong to its parent.
/// </summary>
public abstract class ConnectionFieldsBase : ComponentBase
{
    /// <summary>The connection's settings, by the keys of its provider type.</summary>
    [Parameter, EditorRequired] public IReadOnlyDictionary<string, string> Settings { get; set; } = new Dictionary<string, string>();

    /// <summary>Raised with all settings after one of them changed.</summary>
    [Parameter] public EventCallback<IReadOnlyDictionary<string, string>> SettingsChanged { get; set; }

    [Parameter] public bool ShowBaseBranch { get; set; }

    /// <summary>The repositories to pick from; empty while none were fetched. Unused by a provider that cannot list them.</summary>
    [Parameter] public IReadOnlyList<UiRepository> Repositories { get; set; } = [];

    /// <summary>The full name of the picked repository.</summary>
    [Parameter] public string SelectedRepository { get; set; } = "";

    [Parameter] public EventCallback<string> SelectedRepositoryChanged { get; set; }

    [Parameter] public bool LoadingRepositories { get; set; }

    [Parameter] public EventCallback OnFetchRepositories { get; set; }

    private readonly string _id = $"field-{Guid.NewGuid():N}";

    /// <summary>The ID that ties the label of a setting to its input.</summary>
    protected string Id(string key) => $"{_id}-{key}";

    protected string Value(string key) => Settings.GetValueOrDefault(key) ?? "";

    protected Task SetAsync(string key, object? value) =>
        SettingsChanged.InvokeAsync(new Dictionary<string, string>(Settings) { [key] = value?.ToString() ?? "" });
}
