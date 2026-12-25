using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Pages;

/// <summary>
/// Base class of the issue, repository and pipeline connection sections of Settings: deleting a connection and the
/// connection form with its saves and its repository fetch. A section keeps its markup, passes its <see cref="Kind"/>
/// and overrides what only it does.
/// </summary>
/// <remarks>
/// A call can still be pending when another form is opened. Each opening has its own <see cref="ProviderForm"/>, and
/// the result of a call only reaches the form that started it.
/// </remarks>
public abstract class ProviderSectionBase : ComponentBase, IAsyncDisposable
{
    [Parameter, EditorRequired] public List<ProviderConfig> Providers { get; set; } = new();
    // Spec 051 2.1c: the API checks and saves providers with the stored credentials; this section only holds them masked.
    [Parameter, EditorRequired] public IUiProviderClient ProviderClient { get; set; } = default!;
    [Parameter] public EventCallback<string> OnDelete { get; set; }
    [Parameter] public EventCallback<ProviderConfig> OnSaved { get; set; }
    [Parameter] public EventCallback<(string Message, bool IsError)> OnShowStatus { get; set; }

    /// <summary>The projects a connection can belong to. Null shows no Scope: the deployment uses no projects (spec 062 1.8).</summary>
    [Parameter] public IReadOnlyList<PipelineProject>? Projects { get; set; }

    /// <summary>Gives a connection to a project, or makes it global with null.</summary>
    [Parameter] public EventCallback<(ProviderConfig Connection, string? ProjectId)> OnOwnerChange { get; set; }

    /// <summary>The user also wants to see the connections that belong to a project.</summary>
    protected bool ShowsOwned { get; set; }

    /// <summary>The project chosen at the top; its connections are listed with the global ones. Empty for all projects.</summary>
    [Parameter] public string ChosenProjectId { get; set; } = "";

    /// <summary>The global connections and those of the chosen project, and on request those of the other projects.</summary>
    protected IEnumerable<ProviderConfig> Listed => ShowsOwned ? Providers : Providers.Where(p => !IsKeptBack(p));

    protected int KeptBackCount => Providers.Count(IsKeptBack);

    // A connection whose project is gone has no other page, so it stays in the list.
    private bool IsKeptBack(ProviderConfig connection) =>
        connection.OwnerProjectId is { } owner && !ConnectionUseRules.SameProject(owner, ChosenProjectId) && Projects?.Any(p => ConnectionUseRules.SameProject(p.Id, owner)) == true;

    private readonly CancellationTokenSource _cts = new();
    // The connections with a save still running, by ID; null stands for a new connection, which has none yet.
    private readonly HashSet<string?> _pendingSaves = [];
    protected bool _showForm;
    protected bool _showDeleteConfirm;
    protected string? _deletingProviderId;
    protected ProviderConfig? _editingProvider;
    protected ProviderForm _form = new();
    protected List<(string FullName, string Owner, string Name)> _availableRepos = new();
    protected string _selectedRepo = "";
    protected bool _loadingRepos;
    protected string? _validationMessage;
    protected bool _validationSuccess;
    protected bool _saving;

    protected ProviderSectionBase() => ComponentToken = _cts.Token;

    /// <summary>Cancelled when the section is disposed. Unlike the source's own token, it can still be read then.</summary>
    protected CancellationToken ComponentToken { get; }

    /// <summary>The kind of connection this section edits.</summary>
    protected abstract ProviderKind Kind { get; }

    /// <summary>Adds the settings only this section stores to a connection being saved, and returns its repository role.</summary>
    protected virtual RepositoryRole AddAdditionalSettings(Dictionary<string, string> settings) => RepositoryRole.Work;

    /// <summary>
    /// The section's own check of a GitHub connection, run after the credential check and before the save. The result
    /// says whether to save. It writes no form state itself: <paramref name="showProgress"/> says what it is doing.
    /// </summary>
    protected virtual Task<UiProviderCheck> CheckBeforeGitHubSaveAsync(
        ProviderConfig config, Action<string> showProgress, CancellationToken ct) =>
        Task.FromResult(new UiProviderCheck(true, ""));

    protected async Task ConfirmDeleteAsync()
    {
        var id = _deletingProviderId!;
        _showDeleteConfirm = false;
        _deletingProviderId = null;
        try
        {
            await OnDelete.InvokeAsync(id);
        }
        catch (OperationCanceledException) { /* user navigation — swallow */ }
        catch (Exception ex)
        {
            await OnShowStatus.InvokeAsync(($"Failed to delete: {ex.Message}", true));
        }
    }

    protected void ShowAddForm() => OpenForm(null, new ProviderForm());

    protected void EditProvider(ProviderConfig p) => OpenForm(p, new ProviderForm
    {
        ProviderType = p.ProviderType,
        DisplayName = p.DisplayName,
        ApiUrl = p.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl, ""),
        ClientId = p.Settings.GetValueOrDefault(ProviderSettingKeys.ClientId, ""),
        InstallationId = p.Settings.GetValueOrDefault(ProviderSettingKeys.InstallationId, ""),
        PrivateKeyBase64 = p.Settings.GetValueOrDefault(ProviderSettingKeys.PrivateKeyBase64, ""),
        Owner = p.Settings.GetValueOrDefault(ProviderSettingKeys.Owner, ""),
        Repo = p.Settings.GetValueOrDefault(ProviderSettingKeys.Repo, ""),
        BaseBranch = p.Settings.GetValueOrDefault(ProviderSettingKeys.BaseBranch, ProviderSettingKeys.DefaultBaseBranch),
        RepositoryRole = p.RepositoryRole.ToString(),
        GitLabApiUrl = p.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl, ProviderSettingKeys.DefaultGitLabApiUrl),
        GitLabAccessToken = p.Settings.GetValueOrDefault(ProviderSettingKeys.AccessToken, ""),
        GitLabProjectId = p.Settings.GetValueOrDefault(ProviderSettingKeys.ProjectId, "")
    });

    // Every opening starts clean, so that a repository fetched or picked for one connection never reaches another.
    private void OpenForm(ProviderConfig? editing, ProviderForm form)
    {
        _editingProvider = editing;
        _form = form;
        _availableRepos.Clear();
        _selectedRepo = "";
        _validationMessage = null;
        _loadingRepos = false;
        // Save stays disabled for a connection still being saved: a second save could be overtaken, or add it twice.
        _saving = _pendingSaves.Contains(editing?.Id);
        _showForm = true;
    }

    protected void CancelForm() => CloseForm();

    protected void OnProviderTypeChanged(string newType)
    {
        _form.ProviderType = newType;
        _validationMessage = null;
    }

    protected async Task SaveProvider()
    {
        if (string.IsNullOrWhiteSpace(_form.DisplayName))
        {
            ShowError("Display Name is required.");
            return;
        }

        if (!string.IsNullOrEmpty(_selectedRepo))
        {
            var selected = _availableRepos.FirstOrDefault(r => r.FullName == _selectedRepo);
            if (selected != default)
            {
                _form.Owner = selected.Owner;
                _form.Repo = selected.Name;
            }
        }

        if (string.IsNullOrWhiteSpace(_form.Owner) || string.IsNullOrWhiteSpace(_form.Repo))
        {
            ShowError("Owner and Repository are required.");
            return;
        }

        if (!long.TryParse(_form.InstallationId, out _))
        {
            ShowError(InstallationIdMessage);
            return;
        }

        var settings = GitHubCredentials();
        settings[ProviderSettingKeys.Owner] = _form.Owner;
        settings[ProviderSettingKeys.Repo] = _form.Repo;

        await CheckAndSaveAsync(ConfigToSave(_form.ProviderType, settings), "Validating GitHub App credentials...");
    }

    protected async Task SaveGitLabProvider()
    {
        if (string.IsNullOrWhiteSpace(_form.DisplayName))
        {
            ShowError("Display Name is required.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_form.GitLabAccessToken))
        {
            ShowError("Access Token is required.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_form.GitLabProjectId))
        {
            ShowError("Project ID is required.");
            return;
        }

        var settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = string.IsNullOrWhiteSpace(_form.GitLabApiUrl)
                ? ProviderSettingKeys.DefaultGitLabApiUrl
                : _form.GitLabApiUrl,
            [ProviderSettingKeys.AccessToken] = _form.GitLabAccessToken,
            [ProviderSettingKeys.ProjectId] = _form.GitLabProjectId
        };

        await CheckAndSaveAsync(ConfigToSave(ProviderTypes.GitLab, settings), "Validating GitLab credentials...");
    }

    protected async Task FetchRepos()
    {
        if (string.IsNullOrWhiteSpace(_form.ClientId) || string.IsNullOrWhiteSpace(_form.InstallationId)
            || string.IsNullOrWhiteSpace(_form.PrivateKeyBase64))
        {
            ShowError("Enter Client ID, Installation ID, and Private Key first.");
            return;
        }

        if (!long.TryParse(_form.InstallationId, out _))
        {
            ShowError(InstallationIdMessage);
            return;
        }

        var form = _form;
        _loadingRepos = true;
        _validationMessage = null;

        try
        {
            // The API checks the credentials first (a masked private key is filled in there); its list reads nothing else.
            var repos = await ProviderClient.ListRepositoriesAsync(Config(form.ProviderType, GitHubCredentials()), ComponentToken);
            if (!ReferenceEquals(form, _form))
                return;

            _availableRepos = repos.Select(r => (r.FullName, r.Owner, r.Name)).ToList();
            _validationMessage = $"Credentials valid — {repos.Count} repositories found";
            _validationSuccess = true;
        }
        catch (OperationCanceledException) when (ComponentToken.IsCancellationRequested) { /* The section was left. */ }
        catch (InvalidOperationException ex)
        {
            // The API refused: the credentials do not work. Its reason says why.
            if (ReferenceEquals(form, _form))
                ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(form, _form))
                ShowError($"Failed to fetch repositories: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(form, _form))
                _loadingRepos = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _cts.Dispose();
    }

    private const string InstallationIdMessage = "Installation ID must be a valid number.";

    /// <summary>
    /// Checks <paramref name="config"/> and saves it. Opening another form does not stop this: the save ends as
    /// started, and only what it would show on its form is left out.
    /// </summary>
    private async Task CheckAndSaveAsync(ProviderConfig config, string progress)
    {
        var form = _form;
        var connectionId = _editingProvider?.Id;
        _pendingSaves.Add(connectionId);
        _saving = true;
        _validationMessage = progress;
        _validationSuccess = true;

        try
        {
            var (success, message) = await ProviderClient.CheckAsync(config, ComponentToken);
            if (!success)
            {
                await ShowSaveFailureAsync(form, config, message);
                return;
            }

            if (config.ProviderType == ProviderTypes.GitLab)
            {
                // NOTE(#1775): no icon marks this success message since the emoji was removed (#912).
                if (IsOpen(form))
                    _validationMessage = message;
            }
            else
            {
                var (allowed, reason) = await CheckBeforeGitHubSaveAsync(config, text => ShowProgress(form, text), ComponentToken);
                if (!allowed)
                {
                    await ShowSaveFailureAsync(form, config, reason);
                    return;
                }
            }

            await ProviderClient.SaveProviderConfigAsync(config, ComponentToken);
            if (IsOpen(form))
                CloseForm();
            await OnSaved.InvokeAsync(config);
        }
        catch (OperationCanceledException) when (ComponentToken.IsCancellationRequested) { /* The section was left. */ }
        catch (Exception ex)
        {
            await ShowSaveFailureAsync(form, config, $"Failed to save: {ex.Message}");
        }
        finally
        {
            _pendingSaves.Remove(connectionId);
            _saving = _pendingSaves.Contains(_editingProvider?.Id);
        }
    }

    private bool IsOpen(ProviderForm form) => _showForm && ReferenceEquals(form, _form);

    private void CloseForm()
    {
        _showForm = false;
        _availableRepos.Clear();
        _validationMessage = null;
    }

    private void ShowProgress(ProviderForm form, string text)
    {
        if (!IsOpen(form))
            return;

        _validationMessage = text;
        StateHasChanged();
    }

    // A save whose form was left still says that it failed: the user would otherwise take the connection for saved.
    private async Task ShowSaveFailureAsync(ProviderForm form, ProviderConfig config, string reason)
    {
        if (IsOpen(form))
            ShowError(reason);
        else
            await OnShowStatus.InvokeAsync(($"{config.DisplayName}: {reason}", true));
    }

    private void ShowError(string message)
    {
        _validationMessage = message;
        _validationSuccess = false;
    }

    private Dictionary<string, string> GitHubCredentials() => new()
    {
        [ProviderSettingKeys.ApiUrl] = _form.ApiUrl,
        [ProviderSettingKeys.ClientId] = _form.ClientId,
        [ProviderSettingKeys.InstallationId] = _form.InstallationId,
        [ProviderSettingKeys.PrivateKeyBase64] = _form.PrivateKeyBase64
    };

    // Built before the first await, so it holds what the form held when Save was clicked.
    private ProviderConfig ConfigToSave(string providerType, Dictionary<string, string> settings)
    {
        var role = AddAdditionalSettings(settings);
        return Config(providerType, settings, role);
    }

    private ProviderConfig Config(
        string providerType, Dictionary<string, string> settings, RepositoryRole role = RepositoryRole.Work) => new()
        {
            Id = _editingProvider?.Id ?? Guid.NewGuid().ToString(),
            Kind = Kind,
            ProviderType = providerType,
            DisplayName = _form.DisplayName,
            RepositoryRole = role,
            Settings = settings
        };

    /// <summary>What the connection form holds. The GitHub and the GitLab form each bind their own fields.</summary>
    protected sealed class ProviderForm
    {
        public string ProviderType { get; set; } = ProviderTypes.GitHub;
        public string DisplayName { get; set; } = "";
        public string ApiUrl { get; set; } = ProviderSettingKeys.DefaultApiUrl;
        public string ClientId { get; set; } = "";
        public string InstallationId { get; set; } = "";
        public string PrivateKeyBase64 { get; set; } = "";
        public string Owner { get; set; } = "";
        public string Repo { get; set; } = "";
        public string BaseBranch { get; set; } = ProviderSettingKeys.DefaultBaseBranch;
        public string RepositoryRole { get; set; } = "Work";
        // GitLab-specific fields
        public string GitLabApiUrl { get; set; } = ProviderSettingKeys.DefaultGitLabApiUrl;
        public string GitLabAccessToken { get; set; } = "";
        public string GitLabProjectId { get; set; } = "";
    }
}
