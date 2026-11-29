using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Shared;

/// <summary>
/// Spec 058 D5, req 3.1–3.5, DD8: the model field of a route row. A select offers <c>auto</c>, the entries of the row's
/// tool's list with their labels and Custom…; the light variant also offers "same as above" (empty). A value that is
/// not among the options is shown as an extra selected option with the custom text field, so a saved table always
/// renders. A value set on the select that is not an option becomes the model as-is (review-1 S1).
/// </summary>
public partial class ModelPicker
{
    /// <summary>The value of the Custom… option; it never becomes a model.</summary>
    public const string CustomSentinel = "\u0001custom";

    /// <summary>The model; empty means "same as above" for the light variant.</summary>
    [Parameter] public string Value { get; set; } = "";

    [Parameter] public EventCallback<string> ValueChanged { get; set; }

    /// <summary>The models the row's tool offers, in list order.</summary>
    [Parameter] public IReadOnlyList<AgentModelEntry> Entries { get; set; } = [];

    /// <summary>The text of the empty option; null (the model field) offers none.</summary>
    [Parameter] public string? EmptyOptionText { get; set; }

    /// <summary>The select's <c>data-testid</c>; the custom text field is <c>{TestId}-custom</c>.</summary>
    [Parameter, EditorRequired] public string TestId { get; set; } = "";

    [Parameter, EditorRequired] public string AriaLabel { get; set; } = "";

    /// <summary>CSS class of the select and the text field (<c>route-light</c> for the light model).</summary>
    [Parameter] public string? Class { get; set; }

    private bool _customChosen;

    private bool IsOption(string value) =>
        value == AgentToolCatalog.Auto
        || (EmptyOptionText is not null && value.Length == 0)
        || Entries.Any(e => string.Equals(e.Name, value, StringComparison.Ordinal));

    private bool ShowsExtraOption => !_customChosen && !IsOption(Value) && Value.Length > 0;

    private bool ShowsCustomInput => _customChosen || !IsOption(Value);

    private string SelectedValue => _customChosen || (!IsOption(Value) && Value.Length == 0) ? CustomSentinel : Value;

    private static string OptionText(AgentModelEntry entry) =>
        string.IsNullOrEmpty(entry.Label) ? entry.Name : $"{entry.Name} — {entry.Label}";

    private async Task OnSelectChanged(ChangeEventArgs e)
    {
        var value = e.Value?.ToString() ?? "";
        if (value == CustomSentinel)
        {
            _customChosen = true;
            return;
        }

        _customChosen = false;
        await SetValueAsync(value);
    }

    private Task OnCustomChanged(ChangeEventArgs e) => SetValueAsync(e.Value?.ToString() ?? "");

    private async Task SetValueAsync(string value)
    {
        Value = value;
        await ValueChanged.InvokeAsync(value);
    }
}
