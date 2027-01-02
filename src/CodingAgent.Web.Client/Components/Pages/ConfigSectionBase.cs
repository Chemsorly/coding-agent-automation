using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Pages;

/// <summary>
/// Base class of the quality gate, reviewer and agent profile sections of Settings: loading the list, the edit form
/// and its save, and deleting an entry. A section keeps its markup, supplies its API calls, texts and validation, and
/// overrides what only it does.
/// </summary>
/// <remarks>
/// A save can still be pending when another form is opened. Each opening has its own <typeparamref name="TForm"/>, and
/// the result of a save only reaches the form that started it. Only one save runs at a time.
/// </remarks>
public abstract class ConfigSectionBase<TConfig, TForm> : ComponentBase
    where TConfig : class
    where TForm : class
{
    [Parameter, EditorRequired] public IUiSettingsClient ConfigClient { get; set; } = default!;
    [Parameter] public EventCallback<(string Message, bool IsError)> OnShowStatus { get; set; }

    protected List<TConfig> _configs = new();
    protected bool _loaded;
    protected string? _loadError;
    protected bool _showForm;
    protected TConfig? _editing;
    protected TForm _form = default!;
    protected string? _formError;
    protected bool _showDeleteConfirm;
    protected TConfig? _deleting;
    protected bool _saving;

    /// <summary>The section's list, fetched from its API.</summary>
    protected abstract Task<IReadOnlyList<TConfig>> FetchConfigsAsync(CancellationToken ct);

    /// <summary>Saves <paramref name="config"/> through the section's API.</summary>
    protected abstract Task SaveToApiAsync(TConfig config, CancellationToken ct);

    /// <summary>Deletes <paramref name="item"/> through the section's API.</summary>
    protected abstract Task DeleteFromApiAsync(TConfig item, CancellationToken ct);

    /// <summary>The form a new entry starts with.</summary>
    protected abstract TForm CreateNewForm();

    /// <summary>The form filled from <paramref name="item"/>.</summary>
    protected abstract TForm CreateEditForm(TConfig item);

    /// <summary>
    /// Validates the form and builds the entry to save, or returns the error that keeps it from being saved.
    /// </summary>
    protected abstract (TConfig? Config, string? Error) BuildConfig();

    /// <summary>The entry's name, shown when a save that was left fails.</summary>
    protected abstract string DisplayNameOf(TConfig config);

    /// <summary>The error shown in the section when the first load fails.</summary>
    protected abstract string FormatLoadError(string reason);

    /// <summary>The status reported when a load fails.</summary>
    protected abstract string FormatLoadStatus(string reason);

    protected abstract string SaveSuccessStatus { get; }
    protected abstract string DeleteSuccessStatus { get; }

    /// <summary>Whether a failed first load is also reported through <see cref="OnShowStatus"/>.</summary>
    protected virtual bool ReportFirstLoadFailure => false;

    /// <summary>Clears state only the section keeps when a form opens.</summary>
    protected virtual void OnFormOpened() { }

    protected override Task OnInitializedAsync() => LoadAsync();

    // NOTE [WARNING] LoadAsync, SaveAsync (line 129) and DeleteAsync (line 170) always call the API with
    // CancellationToken.None and the base implements no IAsyncDisposable/lifetime token, unlike the sibling
    // ProviderSectionBase.ComponentToken. Requests and their continuations therefore keep running after the section
    // is disposed (e.g. navigating away while a load, save or delete is pending), so state is updated and OnShowStatus
    // is invoked on a disposed component instead of being cancelled.
    protected async Task LoadAsync()
    {
        try
        {
            _configs = (await FetchConfigsAsync(CancellationToken.None)).ToList();
            _loaded = true;
        }
        catch (Exception ex)
        {
            if (!_loaded) _loadError = FormatLoadError(ex.Message);
            if (_loaded || ReportFirstLoadFailure)
                await OnShowStatus.InvokeAsync((FormatLoadStatus(ex.Message), true));
        }
    }

    protected void ShowAddForm()
    {
        _editing = null;
        _form = CreateNewForm();
        _formError = null;
        OnFormOpened();
        _showForm = true;
    }

    protected void Edit(TConfig item)
    {
        _editing = item;
        _form = CreateEditForm(item);
        _formError = null;
        OnFormOpened();
        _showForm = true;
    }

    protected void CancelForm()
    {
        _showForm = false;
        _formError = null;
    }

    protected async Task SaveAsync()
    {
        if (_saving) return;

        _formError = null;
        var (config, error) = BuildConfig();
        if (config is null)
        {
            _formError = error;
            return;
        }

        // The result belongs to the form that started the save, even if another form opens while it runs.
        var form = _form;
        _saving = true;
        try
        {
            await SaveToApiAsync(config, CancellationToken.None);
            if (IsOpen(form))
            {
                _showForm = false;
                _formError = null;
            }

            await LoadAsync();
            await OnShowStatus.InvokeAsync((SaveSuccessStatus, false));
        }
        catch (Exception ex)
        {
            await ShowSaveFailureAsync(form, config, ex.Message);
        }
        finally
        {
            _saving = false;
        }
    }

    protected void ConfirmDelete(TConfig item)
    {
        _deleting = item;
        _showDeleteConfirm = true;
    }

    protected void CancelDelete()
    {
        _showDeleteConfirm = false;
        _deleting = null;
    }

    protected async Task DeleteAsync()
    {
        var item = _deleting;
        if (item is null) return;

        _showDeleteConfirm = false;
        _deleting = null;
        try
        {
            await DeleteFromApiAsync(item, CancellationToken.None);
            await LoadAsync();
            await OnShowStatus.InvokeAsync((DeleteSuccessStatus, false));
        }
        catch (Exception ex)
        {
            await OnShowStatus.InvokeAsync(($"Failed to delete: {ex.Message}", true));
        }
    }

    private bool IsOpen(TForm form) => _showForm && ReferenceEquals(form, _form);

    // A save whose form was left still says that it failed: the user would otherwise take the entry for saved.
    private async Task ShowSaveFailureAsync(TForm form, TConfig config, string reason)
    {
        var message = $"Failed to save: {reason}";
        if (IsOpen(form))
            _formError = message;
        else
            await OnShowStatus.InvokeAsync(($"{DisplayNameOf(config)}: {message}", true));
    }

    protected static IReadOnlyList<string> ParseLabels(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return [];
        return input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
    }
}
